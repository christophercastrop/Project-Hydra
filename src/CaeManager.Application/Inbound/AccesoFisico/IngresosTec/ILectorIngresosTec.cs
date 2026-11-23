using CaeManager.Domain.Inbound.AccesoFisico;

namespace CaeManager.Application.Inbound.AccesoFisico.IngresosTec;

/// <summary>
/// Lectura entre Tenants de los ingresos de los Trabajadores del Tenant TEC del contexto firmado (control de acceso físico,
/// AF-15): las entradas, con su salida, que cada Tenant TCE registró en su bitácora, por la función
/// <c>app_inbound_tec_ingresos(p_desde, p_hasta)</c> (migración <c>AnadeLecturaIngresosTec</c>). Solo sujetos cuyo origen es el
/// Tenant TEC (las subcontratas quedan fuera, X-9) y solo por contratos de acceso que pasan el gate D10. No recibe ningún
/// Tenant: lo pone el contexto firmado; el rango son días peninsulares de la entrada, ambos incluidos.
/// </summary>
public interface ILectorIngresosTec
{
    Task<IReadOnlyList<IngresoTecFilaDto>> IngresosAsync(DateOnly desde, DateOnly hasta, CancellationToken cancellationToken = default);
}

/// <summary>
/// Una entrada y, si la hay, su salida (P-4: sin quién registró, sin punto de acceso, sin veredicto ni instantánea del
/// sujeto). <see cref="TrabajadorOrigenId"/> es el Trabajador del propio Tenant TEC. <see cref="SalidaUtc"/> y
/// <see cref="MedioSalida"/> son nulos a la vez cuando la entrada no tiene salida por el mismo contrato de acceso (una salida
/// registrada por el contrato de otro Tenant TEC principal no se empareja, X-9).
/// </summary>
public sealed record IngresoTecFilaDto(
    Guid TenantTceId,
    string TenantTceNombre,
    Guid CentroId,
    string CentroNombre,
    Guid TrabajadorOrigenId,
    DateTime EntradaUtc,
    MedioRegistroAcceso MedioEntrada,
    DateTime? SalidaUtc,
    MedioRegistroAcceso? MedioSalida);
