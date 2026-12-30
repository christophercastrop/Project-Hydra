using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.Tenants.Queries.ObtenerClientesAutorizados;
using MediatR;

namespace CaeManager.Application.Dashboard.Queries;

[AreaDelEncargo("Dashboard")]
public record ObtenerKpisGlobalesQuery : IRequest<KpisGlobalesDto>;

public record ClienteRiesgoDto(
    Guid TenantId,
    string Nombre,
    int DocumentosVencidos,
    int DocumentosUrgentes,
    int TasaCumplimientoDocumental,
    /// <summary>
    /// Igual que <see cref="KpisDashboardDto.SinCarteraAsignada"/> para este
    /// Cliente Delegante concreto — un Gestor CAE sin ninguna Asignación de
    /// Cartera ahí. La UI no debe pintar <see cref="TasaCumplimientoDocumental"/>
    /// como si fuera un SLA al día: 100% aquí es "no hay nada que evaluar",
    /// no "está al día" (ver <see cref="ObtenerKpisGlobalesQueryHandler.Fusionar"/>).
    /// </summary>
    bool SinCarteraAsignada = false,
    /// <summary>
    /// <see cref="KpisDashboardDto.CentrosBloqueados"/> de esta organización:
    /// Centros de Trabajo en <c>EstadoCentro.Bloqueado</c> según
    /// <c>ICalculoEstadoCentroService</c>, que desde 2026-10-03 solo lo causa la plataforma del Cliente empresarial (D-7).
    /// Con uno o más, la organización no está al día por alta que sea su tasa documental.
    /// </summary>
    int CentrosBloqueados = 0,
    /// <summary><see cref="KpisDashboardDto.SinDatos"/>: su 100% es «sin datos», no «al día».</summary>
    bool SinDatos = false,
    /// <summary><see cref="KpisDashboardDto.TrabajadoresBloqueados"/> de esta organización: con uno o más, tampoco está al día.</summary>
    int TrabajadoresBloqueados = 0)
{
    /// <summary>
    /// Si la organización puede presentarse en verde: con Asignación de Cartera
    /// de quien mira, con datos que medir, sin ningún Trabajador bloqueado y sin ningún Centro de Trabajo
    /// con bloqueo de la plataforma. La tasa documental decide el tramo solo entre las que
    /// cumplen esto; las demás nunca cuentan como verdes.
    /// </summary>
    public bool AdmiteVeredictoVerde => !SinCarteraAsignada && !SinDatos && !TieneBloqueos;

    /// <summary>Algún Trabajador bloqueado o algún Centro de Trabajo con bloqueo de la plataforma: la organización no está al día.</summary>
    public bool TieneBloqueos => CentrosBloqueados > 0 || TrabajadoresBloqueados > 0;
}

/// <param name="TasaCumplimientoDocumentalPromedio">
/// Media documental ponderada (ver <see cref="ObtenerKpisGlobalesQueryHandler.Fusionar"/>).
/// Vale 100 cuando <paramref name="HayCumplimientoDocumentalQueMedir"/> es
/// false, y ese 100 no se pinta.
/// </param>
/// <param name="CentrosBloqueados">Suma de <see cref="ClienteRiesgoDto.CentrosBloqueados"/> de todas las organizaciones.</param>
/// <param name="TrabajadoresBloqueados">Suma de <see cref="ClienteRiesgoDto.TrabajadoresBloqueados"/> de todas las organizaciones.</param>
/// <param name="HayCumplimientoDocumentalQueMedir">
/// Algún Centro visible exige documentación de Trabajador o de Empresa. Sin requisitos no hay porcentaje.
/// </param>
public record KpisGlobalesDto(
    int TotalClientes,
    int DocumentosVencidos,
    int DocumentosUrgentes,
    int DocumentosProximos,
    int TrabajadoresActivos,
    int Centros,
    int TasaCumplimientoDocumentalPromedio,
    IReadOnlyList<ClienteRiesgoDto> ClientesConMasRiesgo,
    int CentrosBloqueados = 0,
    bool HayCumplimientoDocumentalQueMedir = false,
    int TrabajadoresBloqueados = 0);

