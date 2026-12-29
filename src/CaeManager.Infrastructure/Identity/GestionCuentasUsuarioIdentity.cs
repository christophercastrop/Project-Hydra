using System.Text;
using CaeManager.Application.Common;
using CaeManager.Application.Usuarios;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Common;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace CaeManager.Infrastructure.Identity;

/// <inheritdoc cref="IGestionCuentasUsuario" />
/// <remarks>
/// Pasa por <see cref="PuertaAccesoDatos"/> como <see cref="SegundoFactorDeCuentasIdentity"/>:
/// los Commands que lo usan se lanzan desde páginas de Blazor, en paralelo con los
/// componentes del layout sobre el mismo <c>CaeManagerDbContext</c> del circuito.
/// Las dos lecturas de directorio son virtuales para que los tests de página las
/// sustituyan sin base de datos.
///
/// <para>
/// <b>Cada operación lee la cuenta en fresco</b> (<see cref="CargarEnFrescoAsync"/>),
/// igual que <see cref="SegundoFactorDeCuentasIdentity"/>. El <c>DbContext</c> del
/// circuito ya tiene rastreada la cuenta desde que <c>/usuarios</c> pintó la lista, y
/// <c>FindByIdAsync</c> devolvería esa instancia: con el <c>ConcurrencyStamp</c> de
/// entonces, desactivar una cuenta en uso —cuyo sello cambia cada vez que abre un
/// circuito— fallaría por concurrencia y dejaría la entidad modificada en el
/// contexto; y «pendiente de activación» se decidiría con un <c>PasswordHash</c>
/// caducado (revisión puente de P1-I2). Para escribir el rol o el equipo, o eliminar la cuenta,
/// la recarga debe coincidir con la versión recibida. Desde ahí actúa el control de Identity.
/// </para>
/// </remarks>
public class GestionCuentasUsuarioIdentity(
    UserManager<ApplicationUser> userManager,
    PuertaAccesoDatos puertaAccesoDatos,
    DirectorioUsuariosTenant directorio,
    CaeManagerDbContext contexto,
    ILogger<GestionCuentasUsuarioIdentity>? logger = null)
    : IGestionCuentasUsuario
{
    private static readonly Error ErrorCuentaNoEncontrada =
        Error.Crear("Usuarios.NoEncontrado", "No encontramos este usuario.");

    public Task<CuentaUsuario?> ObtenerAsync(Guid usuarioId, CancellationToken cancellationToken = default) =>
        puertaAccesoDatos.EjecutarAsync(async () =>
        {
            var usuario = await CargarEnFrescoAsync(usuarioId);
            if (usuario is null) return null;

            var roles = await userManager.GetRolesAsync(usuario);
            var pendiente = await EsPendienteAsync(usuario);

            return new CuentaUsuario(
                usuario.Id,
                usuario.Email ?? string.Empty,
                usuario.NombreCompleto,
                await EsPropiaDelTenantActualAsync(usuarioId, cancellationToken),
                roles.ToList(),
                pendiente,
                !usuario.EstaDesactivada(DateTimeOffset.UtcNow),
                usuario.PermisoConsultarAccesoDocumentosSensibles,
                VersionCuenta.DesdeSello(usuario.ConcurrencyStamp),
                usuario.CoordinadorUsuarioId,
                usuario.ClienteId);
        }, cancellationToken);

    public virtual Task<bool> TieneVinculoOperativoAsync(Guid usuarioId, CancellationToken cancellationToken = default) =>
        directorio.TieneVinculoOperativoAsync(usuarioId, cancellationToken);

    /// <summary>
    /// Propiedad, no visibilidad: un Operador CAE externo delegado se ve en la lista
    /// del Tenant propietario, pero su cuenta es de su organización (ver
    /// <see cref="DirectorioUsuariosTenant.EsCuentaPropiaDelTenantActualAsync"/>).
    /// </summary>
    public virtual Task<bool> EsPropiaDelTenantActualAsync(Guid usuarioId, CancellationToken cancellationToken = default) =>
        directorio.EsCuentaPropiaDelTenantActualAsync(usuarioId, cancellationToken);

    public Task<Result<CuentaCreada>> CrearAsync(NuevaCuentaUsuario cuenta, CancellationToken cancellationToken = default) =>
        puertaAccesoDatos.EjecutarAsync(async () =>
        {
            var usuario = new ApplicationUser
            {
                UserName = cuenta.Email,
                Email = cuenta.Email,
                NombreCompleto = cuenta.NombreCompleto,
                EmailConfirmed = true,
                // ApplicationUser no lo sella el interceptor de tenant: todo usuario
                // nuevo se crea con un TenantId explícito.
                TenantId = cuenta.TenantId,
                CoordinadorUsuarioId = cuenta.CoordinadorUsuarioId,
                ClienteId = cuenta.ClienteId,
                PermisoConsultarAccesoDocumentosSensibles = cuenta.PermisoConsultarAccesoDocumentosSensibles,
                // La cuenta nace sin contraseña: la establece su titular desde el
                // enlace de activación, así que no hay una ajena que obligar a cambiar.
                DebeCambiarContrasena = false,
            };

            var resultado = await userManager.CreateAsync(usuario);
            if (resultado.Succeeded) return Result.Exito(new CuentaCreada(usuario.Id, VersionCuenta.DesdeSello(usuario.ConcurrencyStamp)));

            // El nombre de usuario es el correo. No se interpreta el texto localizado de Identity.
            var codigo = "Usuarios.FalloAlCrear";
            if (resultado.Errors.Any(e => e.Code is nameof(IdentityErrorDescriber.DuplicateUserName)
                or nameof(IdentityErrorDescriber.DuplicateEmail)))
                codigo = IGestionCuentasUsuario.CodigoCorreoDuplicado;
            else if (cuenta.DistinguirCorreoNoValido && resultado.Errors.Any(e =>
                e.Code is nameof(IdentityErrorDescriber.InvalidUserName) or nameof(IdentityErrorDescriber.InvalidEmail)))
                codigo = IGestionCuentasUsuario.CodigoCorreoNoValido;
            return Result.Fallo<CuentaCreada>(ErrorDeIdentity(codigo, resultado, logger));
        }, cancellationToken);

    public bool EsConflictoDeCorreo(Exception excepcion) =>
        excepcion is DbUpdateException { InnerException: PostgresException pg }
        && pg.SqlState == PostgresErrorCodes.UniqueViolation && pg.ConstraintName == "UserNameIndex";

    public Task<Result> AsignarRolAsync(Guid usuarioId, string rol, Guid version, CancellationToken cancellationToken = default) =>
        puertaAccesoDatos.EjecutarAsync(async () =>
        {
            var usuario = await CargarEnFrescoAsync(usuarioId);
            if (usuario is null) return Result.Fallo(ErrorCuentaNoEncontrada);
            if (!VersionCuenta.Coincide(version, VersionCuenta.DesdeSello(usuario.ConcurrencyStamp)))
                return Result.Fallo(VersionCuenta.Modificada);

            // SEG-1: AddToRoleAsync no rota el sello; lo persiste la propia escritura del rol.
            await RotarSelloSiPuedeTenerSesionAsync(usuario);
            var resultado = await userManager.AddToRoleAsync(usuario, rol);
            if (ConflictoDeVersion(resultado)) return Result.Fallo(VersionCuenta.Modificada);
            return resultado.Succeeded ? Result.Exito() : Result.Fallo(ErrorDeIdentity("Usuarios.FalloAlAsignarRol", resultado, logger));
        }, cancellationToken);

    public Task<Result<Guid>> ActualizarDatosAsync(Guid usuarioId, DatosCuentaUsuario datos, Guid version, CancellationToken cancellationToken = default) =>
        puertaAccesoDatos.EjecutarAsync(async () =>
        {
            var usuario = await CargarEnFrescoAsync(usuarioId);
            if (usuario is null) return Result.Fallo<Guid>(ErrorCuentaNoEncontrada);
            if (!VersionCuenta.Coincide(version, VersionCuenta.DesdeSello(usuario.ConcurrencyStamp)))
                return Result.Fallo<Guid>(VersionCuenta.Modificada);

            usuario.NombreCompleto = datos.NombreCompleto;
            // EditarUsuarioCommand ya tiene el exclusivo de cartera de esta cuenta hasta el COMMIT.
            usuario.CoordinadorUsuarioId = datos.CoordinadorUsuarioId;
            usuario.ClienteId = datos.ClienteId;
            usuario.PermisoConsultarAccesoDocumentosSensibles = datos.PermisoConsultarAccesoDocumentosSensibles;

            var resultado = await userManager.UpdateAsync(usuario);
            if (ConflictoDeVersion(resultado)) return Result.Fallo<Guid>(VersionCuenta.Modificada);
            return resultado.Succeeded ? Result.Exito(VersionCuenta.DesdeSello(usuario.ConcurrencyStamp))
                : Result.Fallo<Guid>(ErrorDeIdentity("Usuarios.FalloAlActualizar", resultado));
        }, cancellationToken);

    public Task<ResultadoCambioRol> CambiarRolAsync(Guid usuarioId, string rolNuevo, Guid version, CancellationToken cancellationToken = default) =>
        puertaAccesoDatos.EjecutarAsync(async () =>
        {
            var usuario = await CargarEnFrescoAsync(usuarioId);
            if (usuario is null) return new ResultadoCambioRol(DesenlaceCambioRol.NoEncontrada);
            if (!VersionCuenta.Coincide(version, VersionCuenta.DesdeSello(usuario.ConcurrencyStamp)))
                return new ResultadoCambioRol(DesenlaceCambioRol.CuentaModificada);

            var rolesActuales = await userManager.GetRolesAsync(usuario);

            // No se intenta AddToRoleAsync sobre un Remove que no llegó a
            // completarse: el usuario conserva su rol anterior, que es un estado
            // válido, en vez de arriesgar dos roles a la vez (la invariante es
            // exactamente uno).
            //
            // SEG-1 (auditoría 2026-10-29): Identity no rota el sello al cambiar roles, y la
            // sesión abierta conservaba el rol anterior hasta reconectar (tope de 12 h). El
            // sello nuevo lo persiste la escritura de RemoveFromRolesAsync, junto a la baja
            // de los roles anteriores. Si esa escritura falla, la cuenta conserva su rol y el
            // sello puede quedar rotado o no: rotarlo de más solo obliga a volver a entrar.
            await RotarSelloSiPuedeTenerSesionAsync(usuario);
            var quitar = await userManager.RemoveFromRolesAsync(usuario, rolesActuales);
            if (ConflictoDeVersion(quitar)) return new ResultadoCambioRol(DesenlaceCambioRol.CuentaModificada);
            if (!quitar.Succeeded)
                return new ResultadoCambioRol(DesenlaceCambioRol.FalloAlQuitarConservaElAnterior, DescribirErrores(quitar));

            // Si esto falla la cuenta queda sin rol. Identity no ofrece la pareja
            // como transacción: no se inventa una compensación, se dice tal cual.
            var poner = await userManager.AddToRoleAsync(usuario, rolNuevo);
            if (ConflictoDeVersion(poner)) return new ResultadoCambioRol(DesenlaceCambioRol.CuentaModificada);
            return poner.Succeeded
                ? new ResultadoCambioRol(DesenlaceCambioRol.Cambiado)
                : new ResultadoCambioRol(DesenlaceCambioRol.FalloAlPonerQuedaSinRol, DescribirErrores(poner));
        }, cancellationToken);

    public Task<Result> CambiarActivacionAsync(Guid usuarioId, bool activar, CancellationToken cancellationToken = default) =>
        puertaAccesoDatos.EjecutarAsync(async () =>
        {
            var usuario = await CargarEnFrescoAsync(usuarioId);
            if (usuario is null) return Result.Fallo(ErrorCuentaNoEncontrada);

            // Desactivar rota además el security stamp, en la misma escritura (ver
            // ApplicationUser.Desactivar): la cookie y el circuito ya abiertos
            // seguían leyendo y escribiendo con la cuenta desactivada.
            if (activar)
                usuario.Reactivar();
            else
                usuario.Desactivar();

            var resultado = await userManager.UpdateAsync(usuario);
            return resultado.Succeeded ? Result.Exito() : Result.Fallo(ErrorDeIdentity("Usuarios.FalloAlCambiarActivacion", resultado));
        }, cancellationToken);

    public Task<Result> LevantarBloqueoTemporalAsync(Guid usuarioId, CancellationToken cancellationToken = default) =>
        puertaAccesoDatos.EjecutarAsync(async () =>
        {
            var usuario = await CargarEnFrescoAsync(usuarioId);
            if (usuario is null) return Result.Fallo(AutoridadSobreCuentas.CuentaInexistente);

            // Sobre la MISMA instancia que se escribe: si alguien desactiva la cuenta después de esta lectura,
            // el ConcurrencyStamp hace fallar el UpdateAsync y la desactivación se queda.
            if (!usuario.LevantarBloqueoTemporal(DateTimeOffset.UtcNow))
                return Result.Fallo(AutoridadSobreCuentas.SinBloqueoTemporal);

            IdentityResult resultado;
            try
            {
                resultado = await userManager.UpdateAsync(usuario);
            }
            catch
            {
                // Tampoco si la escritura lanza: el siguiente guardado del circuito aplicaría el desbloqueo.
                DescartarEscrituraFallida(usuarioId);
                throw;
            }

            if (resultado.Succeeded) return Result.Exito();

            DescartarEscrituraFallida(usuarioId);
            if (resultado.Errors.Any(e => e.Code == nameof(IdentityErrorDescriber.ConcurrencyFailure)))
                return Result.Fallo(AutoridadSobreCuentas.CuentaCambioMientrasDesbloqueabas);
            return Result.Fallo(ErrorDeIdentity("Usuarios.FalloAlDesbloquear", resultado, logger));
        }, cancellationToken);

    public Task<Result> EliminarAsync(Guid usuarioId, Guid version, CancellationToken cancellationToken = default) =>
        puertaAccesoDatos.EjecutarAsync(async () =>
        {
            var usuario = await CargarEnFrescoAsync(usuarioId);
            if (usuario is null) return Result.Fallo(ErrorCuentaNoEncontrada);
            if (!VersionCuenta.Coincide(version, VersionCuenta.DesdeSello(usuario.ConcurrencyStamp)))
                return Result.Fallo(VersionCuenta.Modificada);

            // Sobre la MISMA instancia que se borra (revisión Codex de P1-I2): si la
            // persona se activó después de que el Command lo comprobara, esta lectura
            // ya lo ve; y si se activa después de esta, el ConcurrencyStamp de esta
            // instancia hace fallar el DeleteAsync.
            if (!await EsPendienteAsync(usuario)) return Result.Fallo(AutoridadSobreCuentas.YaNoPendiente);

            var resultado = await userManager.DeleteAsync(usuario);
            if (ConflictoDeVersion(resultado)) return Result.Fallo(VersionCuenta.Modificada);
            return resultado.Succeeded ? Result.Exito() : Result.Fallo(ErrorDeIdentity("Usuarios.FalloAlEliminar", resultado));
        }, cancellationToken);

    public Task<Result<ActivacionEmitida>> GenerarTokenActivacionAsync(Guid usuarioId, CancellationToken cancellationToken = default) =>
        puertaAccesoDatos.EjecutarAsync(async () =>
        {
            var usuario = await CargarEnFrescoAsync(usuarioId);
            if (usuario is null) return Result.Fallo<ActivacionEmitida>(ErrorCuentaNoEncontrada);

            // Mismo motivo que en EliminarAsync: el token lleva el SecurityStamp de
            // esta instancia, así que la comprobación va sobre ella. Si la persona
            // establece su contraseña después, el sello cambia y el token no vale.
            if (!await EsPendienteAsync(usuario)) return Result.Fallo<ActivacionEmitida>(AutoridadSobreCuentas.YaNoPendiente);

            // Sello nuevo antes de generar: los enlaces emitidos hasta ahora dejan de
            // valer y la emisión queda en la auditoría de la cuenta (ver
            // ApplicationUser.PrepararEmisionDeEnlaceDeActivacion). Si la persona se
            // activó entre la lectura y esta escritura, el ConcurrencyStamp la hace
            // fallar y no se emite nada.
            var versionAnterior = VersionCuenta.DesdeSello(usuario.ConcurrencyStamp);
            usuario.PrepararEmisionDeEnlaceDeActivacion();
            IdentityResult sellado;
            try
            {
                sellado = await userManager.UpdateAsync(usuario);
            }
            catch
            {
                // Tampoco si la escritura lanza: el alta sigue adelante sin enlace (CrearUsuarioCommand)
                // y el siguiente guardado del circuito auditaría una emisión que no ocurrió.
                DescartarEscrituraFallida(usuarioId);
                throw;
            }

            if (!sellado.Succeeded)
            {
                DescartarEscrituraFallida(usuarioId);
                return Result.Fallo<ActivacionEmitida>(ErrorDeIdentity("Usuarios.FalloAlEmitirActivacion", sellado, logger));
            }

            var versionNueva = VersionCuenta.DesdeSello(usuario.ConcurrencyStamp);
            var token = await userManager.GeneratePasswordResetTokenAsync(usuario);
            return Result.Exito(new ActivacionEmitida(
                WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(token)), versionAnterior, versionNueva));
        }, cancellationToken);

    public Task<Result<string>> CorregirCorreoPendienteAsync(
        Guid usuarioId, string correoNuevo, CancellationToken cancellationToken = default) =>
        puertaAccesoDatos.EjecutarAsync(async () =>
        {
            var usuario = await CargarEnFrescoAsync(usuarioId);
            if (usuario is null) return Result.Fallo<string>(ErrorCuentaNoEncontrada);

            // Sobre la MISMA instancia que se escribe, como en GenerarTokenActivacionAsync:
            // si la persona fijó su contraseña entretanto —alguien usó el enlace—, el
            // correo de una cuenta ya activada no se toca por esta vía.
            if (!await EsPendienteAsync(usuario)) return Result.Fallo<string>(AutoridadSobreCuentas.YaNoPendiente);

            // Correo y sello nuevos en un solo UpdateAsync (ver
            // ApplicationUser.CorregirCorreoPendiente). Identity valida ahí la unicidad
            // del correo, igual que en el alta; si falla, o si la cuenta cambió entre la
            // lectura y la escritura, no se guarda nada ni se emite enlace.
            usuario.CorregirCorreoPendiente(correoNuevo);
            var corregido = await userManager.UpdateAsync(usuario);
            if (!corregido.Succeeded)
            {
                DescartarEscrituraFallida(usuarioId);
                return Result.Fallo<string>(ErrorDeIdentity("Usuarios.FalloAlCorregirCorreo", corregido));
            }

            var token = await userManager.GeneratePasswordResetTokenAsync(usuario);
            return Result.Exito(WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(token)));
        }, cancellationToken);

    /// <summary>
    /// SEG-1: rota el sello de una cuenta cuyo rol cambia, para que su sesión abierta se
    /// revalide. Una cuenta pendiente de activación (sin contraseña ni acceso externo) no
    /// puede tener sesión, y su enlace de activación lleva el sello con el que se emitió:
    /// rotarlo dejaría sin valor el enlace ya enviado sin cortar nada (Codex, revisión
    /// previa a PR del incremento).
    /// </summary>
    private async Task RotarSelloSiPuedeTenerSesionAsync(ApplicationUser usuario)
    {
        if (!await EsPendienteAsync(usuario))
            usuario.RotarSelloDeSeguridad();
    }

    /// <summary>Sin contraseña y sin login externo: la persona nunca entró.</summary>
    private async Task<bool> EsPendienteAsync(ApplicationUser usuario) =>
        string.IsNullOrEmpty(usuario.PasswordHash) && !await TieneLoginExternoAsync(usuario);

    /// <summary>
    /// Va al directorio y no a <c>UserManager.GetLoginsAsync</c> porque <c>cae_app_soporte</c> no lee
    /// <c>AspNetUserLogins</c>. Virtual para los tests de página, cuyo contexto se construye sin proveedor a
    /// propósito.
    /// </summary>
    protected virtual async Task<bool> TieneLoginExternoAsync(ApplicationUser usuario) =>
        (await directorio.LeerIdsConLoginExternoAsync([usuario.Id], CancellationToken.None)).Contains(usuario.Id);

    private static bool ConflictoDeVersion(IdentityResult resultado) =>
        resultado.Errors.Any(e => e.Code == nameof(IdentityErrorDescriber.ConcurrencyFailure));

    private async Task<ApplicationUser?> CargarEnFrescoAsync(Guid usuarioId)
    {
        DesengancharCuenta(usuarioId);
        return await userManager.FindByIdAsync(usuarioId.ToString());
    }

    /// <summary>
    /// Suelta del contexto la instancia rastreada de la cuenta, si la hay, para que
    /// la siguiente lectura venga de la base. Virtual para los tests de página, cuyo
    /// contexto se construye sin proveedor a propósito.
    /// </summary>
    protected virtual void DesengancharCuenta(Guid usuarioId)
    {
        foreach (var entrada in contexto.ChangeTracker.Entries<ApplicationUser>()
                     .Where(e => e.Entity.Id == usuarioId).ToList())
            entrada.State = EntityState.Detached;
    }

    /// <summary>
    /// Una emisión o un desbloqueo que no llegó a guardarse no deja nada en el contexto del circuito:
    /// ni la cuenta ya cambiada en memoria, ni la fila de auditoría que el
    /// interceptor añadió antes de que la escritura fallara. Sin esto, el siguiente
    /// guardado de cualquier pantalla del mismo circuito las arrastraría: una auditoría
    /// de algo que no ocurrió, o un fallo de concurrencia ajeno a esa pantalla.
    /// </summary>
    private void DescartarEscrituraFallida(Guid usuarioId)
    {
        DesengancharCuenta(usuarioId);
        foreach (var fila in contexto.ChangeTracker.Entries<RegistroAuditoria>()
                     .Where(e => e.State == EntityState.Added && e.Entity.EntidadId == usuarioId).ToList())
            fila.State = EntityState.Detached;
    }

    /// <summary>El motivo que da Identity, en una sola línea legible.</summary>
    private static string DescribirErrores(IdentityResult resultado) =>
        string.Join(" ", resultado.Errors.Select(e => e.Description));

    private static Error ErrorDeIdentity(string codigo, IdentityResult resultado, ILogger? registro = null)
    {
        // Las descripciones de Identity pueden incluir el correo.
        registro?.LogError("Identity devolvió {Codigo} con los códigos {CodigosIdentity}.",
            codigo, string.Join(", ", resultado.Errors.Select(e => e.Code)));
        return Error.Crear(codigo, DescribirErrores(resultado));
    }
}
