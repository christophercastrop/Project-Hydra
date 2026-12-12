namespace CaeManager.Web.Features.Inbound.TenantTec.Servicios;

/// <summary>Cómo tiene la Empresa contratista a un Cliente que le dio de alta en contratos de acceso.</summary>
public enum ConfirmacionClienteTec
{
    /// <summary>Todavía no lo ha confirmado ni declinado: «Cliente nuevo: sin confirmar».</summary>
    SinConfirmar,
    Confirmado,

    /// <summary>Declinado: se puede revertir confirmándolo, y sus contratos siguen pendientes.</summary>
    Declinado,
}

/// <summary>El estado de un contrato de acceso visto desde la Empresa contratista. La pantalla nunca enseña el valor en crudo.</summary>
public enum EstadoContratoTec
{
    PendienteDeAceptar,
    Activo,
    Suspendido,
    Finalizado,
    Cancelado,

    /// <summary>Rechazado por la Empresa contratista: es definitivo y no tiene ninguna acción.</summary>
    Rechazado,
}

public sealed record ContratoAccesoTec(Guid ContratoAccesoId, string Centro, EstadoContratoTec Estado, DateOnly FechaInicio, DateOnly? FechaFin);

/// <summary>Un Cliente con sus contratos de acceso. <paramref name="TenantTceId"/> es lo que identifica al Cliente en los Commands.</summary>
public sealed record ClienteContratosTec(Guid TenantTceId, string Cliente, ConfirmacionClienteTec Confirmacion, IReadOnlyList<ContratoAccesoTec> Contratos);

public sealed record PanoramaContratosTec(IReadOnlyList<ClienteContratosTec> Clientes, bool TieneCuentaPropiaAdministradora);

/// <summary>
/// Lo que respondió una decisión sobre los contratos de acceso. <paramref name="Mensaje"/> es el motivo, ya traducido, de un
/// fallo de negocio. <paramref name="ContratosAceptados"/>: los pendientes que se aceptaron al confirmar al Cliente.
/// <paramref name="SinPermisoParaDecidir"/>: el handler dijo que quien mira no puede decidir (no es Administrador con cuenta
/// propia de la Empresa contratista); la pantalla pasa a solo lectura.
/// </summary>
public sealed record RespuestaDecisionTec(
    ResultadoAccionTec Resultado, string? Mensaje = null, int ContratosAceptados = 0, bool SinPermisoParaDecidir = false);

/// <summary>
/// «Contratos de acceso» de la Empresa contratista (maqueta «Acceso a Centros · confirmar, asignar y emitir», tableros 1.3
/// a 1.5): la lista por Cliente, confirmar al Cliente y aceptar un contrato suelto. Declinar al Cliente y rechazar un contrato
/// no se ofrecen (ver la página). La autoridad la deciden los handlers; los adaptadores solo traducen.
/// </summary>
public interface IContratosAccesoTenantTec
{
    /// <summary>Los Clientes con contratos de acceso; null si quien lo pide no puede verlos.</summary>
    Task<PanoramaContratosTec?> ObtenerAsync(CancellationToken ct = default);

    /// <summary>Confirma al Cliente; acepta a la vez todos sus contratos pendientes.</summary>
    Task<RespuestaDecisionTec> ConfirmarClienteAsync(Guid tenantTceId, CancellationToken ct = default);

    Task<RespuestaDecisionTec> AceptarContratoAsync(Guid contratoAccesoId, CancellationToken ct = default);
}