/// <summary>
/// Visión de cartera: agrega los KPI de <see cref="ObtenerKpisDashboardQuery"/>
/// entre todos los Clientes autorizados del usuario actual (su tenant de
/// origen más cualquier Delegated Workspace activo, ver ADR-004). No cruza
/// nunca el filtro global de tenant con una query propia — reutiliza la
/// misma Query de un solo tenant N veces, una por tenant, "sellada" con
/// <see cref="AmbitoTenantExplicito"/> (mismo patrón que usan los seeders de
/// demo), y suma/ordena en memoria. Para un usuario sin ningún Delegated
/// Workspace, el resultado tiene un único Cliente — su propio tenant — y esta
/// vista coincide con el Dashboard de siempre salvo por el envoltorio de
/// "cartera" (ver Project-Hydra-Negocio/tecnico/ROADMAP.md, Fase 51, Capa de Reporting).
/// </summary>
public class ObtenerKpisGlobalesQueryHandler(IMediator mediator)
    : IRequestHandler<ObtenerKpisGlobalesQuery, KpisGlobalesDto>
{
    public async Task<KpisGlobalesDto> Handle(ObtenerKpisGlobalesQuery request, CancellationToken cancellationToken)
    {
        var clientes = await mediator.Send(new ObtenerClientesAutorizadosQuery(), cancellationToken);

        var porCliente = new List<(ClienteAutorizadoDto Cliente, KpisDashboardDto Kpis)>();

        foreach (var cliente in clientes)
        {
            using (AmbitoTenantExplicito.Establecer(cliente.TenantId))
            {
                var kpis = await mediator.Send(new ObtenerKpisDashboardQuery(), cancellationToken);
                porCliente.Add((cliente, kpis));
            }
        }

        return Fusionar(porCliente);
    }

    /// <summary>
    /// Fórmulas de merge, pura y sin dependencias de infraestructura — mismo
    /// motivo y mismo patrón que <c>ObtenerDashboardEjecutivoQueryHandler.Fusionar</c>.
    ///
    /// <para>
    /// Se suman los pares al día y los exigidos de cada Tenant beneficiario con cartera y se redondea una vez.
    /// Sin requisitos el 100 es neutro y no se presenta.
    /// </para>
    ///
    /// <para>
    /// La media es documental y no ve los Trabajadores bloqueados ni los Centros de Trabajo con bloqueo de la plataforma (D-7):
    /// se suman aparte en <c>TrabajadoresBloqueados</c> y <c>CentrosBloqueados</c>, y una organización con
    /// alguno nunca admite veredicto verde
    /// (<see cref="ClienteRiesgoDto.AdmiteVeredictoVerde"/>).
    /// </para>
    /// </summary>
    public static KpisGlobalesDto Fusionar(IReadOnlyList<(ClienteAutorizadoDto Cliente, KpisDashboardDto Kpis)> porCliente)
    {
        // Vencidos, urgentes y próximos como los cuentan Alertas y Mi trabajo (de Trabajador y de Empresa): la fila de cada
        // Empresa gestionada en Inicio y en Visión de cartera da la misma cifra que esas pantallas para ese Tenant.
        var vencidos = porCliente.Sum(p => p.Kpis.VencidosComoEnAlertas);
        var urgentes = porCliente.Sum(p => p.Kpis.UrgentesComoEnAlertas);
        var proximos = porCliente.Sum(p => p.Kpis.ProximosComoEnAlertas);
        var trabajadores = porCliente.Sum(p => p.Kpis.TrabajadoresActivos);
        var centros = porCliente.Sum(p => p.Kpis.Centros);

        var total = CumplimientoExigidoDelAmbito.DeCartera(porCliente.Select(p => p.Kpis));
        var tasaPromedio = total.Porcentaje ?? 100;

        var clientesConMasRiesgo = porCliente
            .Select(p => new ClienteRiesgoDto(
                p.Cliente.TenantId, p.Cliente.Nombre, p.Kpis.VencidosComoEnAlertas, p.Kpis.UrgentesComoEnAlertas,
                p.Kpis.TasaCumplimientoDocumental, p.Kpis.SinCarteraAsignada,
                p.Kpis.CentrosBloqueados, p.Kpis.SinDatos, p.Kpis.TrabajadoresBloqueados))
            .OrderByDescending(c => c.DocumentosVencidos)
            .ThenByDescending(c => c.DocumentosUrgentes)
            .ThenBy(c => c.Nombre, StringComparer.Ordinal)
            .ThenBy(c => c.TenantId)
            .ToList();

        return new KpisGlobalesDto(
            TotalClientes: porCliente.Count,
            DocumentosVencidos: vencidos,
            DocumentosUrgentes: urgentes,
            DocumentosProximos: proximos,
            TrabajadoresActivos: trabajadores,
            Centros: centros,
            TasaCumplimientoDocumentalPromedio: tasaPromedio,
            ClientesConMasRiesgo: clientesConMasRiesgo,
            CentrosBloqueados: porCliente.Sum(p => p.Kpis.CentrosBloqueados),
            HayCumplimientoDocumentalQueMedir: total.Requeridos > 0,
            TrabajadoresBloqueados: porCliente.Sum(p => p.Kpis.TrabajadoresBloqueados));
    }
}
