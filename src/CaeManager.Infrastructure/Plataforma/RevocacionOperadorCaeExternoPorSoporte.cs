using CaeManager.Application.Common;
using CaeManager.Application.Plataforma;
using CaeManager.Domain.Common;
using CaeManager.Domain.Operaciones;
using AccesoDelegado = CaeManager.Domain.Tenants.DelegacionTenant;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace CaeManager.Infrastructure.Plataforma;

/// <inheritdoc cref="IRevocacionOperadorCaeExternoPorSoporte" />
/// <remarks>
/// Mismo patrón que <c>SegundoFactorDeCuentasIdentity.RestablecerPorSesionPrivilegiadaAsync</c>:
/// la función devuelve un código en vez de lanzar, para que cada negativa llegue con su
/// mensaje, y los valores van parametrizados por EF.
/// </remarks>
public sealed class RevocacionOperadorCaeExternoPorSoporte(
    CaeManagerDbContext contexto,
    PuertaAccesoDatos puertaAccesoDatos) : IRevocacionOperadorCaeExternoPorSoporte
{
    public Task<Result> RevocarAsync(
        Guid sesionPrivilegiadaId, Guid delegacionTenantId, string motivo, int revocacionesVistas, CancellationToken cancellationToken) =>
        puertaAccesoDatos.EjecutarAsync(async () =>
        {
            var resultado = await new TransaccionDeComando(contexto).EjecutarConcesionAsync(
                EjecutarAsync, cancellationToken);
            Desenganchar();
            return resultado;

            async Task<Result> EjecutarAsync(CancellationToken ct)
            {
                string codigo;
                try
                {
                    codigo = await contexto.Database
                        .SqlQuery<string>(
                            $"SELECT app_revocar_operador_cae_externo_por_soporte({sesionPrivilegiadaId}, {delegacionTenantId}, {motivo}) AS \"Value\"")
                        .SingleAsync(ct);
                }
                catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.InsufficientPrivilege)
                {
                    // Contexto RLS firmado inválido o conexión sin el rol de soporte: nunca una
                    // escritura, y nunca un 500.
                    codigo = "contexto_no_valido";
                }

                // La función toma la fila FOR UPDATE y el trigger incrementa el contador una vez.
                // Si el vínculo se reactivó entre la revisión y el bloqueo, el fallo revierte
                // dentro de esta transacción la revocación, las cascadas y la auditoría.
                if (codigo == "revocada" && !await contexto.Set<AccesoDelegado>()
                    .AnyAsync(v => v.Id == delegacionTenantId && !v.Activa && v.Revocaciones == revocacionesVistas + 1, ct))
                    return Result.Fallo(Error.Crear("Soporte.AccesoModificado", "El acceso ha cambiado. Revisa la petición de nuevo."));

                return codigo switch
                {
                    "revocada" => Result.Exito(),
                    // Inexistente, de otro Tenant o de Soporte: el mismo mensaje, para no revelar
                    // qué Operadores CAE externos operan sobre qué Tenants propietarios.
                    "delegacion_no_encontrada" => Result.Fallo(
                        Error.Crear("DelegacionTenant.NoEncontrada", "No encontramos esa delegación.")),
                    "ya_inactiva" => Result.Fallo(
                        Error.Crear("DelegacionTenant.YaInactiva", "Esta delegación ya estaba revocada.")),
                    "motivo_no_valido" => Result.Fallo(Error.Crear(
                        "DelegacionTenant.MotivoNoValido",
                        "Indica el motivo y la referencia de la petición del Tenant propietario.")),
                    _ => Result.Fallo(Error.Crear(
                        "DelegacionTenant.RevocacionPorSoporteDenegada",
                        "La base de datos no autorizó la revocación (" + codigo + "). " +
                        "Comprueba que la sesión de soporte sigue abierta y tiene la concesión para esta organización.")),
                };
            }
        }, cancellationToken);

    private void Desenganchar()
    {
        foreach (var entrada in contexto.ChangeTracker.Entries()
                     .Where(e => e.Entity is AccesoDelegado or AsignacionOperacion or AsignacionCartera)
                     .ToList())
            entrada.State = EntityState.Detached;
    }
}
