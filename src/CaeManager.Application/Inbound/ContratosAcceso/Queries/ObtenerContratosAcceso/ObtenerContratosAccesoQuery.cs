using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.Inbound.Requisitos.Queries;
using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratosAcceso;

/// <param name="CentroId">Solo los contratos de este Centro de trabajo.</param>
/// <param name="EmpresaContratistaId">Solo los contratos en los que esta Empresa contratista tiene una participación activa
/// (IN-44): una retirada o anulada ya no cuenta, aunque siga siendo la del contrato en la columna de compatibilidad.</param>
/// <param name="SoloVigentesEn">Solo los vigentes ese día, con el criterio de <see cref="ContratoAcceso.EstaVigenteEn"/>.</param>
/// <param name="SoloProximosAVencer">Solo los Activos o Suspendidos sin cierre real cuyo fin contratado cae desde hoy
/// hasta <paramref name="DiasParaVencer"/> días después, ambos incluidos. Hoy es el día de negocio de Europe/Madrid.</param>
/// <param name="DiasParaVencer">Plazo del filtro de vencimiento, 30 días por defecto. Cero incluye solo hoy.
/// Un plazo negativo da un resultado vacío.</param>
[AreaDelEncargo("ContratosAcceso")]
public record ObtenerContratosAccesoQuery(
    Guid? CentroId = null, Guid? EmpresaContratistaId = null, DateOnly? SoloVigentesEn = null,
    bool SoloProximosAVencer = false, int DiasParaVencer = ObtenerContratosAccesoQuery.DiasDeAvisoDeVencimiento)
    : IRequest<IReadOnlyList<ContratoAccesoDto>>
{
    public const int DiasDeAvisoDeVencimiento = 30;

    /// <summary>Plantillas visibles del listado de requisitos para las que se consulta el uso.</summary>
    public IReadOnlyCollection<PlantillaRequisitosResumenDto>? Plantillas { get; init; }

    /// <summary>Para ordenar, filtrar y contar antes de paginar. Omite las Participaciones de Empresa.</summary>
    public bool SoloIndice { get; init; }

    public bool SoloVencidosSinCierre { get; init; }

    /// <summary>Contratos de la página ya ordenada por la pantalla. No amplía la Asignación de Cartera.</summary>
    public IReadOnlyList<Guid>? IdsPagina { get; init; }
}

/// <summary>
/// Listado acotado por el mismo alcance que <c>ObtenerContratoAccesoPorIdQuery</c>: los Clientes empresariales visibles
/// del actor (sin restricción para acceso total). Primero los vencidos sin cierre y después por inicio descendente.
/// </summary>
public class ObtenerContratosAccesoQueryHandler(
    IContratosAccesoQueryContext contratosContext, IAlcanceDatosService alcanceDatos, IPoliticaNotaInterna politicaNotaInterna,
    IAutorizacionInbound autorizacionInbound, RecuentoAsignacionesPagina recuento)
    : IRequestHandler<ObtenerContratosAccesoQuery, IReadOnlyList<ContratoAccesoDto>>
{
    public async Task<IReadOnlyList<ContratoAccesoDto>> Handle(ObtenerContratosAccesoQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.LeerInbound, cancellationToken))
            return [];

        var consulta = contratosContext.ContratosAcceso.AsNoTracking();

        var clienteIdsVisibles = await alcanceDatos.ObtenerClienteIdsVisiblesAsync(cancellationToken);
        if (clienteIdsVisibles is not null)
            consulta = consulta.Where(c => clienteIdsVisibles.Contains(c.ClienteEmpresarialId));

        if (request.CentroId is { } centroId)
            consulta = consulta.Where(c => c.CentroId == centroId);
        if (request.EmpresaContratistaId is { } empresaContratistaId)
            consulta = consulta.Where(c => c.Participaciones.Any(
                p => p.EmpresaContratistaId == empresaContratistaId && p.Estado == EstadoParticipacionContrato.Activa));
        if (request.SoloVigentesEn is { } fecha)
            consulta = consulta.Where(ContratoAcceso.EstaVigenteEn(fecha));

        var hoy = DiaDeNegocio.Hoy();
        System.Linq.Expressions.Expression<Func<ContratoAcceso, bool>> vencido = c => c.FechaFin != null && c.FechaFin < hoy
            && c.FechaCierreReal == null && (c.Estado == EstadoContratoAcceso.Activo || c.Estado == EstadoContratoAcceso.Suspendido);
        if (request.SoloVencidosSinCierre)
            consulta = consulta.Where(vencido);
        if (request.SoloProximosAVencer)
        {
            if (request.DiasParaVencer < 0)
                return [];

            var hasta = hoy.AddDays(Math.Min(request.DiasParaVencer, DateOnly.MaxValue.DayNumber - hoy.DayNumber));
            // Un Activo o Suspendido con cierre real tiene estado efectivo Finalizado.
            consulta = consulta.Where(c => c.FechaFin >= hoy && c.FechaFin <= hasta && c.FechaCierreReal == null
                && (c.Estado == EstadoContratoAcceso.Activo || c.Estado == EstadoContratoAcceso.Suspendido));
        }

        if (request.IdsPagina is { } ids)
            consulta = consulta.Where(c => ids.Contains(c.Id));

        if (!request.SoloIndice)
            consulta = consulta.Include(c => c.Participaciones);
        var contratos = await consulta
            .OrderByDescending(vencido).ThenByDescending(c => c.FechaInicio).ThenBy(c => c.Id)
            .ToListAsync(cancellationToken);

        var conNotaInterna = await politicaNotaInterna.PuedeLeerAsync(cancellationToken);
        var usos = request.Plantillas is { Count: > 0 } plantillas && contratos.Count > 0
            && await alcanceDatos.OperaDesdeElLadoDeGestionAsync(cancellationToken)
            ? await PlantillasQueAlcanzanContrato.PorContratoAsync(contratosContext, contratos, plantillas, cancellationToken)
            : null;

        // El índice, las descargas y los selectores no muestran el aviso.
        var porDecidir = !request.SoloIndice && request.IdsPagina is not null && contratos.Count > 0
            ? await recuento.LeerAsync(contratosContext, alcanceDatos, autorizacionInbound,
                contratos.Select(c => c.Id).ToArray(), cancellationToken)
            : null;

        return contratos.Select(c =>
        {
            var dto = ContratoAccesoDto.Desde(c, hoy, conNotaInterna, incluirParticipaciones: !request.SoloIndice);
            if (porDecidir is not null && porDecidir.TryGetValue(c.Id, out var pendientes))
                dto = dto with { AsignacionesPorDecidir = pendientes };
            return usos is null ? dto : dto with { PlantillaIds = usos[c.Id] };
        }).ToList();
    }
}
