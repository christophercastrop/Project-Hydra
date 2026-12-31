using CaeManager.Application.CapacidadesTenant;
using CaeManager.Domain.Common;

namespace CaeManager.Application.Usuarios;

/// <summary>
/// Las cuentas de Identity del Tenant propietario, vistas desde Application: alta,
/// edición, rol, activación, baja de una cuenta pendiente y enlace de activación
/// (P1-I2 del plan de madurez 09-24: <c>UserManager</c> solo desde Commands).
///
/// Es un puerto por el mismo motivo que <see cref="ISegundoFactorDeCuentas"/>:
/// <c>ApplicationUser</c> vive en Infrastructure.Identity, que Application no
/// puede referenciar. <b>No autoriza nada</b>: ejecuta sobre la cuenta que le
/// digan. Quién puede pedir qué lo deciden los Commands de
/// <c>Usuarios/Commands</c> que lo usan, y ninguna página de Web vuelve a llamar
/// a <c>UserManager</c> para esto (<c>UserManagerSoloDesdeInfraestructuraDeLoginTests</c>).
///
/// Los fallos de Identity (<c>IdentityResult</c> sin éxito) vuelven como
/// <see cref="Result"/> fallido con el motivo que da Identity en el mensaje:
/// quien administra necesita el motivo real para reintentar, nunca uno genérico.
/// </summary>
public interface IGestionCuentasUsuario
{
    const string CodigoCorreoDuplicado = "Usuarios.CorreoDuplicado";
    const string CodigoCorreoNoValido = "Usuarios.CorreoNoValido";

