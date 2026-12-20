using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using MediatR;

namespace CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;

/// <summary>
/// Por qué «Aptos hoy» sale vacío: si el Centro tiene hoy algún Trabajador con asignación individual confirmada y vigente en un
/// contrato de acceso que cuenta hoy y que el Gestor CAE ve. Responde sí o no, sin nombres ni recuentos. Nulo a quien no tiene
/// <see cref="CapacidadInbound.ValidarInbound"/> o no ve el Centro, sin ningún contrato así y cuando una Empresa contratista tiene
/// más de una participación vigente en el mismo contrato: la aptitud no elige entre ellas y aquí tampoco se sabe. La pantalla
/// conserva entonces un texto que no afirma nada sobre las asignaciones. El «no» vale solo para los contratos que ve, y lo dice.
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public record ObtenerHayAsignadosEnCentroQuery(Guid CentroId) : IRequest<bool?>;

/// <summary>
/// Mira los mismos contratos, participaciones y asignaciones que la evaluación de aptitud
/// (<see cref="EvaluadorAptitudInbound.ContratosEvaluablesAsync"/> y <see cref="ValoradorRequisitoInbound.AsignacionesDelLoteAsync"/>).
/// </summary>
public class ObtenerHayAsignadosEnCentroQueryHandler(
    IContratosAccesoQueryContext contratosContext,
    IAlcanceDatosService alcanceDatos,
    IAutorizacionInbound autorizacionInbound)
    : IRequestHandler<ObtenerHayAsignadosEnCentroQuery, bool?>
{
    public async Task<bool?> Handle(ObtenerHayAsignadosEnCentroQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.ValidarInbound, cancellationToken))
            return null;

        var hoy = DiaDeNegocio.Hoy();
        if (await EvaluadorAptitudInbound.ContratosEvaluablesAsync(
                contratosContext, alcanceDatos, request.CentroId, porCartera: true, hoy, cancellationToken) is not { Visibles.Count: > 0 } evaluables)
            return null;

        var participantes = evaluables.Visibles.SelectMany(c => c.Participaciones
            .Where(p => p.TenantContratistaId is not null && p.VigenteEn(hoy))
            .Select(p => (Tenant: p.TenantContratistaId!.Value, Contrato: c))).Distinct().ToList();
        // El mismo criterio que la evaluación: más de una participación vigente del mismo Tenant no da ninguna. Con alguna así, ni
        // «no hay asignados» ni «ninguno tiene un documento validado» se pueden afirmar del Centro.
        if (participantes.Any(p => p.Contrato.ParticipacionVigenteDe(p.Tenant, hoy) is null))
            return null;
        return (await ValoradorRequisitoInbound.AsignacionesDelLoteAsync(
            contratosContext, participantes.Select(p => (p.Tenant, p.Contrato.Id)), trabajadorId: null,
            _ => request.CentroId, cancellationToken)).Count > 0;
    }
}
