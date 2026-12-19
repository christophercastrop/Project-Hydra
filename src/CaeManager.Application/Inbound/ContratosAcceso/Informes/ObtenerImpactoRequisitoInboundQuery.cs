using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.Requisitos;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.Informes;

/// <summary>
/// Previa de solo lectura para el Gestor CAE que puede editar y validar. Cuenta originales aceptados
/// que podrían revisarse por la regla actual, incluso si han caducado. No certifica que sigan vigentes
/// ni que el cambio propuesto vaya a invalidarlos. El mismo original cuenta una vez por contrato.
/// </summary>
public sealed record ImpactoRequisitoInboundDto(
    DateTime CorteUtc, int ContratosConOriginales, int TotalOriginalesEnContratos);

[AreaDelEncargo("ContratosAcceso")]
public sealed record ObtenerImpactoRequisitoInboundQuery(Guid PlantillaId, Guid RequisitoId, Guid Version)
    : IRequest<ImpactoRequisitoInboundDto?>;

public sealed class ObtenerImpactoRequisitoInboundQueryHandler(
    IContratosAccesoQueryContext contratos, IEvidenciasInboundQueryContext evidencias,
    IPlantillasRequisitosQueryContext plantillas, ITiposDocumentoQueryContext tipos,
    IAlcanceDatosService alcanceDatos, IAutorizacionInbound autorizacionInbound, ISender mediador, TimeProvider reloj,
    IInvalidadorAlcance invalidador, ICurrentUserService usuario, IActorAuditoria actor, ITenantActual tenant)
    : IRequestHandler<ObtenerImpactoRequisitoInboundQuery, ImpactoRequisitoInboundDto?>
{
    public async Task<ImpactoRequisitoInboundDto?> Handle(
        ObtenerImpactoRequisitoInboundQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.ValidarInbound, cancellationToken)
            || tenant.TenantId is not { } propietario || propietario == Guid.Empty
            || await usuario.ObtenerUsuarioActualIdAsync() is not { } id || id == Guid.Empty)
            return null;

        var identidad = await actor.ObtenerAsync();
        if (identidad.ResolverTipoActor() != TipoActor.Persona || identidad.ActorRealUsuarioId != id
            || identidad.UsuarioSimuladoId.HasValue || identidad.Via is TipoViaAcceso.SesionPrivilegiada or TipoViaAcceso.Desconocida)
            return null;

        var corte = reloj.GetUtcNow().UtcDateTime;
        var primera = await CalcularAsync(request, corte, cancellationToken);
        if (primera is null)
            return null;

        // Confirmar también el conjunto de originales visibles. El mismo total puede ocultar un cambio de cartera.
        invalidador.Invalidar();
        var segunda = await CalcularAsync(request, corte, cancellationToken);
        if (segunda is null || !primera.SetEquals(segunda) || tenant.TenantId != propietario
            || await usuario.ObtenerUsuarioActualIdAsync() != id || await actor.ObtenerAsync() != identidad
            || DiaDeNegocio.Hoy(reloj) != DiaDeNegocio.De(corte))
            return null;

        return new(corte, segunda.Select(o => o.Contrato).Distinct().Count(), segunda.Count);
    }

    private async Task<HashSet<(Guid Contrato, Guid TenantTec, Guid Documento)>?> CalcularAsync(
        ObtenerImpactoRequisitoInboundQuery request, DateTime corte, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.LeerInbound, cancellationToken)
            || !await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken)
            || !await autorizacionInbound.TieneAsync(CapacidadInbound.ValidarInbound, cancellationToken)
            || !await mediador.Send(new LineaInboundVigenteQuery(), cancellationToken))
            return null;

        var filtro = await PlantillaRequisitosAutorizacion.FiltroDeLecturaAsync(alcanceDatos, cancellationToken);
        if (filtro is null || request.Version == Guid.Empty)
            return null;

        var consulta = PlantillaRequisitosAutorizacion.AplicarA(plantillas.PlantillasRequisitos.AsNoTracking(), filtro)
            .Where(p => p.Id == request.PlantillaId && p.Activa && p.Version == request.Version
                && p.Tipo != TipoPlantillaRequisitos.PorPuesto);
        var plantilla = await consulta.Include(p => p.Requisitos).SingleOrDefaultAsync(cancellationToken);
        if (plantilla is null || !await PlantillaRequisitosAutorizacion.PuedeEscribirAsync(plantilla, alcanceDatos, cancellationToken)
            || plantilla.Requisitos.SingleOrDefault(r => r.Id == request.RequisitoId && r.Activo) is not { } requisito)
            return null;

        var tipo = await tipos.TiposDocumento.AsNoTracking()
            .SingleOrDefaultAsync(t => t.Id == requisito.TipoDocumentoId, cancellationToken);
        if (tipo?.RevelaSalud != false)
            return null;

        var hoy = DiaDeNegocio.De(corte);
        var ids = await ValoracionCumplimientoInbound.CentrosDelInformeAsync(contratos, alcanceDatos, hoy, cancellationToken);
        if (plantilla.CentroId is { } centroId)
            ids.RemoveAll(id => id != centroId);
        var centros = await ValoracionCumplimientoInbound.CargarCentrosAsync(
            contratos, evidencias, plantillas, tipos, alcanceDatos, ids, hoy, cancellationToken);

        var originales = new HashSet<(Guid Contrato, Guid TenantTec, Guid Documento)>();
        foreach (var centro in centros)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var contrato in centro.Contratos)
            {
                var candidatos = centro.Evidencias[contrato.Id]
                    .Where(e => contrato.ParticipacionVigenteDe(e.TenantOrigenId, hoy)?.AdmiteSubida(e.SubidoEnUtc) == true)
                    .GroupBy(e => e.TrabajadorOrigenId);
                foreach (var sujeto in candidatos)
                {
                    var entidad = sujeto.Key is null ? EntidadRequisito.Empresa : EntidadRequisito.Trabajador;
                    if (entidad != requisito.Entidad)
                        continue;

                    var nivel = centro.Exigencias.Pedidos(contrato.Id, contrato.PaisEmpresaContratista, entidad, sujeto.Key)
                        .SelectMany(r => r.Niveles).SingleOrDefault(n => n.Requisito?.Id == requisito.Id);
                    if (nivel is null || centro.Exigencias.ReservadoEnPrevia(nivel, sujeto))
                        continue;

                    foreach (var evidencia in sujeto.Where(e => nivel.TiposQueLoCubren.Contains(e.TipoDocumentoId)
                        && e.ValidadaEnUtc <= corte && !(e.SubidoEnUtc > e.ValidadaEnUtc)
                        && EvidenciasInboundProyeccion.EstaAceptada(e)))
                        originales.Add((contrato.Id, evidencia.TenantOrigenId, evidencia.DocumentoOrigenId));
                }
            }
        }

        // Una edición concurrente deja sin efecto la previa. Ningún comando usa este recuento para decidir.
        if (!await consulta.AnyAsync(cancellationToken))
            return null;

        return originales;
    }
}