    /// <summary>
    /// La cuenta, o <c>null</c> si no existe. Sin filtro de Tenant a propósito:
    /// <see cref="CuentaUsuario.EsPropiaDelTenantActual"/> le dice al Command si
    /// puede tocarla.
    /// </summary>
    Task<CuentaUsuario?> ObtenerAsync(Guid usuarioId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Si la cuenta pertenece al Tenant activo. Propiedad, no visibilidad: un
    /// Operador CAE externo delegado se ve en la lista del Tenant propietario, pero
    /// su cuenta y su rol se gobiernan en su organización. Toda operación que
    /// modifique una cuenta pregunta por esto.
    /// </summary>
    Task<bool> EsPropiaDelTenantActualAsync(Guid usuarioId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Si la cuenta tiene una Asignación de Cartera vigente u otro vínculo
    /// operativo que la baja dejaría apuntando a una cuenta inexistente.
    /// </summary>
    Task<bool> TieneVinculoOperativoAsync(Guid usuarioId, CancellationToken cancellationToken = default);

    /// <summary>Crea la cuenta sin contraseña y sin rol, y devuelve su Id y la versión para asignar el primer rol.</summary>
    Task<Result<CuentaCreada>> CrearAsync(NuevaCuentaUsuario cuenta, CancellationToken cancellationToken = default);

    /// <summary>Si el índice único de la cuenta detectó el duplicado después de la validación.</summary>
    bool EsConflictoDeCorreo(Exception excepcion) => false;

    /// <summary>
    /// Añade el rol a la cuenta, sin quitar ninguno, y rota su sello de seguridad en la
    /// misma escritura (SEG-1): una sesión abierta sin rol no conserva ese estado. Una
    /// cuenta pendiente de activación no tiene sesión y su enlace lleva el sello: no se rota.
    /// </summary>
    Task<Result> AsignarRolAsync(Guid usuarioId, string rol, Guid version, CancellationToken cancellationToken = default);

    /// <summary>Guarda los datos de la versión indicada y devuelve la nueva versión para el cambio de rol.</summary>
    Task<Result<Guid>> ActualizarDatosAsync(Guid usuarioId, DatosCuentaUsuario datos, Guid version, CancellationToken cancellationToken = default);

    /// <summary>
    /// Sustituye todos los roles de la cuenta por <paramref name="rolNuevo"/>.
    /// Identity no lo hace en una transacción: quitar y poner son dos escrituras, y
    /// el resultado dice cuál falló.
    ///
    /// <para>
    /// Rota el sello de seguridad en la escritura que quita los roles anteriores
    /// (SEG-1, auditoría 2026-10-29): la cookie y el circuito Blazor abiertos con el rol
    /// anterior dejan de valer en su próxima revalidación
    /// (<c>ProveedorAutenticacionRevalidada</c>), en vez de conservarlo hasta el tope de
    /// 12 h de la sesión. Salvo en una cuenta pendiente de activación, que no puede tener
    /// sesión y cuyo enlace de activación ya enviado lleva el sello.
    /// </para>
    /// </summary>
    Task<ResultadoCambioRol> CambiarRolAsync(Guid usuarioId, string rolNuevo, Guid version, CancellationToken cancellationToken = default);

    /// <summary>
    /// Desactiva (bloqueo y sello de seguridad nuevo, en la misma escritura: ver
    /// <c>ApplicationUser.Desactivar</c>) o reactiva la cuenta.
    /// </summary>
    Task<Result> CambiarActivacionAsync(Guid usuarioId, bool activar, CancellationToken cancellationToken = default);

    /// <summary>
    /// Levanta el bloqueo temporal por intentos fallidos <b>solo si sigue vigente y la cuenta no está
    /// desactivada</b>, comprobado sobre la misma lectura que se escribe; si no, falla con
    /// <see cref="AutoridadSobreCuentas.SinBloqueoTemporal"/>. Queda en la auditoría de la cuenta como
    /// <c>RegistroAuditoria.AccionCuentaDesbloqueada</c>. No cambia el sello de seguridad: el bloqueo
    /// temporal no cortó ninguna sesión.
    /// </summary>
    Task<Result> LevantarBloqueoTemporalAsync(Guid usuarioId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Borra la cuenta de Identity <b>solo si sigue pendiente de activación</b>,
    /// comprobado sobre la misma lectura que se borra; si no, falla con
    /// <see cref="AutoridadSobreCuentas.YaNoPendiente"/>.
    /// </summary>
    Task<Result> EliminarAsync(Guid usuarioId, Guid version, CancellationToken cancellationToken = default);

    /// <summary>
    /// Token de un solo uso para establecer la contraseña (el mismo proveedor que
    /// «olvidé mi contraseña»), ya codificado para ir en una URL, <b>solo si la cuenta
    /// sigue pendiente de activación</b>, comprobado sobre la misma lectura cuyo sello
    /// lleva el token; si no, falla con <see cref="AutoridadSobreCuentas.YaNoPendiente"/>.
    ///
    /// <para>
    /// <b>Escribe</b>: cada emisión cambia el sello de seguridad de la cuenta antes de
    /// generar el token, así que deja sin valor todos los enlaces emitidos antes —también
    /// los de «olvidé mi contraseña», que comparten proveedor y sello pero no lo cambian
    /// al emitirse— y queda en la auditoría de la cuenta como
    /// <c>RegistroAuditoria.AccionActivacionEmitida</c>, con el Actor real de
    /// quien la pide. Vale igual para el enlace del alta y para un reenvío.
    /// </para>
    /// </summary>
    Task<Result<ActivacionEmitida>> GenerarTokenActivacionAsync(Guid usuarioId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Cambia el correo (y el nombre de usuario, que es el mismo) de una cuenta <b>solo
    /// si sigue pendiente de activación</b>, comprobado sobre la misma lectura que se
    /// escribe, y devuelve un token de activación nuevo ya codificado para una URL; si
    /// no, falla con <see cref="AutoridadSobreCuentas.YaNoPendiente"/>.
    ///
    /// <para>
    /// <b>Una sola escritura</b>: correo nuevo y sello de seguridad nuevo se guardan
    /// juntos, así que no existe un instante en que la cuenta tenga la dirección
    /// corregida y un enlace anterior todavía válido. Queda en la auditoría de la cuenta
    /// como <c>RegistroAuditoria.AccionCorreoCorregido</c>, con el correo anterior y el
    /// nuevo y el Actor real de quien lo pide. La unicidad del correo la comprueba
    /// Identity igual que en el alta, y su motivo vuelve en el mensaje.
    /// </para>
    /// </summary>
    Task<Result<string>> CorregirCorreoPendienteAsync(Guid usuarioId, string correoNuevo, CancellationToken cancellationToken = default);
}

/// <param name="Version">Versión leída con la cuenta. Las escrituras sobre rol o equipo exigen conservarla.</param>
/// <param name="PendienteActivacion">Sin contraseña y sin login externo: la persona nunca entró.</param>
public record CuentaUsuario(
    Guid Id,
    string Email,
    string NombreCompleto,
    bool EsPropiaDelTenantActual,
    IReadOnlyList<string> Roles,
    bool PendienteActivacion,
    bool Activa,
    bool PermisoConsultarAccesoDocumentosSensibles,
    Guid Version,
    Guid? CoordinadorUsuarioId = null,
    Guid? ClienteId = null)
{
    public PermisoDerechosDto? PermisoDerechos { get; init; }
}

public record NuevaCuentaUsuario(
    string Email,
    string NombreCompleto,
    Guid TenantId,
    Guid? CoordinadorUsuarioId,
    Guid? ClienteId,
    bool PermisoConsultarAccesoDocumentosSensibles)
{
    // El alta del Tenant propietario distingue los datos corregibles sin mostrar el mensaje de Identity.
    public bool DistinguirCorreoNoValido { get; init; }
}

public record DatosCuentaUsuario(
    string NombreCompleto,
    Guid? CoordinadorUsuarioId,
    Guid? ClienteId,
    bool PermisoConsultarAccesoDocumentosSensibles);

public enum DesenlaceCambioRol
{
    Cambiado,
    NoEncontrada,

    /// <summary>Quitar los roles anteriores falló: la cuenta conserva el suyo.</summary>
    FalloAlQuitarConservaElAnterior,

    /// <summary>Se quitaron los anteriores pero no se pudo poner el nuevo: la cuenta queda sin rol.</summary>
    FalloAlPonerQuedaSinRol,
    CuentaModificada,
}

public record ResultadoCambioRol(DesenlaceCambioRol Desenlace, string? MotivoIdentity = null);

public record CuentaCreada(Guid Id, Guid Version);

/// <summary>Token para la URL y versiones de la misma cuenta justo antes y después de la escritura de emisión.</summary>
public sealed record ActivacionEmitida(string TokenCodificado, Guid VersionAnterior, Guid VersionNueva)
{
    /// <summary>En la reemisión inicial solo el servidor conoce el Id al que corresponde el enlace.</summary>
    public Guid? UsuarioInicialId { get; init; }

    public override string ToString() => nameof(ActivacionEmitida);
}

/// <summary>La versión de Identity se conserva desde la lectura hasta la escritura. Un sello ausente nunca autoriza guardar.</summary>
public static class VersionCuenta
{
    public static readonly Error Modificada = Error.Crear(
        "Usuarios.CuentaModificada",
        "La cuenta ha cambiado. Vuelve a abrirla y revisa los datos antes de guardar.");

    public static Guid DesdeSello(string? sello) => Guid.TryParse(sello, out var version) ? version : Guid.Empty;

    public static bool Coincide(Guid esperada, Guid actual) => esperada != Guid.Empty && esperada == actual;
}
