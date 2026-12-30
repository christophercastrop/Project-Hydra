using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Inbound.Configuracion;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ConfiguracionTenant;

/// <summary>Lectura de la configuración de Inbound del Tenant activo y de su historial (IN-40b). Solo lectura.</summary>
public interface IConfiguracionInboundQueryContext
{
    IQueryable<ConfiguracionInboundTenant> ConfiguracionesInboundTenant { get; }
    IQueryable<CambioConfiguracionInbound> CambiosConfiguracionInbound { get; }
}

/// <param name="Codigo">«C-1» a «C-10», el código de la cadena en el plan y en el historial.</param>
public sealed record InterruptorCadenaInboundDto(CadenaInbound Cadena, string Codigo, ModoCadena Modo);

public sealed record CambioConfiguracionInboundDto(
    int VersionAnterior,
    int VersionNueva,
    string Ajuste,
    string ValorAnterior,
    string ValorNuevo,
    Guid CambiadoPorUsuarioId,
    DateTime CambiadoEnUtc)
{
    public Guid? ClienteEmpresarialId { get; init; }
}

/// <param name="NumeroVersion">
/// La que <see cref="CambiarInterruptorCadenaInboundCommand.VersionEsperada"/> espera de vuelta; 0 en la de por omisión.
/// </param>
/// <param name="EsPorOmision">El Tenant TCE no ha cambiado nada: valen los valores por omisión y no hay fila guardada.</param>
/// <param name="Cadenas">Las diez cadenas, de C-1 a C-10, con su interruptor.</param>
/// <param name="Historial">Los cambios, del más reciente al más antiguo, como mucho <see cref="ObtenerConfiguracionInboundQuery.MaximoCambiosHistorial"/>.</param>
public sealed record ConfiguracionInboundDto(
    int NumeroVersion,
    bool EsPorOmision,
    IReadOnlyList<InterruptorCadenaInboundDto> Cadenas,
    ModoAltaPorCif AltaPorCif,
    IReadOnlyList<CambioConfiguracionInboundDto> Historial)
{
    public ModoAltaSubcontratacion AltaSubcontratacion { get; init; } = ConfiguracionInboundTenant.AltaSubcontratacionPorOmision;
    public bool RevalidacionIdentidadActiva { get; init; }
    public int? PlazoRegistrosAccesoDias { get; init; }
}

/// <summary>
/// La configuración de Inbound del Tenant TCE activo (IN-40b), o la de por omisión si todavía no ha cambiado nada, con su
/// historial. Nulo sin <see cref="CapacidadInbound.GobernarInbound"/> (el Administrador del Tenant TCE en su propio Tenant,
/// como los demás ajustes de gobierno de la pantalla 20) o si el Tenant activo no tiene la línea Inbound vigente: el
/// Administrador de un Tenant TEC en su propio Tenant también tiene el papel de origen, y no es un Tenant TCE.
///
/// <para>
/// Es configuración del Tenant entero, no filas de una cartera: no se recorta por Asignación de Cartera (el Administrador
/// en su propio Tenant no la tiene). Soporte TALVEG no la lee: una Sesión Privilegiada no tiene capacidad de Inbound, y la
/// base tampoco le da SELECT sobre las dos tablas.
/// </para>
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public record ObtenerConfiguracionInboundQuery : IRequest<ConfiguracionInboundDto?>
{
    public const int MaximoCambiosHistorial = 100;

    /// <summary>Para continuar el historial, la VersionNueva del último cambio leído (excluida). Nulo pide los más recientes.</summary>
    public Guid? ClienteEmpresarialId { get; init; }
    public int? AntesDeVersion { get; init; }
}

public class ObtenerConfiguracionInboundQueryHandler(
    IConfiguracionInboundQueryContext contexto,
    IAutorizacionInbound autorizacionInbound,
    ISender mediador)
    : IRequestHandler<ObtenerConfiguracionInboundQuery, ConfiguracionInboundDto?>
{
    public async Task<ConfiguracionInboundDto?> Handle(ObtenerConfiguracionInboundQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GobernarInbound, cancellationToken))
            return null;

        if (!await mediador.Send(new LineaInboundVigenteQuery(), cancellationToken))
            return null;

        var guardada = await contexto.ConfiguracionesInboundTenant.AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        var configuracion = guardada ?? ConfiguracionInboundTenant.PorOmision();

        IReadOnlyList<CambioConfiguracionInboundDto> historial = guardada is null
            ? []
            : await contexto.CambiosConfiguracionInbound
                .Where(c => c.ConfiguracionInboundTenantId == guardada.Id && c.VersionNueva <= guardada.NumeroVersion)
                .Where(c => request.AntesDeVersion == null || c.VersionNueva < request.AntesDeVersion)
                .OrderByDescending(c => c.VersionNueva)
                .Take(ObtenerConfiguracionInboundQuery.MaximoCambiosHistorial)
                .Select(c => new CambioConfiguracionInboundDto(
                    c.VersionAnterior, c.VersionNueva, c.Ajuste, c.ValorAnterior, c.ValorNuevo, c.CambiadoPorUsuarioId,
                    c.CambiadoEnUtc)
                { ClienteEmpresarialId = c.ClienteEmpresarialDelAjusteId })
                .ToListAsync(cancellationToken);

        return new ConfiguracionInboundDto(
            configuracion.NumeroVersion,
            guardada is null,
            [.. Enum.GetValues<CadenaInbound>().Select(c =>
                new InterruptorCadenaInboundDto(c, CambioConfiguracionInbound.CodigoDe(c), configuracion.ModoDe(c)))],
            configuracion.AltaPorCif,
            historial)
        {
            RevalidacionIdentidadActiva = request.ClienteEmpresarialId is { } cliente
                && configuracion.RevalidaAlCambiarIdentidad(cliente),
            AltaSubcontratacion = configuracion.AltaSubcontratacion,
            PlazoRegistrosAccesoDias = configuracion.PlazoRegistrosAccesoDias
        };
    }
}
