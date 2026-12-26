using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.ContratosAcceso.Informes;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Common;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;

/// <summary>Una autorización por Trabajador y Centro, con la misma evaluación de Aptos hoy y lecturas agrupadas.</summary>
[AreaDelEncargo("ContratosAcceso")]
public sealed record ContarAutorizacionesHoyQuery : IRequest<int?>;

public sealed class ContarAutorizacionesHoyQueryHandler(
    IContratosAccesoQueryContext contratos, IEvidenciasInboundQueryContext evidencias,
    IPlantillasRequisitosQueryContext plantillas, ITiposDocumentoQueryContext tipos,
    IAlcanceDatosService alcance, IAutorizacionInbound autorizacion, ISender mediador,
    ITenantActual tenant, ICurrentUserService usuario, IInvalidadorAlcance invalidador)
    : IRequestHandler<ContarAutorizacionesHoyQuery, int?>
{
    public async Task<int?> Handle(ContarAutorizacionesHoyQuery request, CancellationToken ct)
    {
        if (!await autorizacion.TieneAsync(CapacidadInbound.LeerInbound, ct)
            || tenant.TenantId is not { } propietario || propietario == Guid.Empty
            || await usuario.ObtenerUsuarioActualIdAsync() is not { } id || id == Guid.Empty
            || contratos.HayTransaccionAbierta)
            return null;

        invalidador.Invalidar();
        if (!await alcance.OperaDesdeElLadoDeGestionAsync(ct)
            || !await mediador.Send(new LineaInboundVigenteQuery(), ct))
            return null;

        var dia = DiaDeNegocio.Hoy();
        var empresas = (await ContratoAccesoAutorizacion.CarteraDeClientesEmpresarialesAsync(alcance, ct))?.ToHashSet();
        var visibles = (await alcance.ObtenerCentroIdsVisiblesAsync(ct))?.ToHashSet();
        var candidatos = await ValoracionCumplimientoInbound.CentrosDelInformeAsync(contratos, alcance, dia, ct);
        if (candidatos.Count == 0)
            return 0;
        var ids = await contratos.CentrosVigentes.Where(c => candidatos.Contains(c)).Distinct().ToListAsync(ct);
        var reemisiones = new HashSet<(Guid TenantTec, Guid Trabajador, Guid Contrato)>();
        var centros = await ValoracionCumplimientoInbound.CargarCentrosAsync(
            contratos, evidencias, plantillas, tipos, alcance, ids, dia, ct, reemisiones: reemisiones);
        var total = 0;
        foreach (var centro in centros)
        {
            var evaluacion = EvaluadorAptitudInbound.EvaluarDia(centro.Contratos, dia, centro.Exigencias,
                centro.Evidencias, centro.AsignadosDeAptitud!, centro.ConclusionesDelCentro, reemisiones, null, ct);
            total += evaluacion.Trabajadores.Count(t => t.Dto.Estado is EstadoAptitudInbound.Apto or EstadoAptitudInbound.EnTolerancia);
        }
        invalidador.Invalidar();
        if (tenant.TenantId != propietario || await usuario.ObtenerUsuarioActualIdAsync() != id
            || !await alcance.OperaDesdeElLadoDeGestionAsync(ct)
            || !ObtenerInicioInboundQueryHandler.MismaCartera(empresas, await ContratoAccesoAutorizacion.CarteraDeClientesEmpresarialesAsync(alcance, ct))
            || !ObtenerInicioInboundQueryHandler.MismaCartera(visibles, await alcance.ObtenerCentroIdsVisiblesAsync(ct))
            || !await autorizacion.TieneAsync(CapacidadInbound.LeerInbound, ct)
            || !await mediador.Send(new LineaInboundVigenteQuery(), ct) || DiaDeNegocio.Hoy() != dia)
            return null;
        return total;
    }
}
