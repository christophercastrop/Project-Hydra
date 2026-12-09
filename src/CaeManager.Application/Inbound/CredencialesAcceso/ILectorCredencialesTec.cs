namespace CaeManager.Application.Inbound.CredencialesAcceso;

/// <summary>
/// Lectura entre Tenants del carné del Trabajador (control de acceso físico, AF-04): las credenciales que cada Tenant TCE
/// emitió a los Trabajadores del Tenant TEC del contexto firmado, por la función <c>app_inbound_tec_credenciales()</c>
/// (migración <c>AnadeLecturaCredencialesTec</c>). Solo credenciales cuyo origen es el Tenant TEC, solo por contratos de
/// acceso que pasan el gate D10 y en los que el Trabajador tiene evidencia y una Asignación individual confirmada y vigente
/// para ese contrato y su Centro (migración <c>AnadeAsignacionConfirmadaParaTce</c>). No recibe ningún Tenant: lo pone el
/// contexto firmado. No firma: el token lo firma <see cref="IFirmanteCredencialAcceso"/> con lo que devuelve.
/// </summary>
public interface ILectorCredencialesTec
{
    Task<IReadOnlyList<CredencialTecDto>> CredencialesAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Una credencial en un Centro (P-4: sin ninguna identidad de persona del Tenant TCE ni motivo). <see cref="Serie"/> y
/// <see cref="VigenteHasta"/> solo llegan con <see cref="Disponible"/>; <see cref="VigenteHasta"/> nulo con
/// <see cref="Disponible"/> es un contrato sin fecha de fin. <see cref="TrabajadorOrigenId"/> es el Trabajador del propio
/// Tenant TEC. <see cref="FechaDatosUtc"/> es el instante en que se leyeron los datos.
/// </summary>
public sealed record CredencialTecDto(
    Guid CredencialId,
    Guid TenantTceId,
    string TenantTceNombre,
    Guid TrabajadorOrigenId,
    bool Disponible,
    int? Serie,
    Guid CentroId,
    string CentroNombre,
    DateOnly? VigenteHasta,
    DateTime FechaDatosUtc);
