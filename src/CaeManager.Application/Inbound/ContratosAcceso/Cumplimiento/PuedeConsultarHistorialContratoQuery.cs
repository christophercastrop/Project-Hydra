using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Tenants.Encargo;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.Cumplimiento;

/// <summary>Visibilidad de la acción en la ficha. La consulta a fecha vuelve a comprobar el acceso en cada lectura.</summary>
[AreaDelEncargo("ContratosAcceso")]
public sealed record PuedeConsultarHistorialContratoQuery(Guid ContratoAccesoId) : IRequest<bool>;

public sealed class PuedeConsultarHistorialContratoQueryHandler(IContratosAccesoQueryContext contratosContext,
    IAlcanceDatosService alcanceDatos, IAutorizacionInbound autorizacionInbound)
    : IRequestHandler<PuedeConsultarHistorialContratoQuery, bool>
{
    public async Task<bool> Handle(PuedeConsultarHistorialContratoQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.ValidarInbound, cancellationToken)
            || !await alcanceDatos.OperaDesdeElLadoDeGestionAsync(cancellationToken)
            || !await alcanceDatos.AlcanzaElTenantEnteroAsync(cancellationToken))
            return false;

        var centros = await alcanceDatos.ObtenerCentroIdsVisiblesAsync(cancellationToken);
        var contratos = contratosContext.ContratosAcceso.Where(c => c.Id == request.ContratoAccesoId);
        if (centros is not null)
            contratos = contratos.Where(c => centros.Contains(c.CentroId));
        contratos = await ContratoAccesoAutorizacion.VisiblesAsync(contratos, alcanceDatos, cancellationToken);
        return await contratos.AnyAsync(cancellationToken);
    }
}
