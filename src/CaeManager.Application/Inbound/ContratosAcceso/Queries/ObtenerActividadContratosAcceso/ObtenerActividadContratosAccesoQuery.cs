using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerActividadContratosAcceso;

/// <summary>
/// Asignaciones que ocupan cupo por contrato visible, activo y vigente hoy, también con la Empresa contratista dada de baja, que ya
/// no dan acceso. La ausencia de un contrato significa «sin dato»:
/// también un contrato suspendido o sin empezar, aunque el servidor ya le aplique el cupo al confirmar.
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public record ObtenerActividadContratosAccesoQuery(IReadOnlyCollection<Guid> ContratoIds)
    : IRequest<IReadOnlyDictionary<Guid, int>>;

public class ObtenerActividadContratosAccesoQueryHandler(
    IContratosAccesoQueryContext contratosContext, IAlcanceDatosService alcanceDatos,
    IAutorizacionInbound autorizacionInbound, ITenantActual tenantActual, ISender sender)
    : IRequestHandler<ObtenerActividadContratosAccesoQuery, IReadOnlyDictionary<Guid, int>>
{
    public async Task<IReadOnlyDictionary<Guid, int>> Handle(
        ObtenerActividadContratosAccesoQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.LeerInbound, cancellationToken)
            || tenantActual.TenantId is not { } tenantId || request.ContratoIds.Count == 0)
            return new Dictionary<Guid, int>();

        var hoy = DiaDeNegocio.Hoy();
        var visibles = await ContratoAccesoAutorizacion.VisiblesAsync(
            contratosContext.ContratosAcceso.AsNoTracking()
                .Where(c => c.TenantId == tenantId && request.ContratoIds.Contains(c.Id))
                .Where(c => c.Estado == EstadoContratoAcceso.Activo && c.TenantContratistaId != null)
                .Where(ContratoAcceso.EstaVigenteEn(hoy)), alcanceDatos, cancellationToken);
        var centros = await alcanceDatos.ObtenerCentroIdsVisiblesAsync(cancellationToken);
        if (centros is not null)
            visibles = visibles.Where(c => centros.Contains(c.CentroId));

        return await contratosContext.EnInstantaneaDeLecturaAsync(async ct =>
        {
            // Solo se puede distinguir cero de «sin dato» dentro del universo que lee la función del Tenant TCE.
            var resultado = new Dictionary<Guid, int>();
            var contratos = await visibles.Include(c => c.Participaciones).ToListAsync(ct);
            if (contratos.Count == 0 || !await sender.Send(new LineaInboundVigenteQuery(), ct))
                return resultado;

            foreach (var lote in contratos
                .Where(c => c.ParticipacionVigenteDe(c.TenantContratistaId!.Value, hoy) is not null)
                .GroupBy(c => c.TenantContratistaId!.Value))
            {
                // La lectura C4 ya aplica el criterio del cupo de confirmación, incluidas las bajas y anonimizaciones.
                var confirmadas = await contratosContext.ListarAsignacionesConfirmadasAsync(lote.Key, null, null, ct, conEmpresaDeBaja: true);
                var porContrato = confirmadas.CountBy(a => (a.ContratoAccesoId, a.CentroId)).ToDictionary();
                foreach (var contrato in lote)
                    resultado.Add(contrato.Id, porContrato.GetValueOrDefault((contrato.Id, contrato.CentroId)));
            }
            return resultado;
        }, cancellationToken);
    }
}
