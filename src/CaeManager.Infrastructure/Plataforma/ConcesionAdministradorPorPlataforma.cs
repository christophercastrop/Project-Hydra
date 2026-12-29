using CaeManager.Application.Common;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Usuarios;
using CaeManager.Domain.Common;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace CaeManager.Infrastructure.Plataforma;

/// <inheritdoc cref="IConcesionAdministradorPorPlataforma" />
/// <remarks>
/// Mismo patrón que <c>RevocacionOperadorCaeExternoPorSoporte</c>: la función devuelve un código
/// en vez de lanzar, para que cada negativa llegue con su mensaje, y los valores van
/// parametrizados por EF.
/// </remarks>
public sealed class ConcesionAdministradorPorPlataforma(
    CaeManagerDbContext contexto,
    PuertaAccesoDatos puertaAccesoDatos) : IConcesionAdministradorPorPlataforma
{
    public Task<Result> ConcederAsync(
        Guid sesionPrivilegiadaId, Guid usuarioId, string motivo, Guid version, CancellationToken cancellationToken) =>
        puertaAccesoDatos.EjecutarAsync(async () =>
        {
            // Con recuperación: repetir la función tras un COMMIT ya confirmado desharía lo que otra persona haya cambiado
            // entre medias. Audita por debajo de EF y no deja testigo, así que una respuesta perdida sale como incierta.
            var resultado = await new TransaccionDeComando(contexto).EjecutarConcesionAsync(async ct =>
            {
                // Mismo orden que la función de Plataforma. Esperar antes de releer permite
                // observar también los cambios confirmados mientras se adquirían los bloqueos.
                if (contexto.TenantPropietarioId is not { } tenantId)
                    return Result.Fallo(AutoridadSobreCuentas.NoEncontrado);
                var destino = contexto.Users.AsNoTracking().Where(u => u.Id == usuarioId && u.TenantId == tenantId);
                if (!await destino.AnyAsync(ct))
                    return Result.Fallo(AutoridadSobreCuentas.NoEncontrado);

                await AdministradoresDelTenant.BloquearAsync(contexto, tenantId, ct);
                await new BloqueoCarteraUsuario(contexto).BloquearExclusivoAsync(usuarioId, ct);
                var sello = await destino.Select(u => u.ConcurrencyStamp).SingleOrDefaultAsync(ct);
                if (!VersionCuenta.Coincide(version, VersionCuenta.DesdeSello(sello)))
                    return Result.Fallo(VersionCuenta.Modificada);

                string codigo;
                try
                {
                    codigo = await contexto.Database
                        .SqlQuery<string>(
                            $"SELECT app_conceder_administrador_por_plataforma({sesionPrivilegiadaId}, {usuarioId}, {motivo}) AS \"Value\"")
                        .SingleAsync(ct);
                }
                catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.InsufficientPrivilege)
                {
                    // Contexto RLS firmado inválido o conexión sin el rol de soporte: nunca una
                    // escritura, y nunca un 500.
                    codigo = "contexto_no_valido";
                }

                return codigo switch
                {
                    "concedido" => Result.Exito(),
                    // Inexistente, de otro Tenant o desactivada: el mismo mensaje.
                    "cuenta_no_encontrada" => Result.Fallo(
                        Error.Crear("Usuarios.NoEncontrado", "No encontramos esa cuenta en esta organización.")),
                    "ya_es_administrador" => Result.Fallo(
                        Error.Crear("Usuarios.YaEsAdministrador", "Esta cuenta ya es Administrador.")),
                    "motivo_no_valido" => Result.Fallo(
                        Error.Crear("Usuarios.MotivoNoValido", "Indica el motivo y la referencia de la petición.")),
                    _ => Result.Fallo(Error.Crear(
                        "Usuarios.ConcesionPorPlataformaDenegada",
                        "La base de datos no autorizó la concesión (" + codigo + "). " +
                        "Comprueba que la sesión de soporte sigue abierta y tiene la concesión para esta organización.")),
                };
            }, cancellationToken);

            // La función escribió por debajo de EF: lo que el circuito tuviera rastreado de la
            // cuenta ya no es cierto.
            Desenganchar();

            return resultado;
        }, cancellationToken);

    private void Desenganchar()
    {
        foreach (var entrada in contexto.ChangeTracker.Entries()
                     .Where(e => e.Entity is ApplicationUser)
                     .ToList())
            entrada.State = EntityState.Detached;
    }
}
