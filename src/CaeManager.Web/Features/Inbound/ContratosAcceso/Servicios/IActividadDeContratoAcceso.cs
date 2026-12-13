using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerActividadContratosAcceso;
using MediatR;

namespace CaeManager.Web.Features.Inbound.ContratosAcceso.Servicios;

/// <summary>
/// Lo que ocurre dentro de un contrato de acceso y que el listado y el detalle enseñan al lado de sus condiciones:
/// Trabajadores confirmados, solicitudes y requerimientos pendientes y Empresas subcontratadas.
/// Un indicador sin fuente queda a null.
/// </summary>
public sealed record ActividadDeContrato(
    int TrabajadoresAsignados, int? SolicitudesPendientes = null, int? RequerimientosPendientes = null, int? Subcontratas = null);

/// <summary>
/// Lectura por lotes de la actividad de los contratos de acceso. Un contrato ausente del resultado significa «sin dato».
/// </summary>
public interface IActividadDeContratoAcceso
{
    Task<IReadOnlyDictionary<Guid, ActividadDeContrato>> ObtenerAsync(
        IReadOnlyCollection<Guid> contratoIds, CancellationToken cancellationToken = default);
}

public sealed class ActividadDeContratoAccesoConBackend(IMediator mediator) : IActividadDeContratoAcceso
{
    public async Task<IReadOnlyDictionary<Guid, ActividadDeContrato>> ObtenerAsync(
        IReadOnlyCollection<Guid> contratoIds, CancellationToken cancellationToken = default)
    {
        try
        {
            var confirmadas = await mediator.Send(new ObtenerActividadContratosAccesoQuery(contratoIds), cancellationToken);
            return confirmadas.ToDictionary(par => par.Key, par => new ActividadDeContrato(par.Value));
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // La actividad es complementaria. La lista y la ficha conservan las condiciones del contrato.
            return new Dictionary<Guid, ActividadDeContrato>();
        }
    }
}
