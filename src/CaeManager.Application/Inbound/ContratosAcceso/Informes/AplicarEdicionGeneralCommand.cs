using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.CatalogoBase;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.ContratosAcceso.LecturaInbound;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.Requisitos;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.Informes;

[AreaDelEncargo("ContratosAcceso")]
public sealed record AplicarEdicionGeneralCommand(ObtenerPreviaEdicionGeneralQuery Edicion, PreviaEdicionGeneralDto Previa)
    : ICommand, IComandoInbound;

public sealed class AplicarEdicionGeneralCommandHandler(
    IContratosAccesoQueryContext contratos, IEvidenciasInboundQueryContext evidencias,
    IPlantillasRequisitosQueryContext plantillas, ITiposDocumentoQueryContext tipos,
    IAlcanceDatosService alcanceDatos, IAutorizacionInbound autorizacionInbound, ISender mediador, TimeProvider reloj,
    IInvalidadorAlcance invalidador, ICurrentUserService usuario, IActorAuditoria actor, ITenantActual tenant,
    ICatalogoBaseQueryContext catalogo, IVeredictosInboundQueryContext veredictos, ILectorDocumentosInbound lector,
    IPlantillaRequisitosRepository repositorio, IRevalidacionInboundRepository revisiones,
    ISerializacionFechasDocumentoOriginal fechas, ITransaccionDeComando transaccion, IUnitOfWork unidad,
    EscrituraHistorialRequisitos? escritura = null)
    : IRequestHandler<AplicarEdicionGeneralCommand, Result>
{
    private static Result NoDisponible() => Result.Fallo(PlantillaRequisitosErrores.NoEncontrada);
    private static Result Repetir() => Result.Fallo(ConcurrenciaOptimista.Conflicto("la previa de edición del requisito"));

    public async Task<Result> Handle(AplicarEdicionGeneralCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);
        if (request.Edicion?.Atributos?.Equivalencias is not { } equivalencias || request.Previa is null
            || contratos.HayTransaccionAbierta)
            return NoDisponible();

        var edicion = request.Edicion with { Atributos = request.Edicion.Atributos with { Equivalencias = equivalencias.ToArray() } };
        var preparador = new ObtenerPreviaEdicionGeneralQueryHandler(contratos, evidencias, plantillas, tipos, alcanceDatos,
            autorizacionInbound, mediador, reloj, invalidador, usuario, actor, tenant, catalogo, veredictos, lector);
        var plan = await preparador.PrepararAsync(edicion, cancellationToken);
        if (plan is null)
            return NoDisponible();
        if (plan.Previa != request.Previa)
            return Repetir();
        if (escritura?.LectoresCompatibles != true)
            return Result.Fallo(EscrituraHistorialRequisitos.RelevoEnCurso);

        return await transaccion.EjecutarAsync(async ct =>
        {
            invalidador.Invalidar();
            if (!await autorizacionInbound.TieneAsync(CapacidadInbound.ValidarInbound, ct)
                || tenant.TenantId != plan.TenantId || await usuario.ObtenerUsuarioActualIdAsync() != plan.UsuarioId
                || await GuardaD12.HayImpersonacionAsync(actor))
                return NoDisponible();

            // El mismo orden que en las decisiones individuales: original, contrato, edición del requisito.
            var legibles = await LecturaInboundAutoridad.LegiblesAsync(contratos.ContratosAcceso, alcanceDatos, usuario, ct);
            if (await legibles.CountAsync(c => plan.Contratos.Contains(c.Id), ct) != plan.Contratos.Length)
                return NoDisponible();
            foreach (var original in plan.Originales.OrderBy(o => o.Sustituto?.DocumentoId ?? o.Evidencia.DocumentoOrigenId)
                         .ThenBy(o => o.Evidencia.ContratoAccesoId))
            {
                var e = original.Evidencia;
                // Se bloquea el sucesor autorizado, manteniendo la reserva sobre la evidencia anterior.
                var nuevo = original.Sustituto;
                var actual = await fechas.BloquearAsync(e.ContratoAccesoId, nuevo?.DocumentoId ?? e.DocumentoOrigenId, null, ct);
                if (actual is null || actual.FechaEmision != (nuevo?.FechaEmision ?? e.FechaEmision)
                    || actual.FechaVencimiento != (nuevo is null ? e.FechaVencimiento : nuevo.FechaVencimiento))
                    return Repetir();
            }

            if (!await revisiones.BloquearEdicionAsync(plan.TenantId, plan.Contratos, ct))
                return NoDisponible();
            var definitivo = await preparador.CalcularAsync(edicion, ct);
            if (definitivo is null || definitivo.Previa != plan.Previa)
                return Repetir();

            var plantilla = await repositorio.ObtenerPorIdAsync(edicion.PlantillaId, ct);
            if (plantilla is null || plantilla.Version != edicion.Version
                || !await PlantillaRequisitosAutorizacion.PuedeEscribirAsync(plantilla, alcanceDatos, ct)
                || plantilla.Requisitos.SingleOrDefault(r => r.Id == edicion.RequisitoId && r.Activo) is not { } requisito)
                return Repetir();
            var tipo = await tipos.TiposDocumento.AsNoTracking().SingleOrDefaultAsync(t => t.Id == requisito.TipoDocumentoId, ct);
            var baseAdoptada = requisito.RequisitoBaseId is { } baseId
                ? await catalogo.CatalogoRequisitosBase.AsNoTracking().SingleOrDefaultAsync(b => b.Id == baseId, ct) : null;
            if (tipo is not { Archivado: false, RevelaSalud: false, SoloConclusionAptitud: false }
                || requisito.RequisitoBaseId.HasValue && baseAdoptada is null
                || !plantilla.EditarRequisitoTambienParaExistentes(requisito.Id, tipo, baseAdoptada, edicion.Atributos))
                return Repetir();

            // El interceptor de concurrencia fija la versión definitiva en el primer guardado.
            await unidad.SaveChangesAsync(ct);
            if (requisito.VersionTambienExistentes != plantilla.Version)
                return Repetir();
            var ahora = reloj.GetUtcNow().UtcDateTime;
            if (DiaDeNegocio.De(ahora) != plan.Previa.Dia)
                return Repetir();
            foreach (var fila in definitivo.Originales)
            {
                revisiones.Agregar(RevalidacionRequisitoInbound.Solicitar(requisito.Id, plantilla.Version,
                    fila.Participacion, fila.Evidencia, fila.Tipo, plan.UsuarioId, ahora));
            }
            if (definitivo.Originales.Count > 0)
                await unidad.SaveChangesAsync(ct);

            invalidador.Invalidar();
            var identidad = await actor.ObtenerAsync();
            if (tenant.TenantId != plan.TenantId || await usuario.ObtenerUsuarioActualIdAsync() != plan.UsuarioId
                || identidad.ActorRealUsuarioId != plan.UsuarioId || identidad.UsuarioSimuladoId.HasValue
                || identidad.ResolverTipoActor() != TipoActor.Persona
                || identidad.Via is TipoViaAcceso.SesionPrivilegiada or TipoViaAcceso.Desconocida
                || DiaDeNegocio.Hoy(reloj) != plan.Previa.Dia
                || !await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, ct)
                || !await autorizacionInbound.TieneAsync(CapacidadInbound.ValidarInbound, ct)
                || !await autorizacionInbound.TieneAsync(CapacidadInbound.LeerInbound, ct)
                || !await PlantillaRequisitosAutorizacion.PuedeEscribirAsync(plantilla, alcanceDatos, ct)
                || !await mediador.Send(new LineaInboundVigenteQuery(), ct))
                return NoDisponible();
            var actuales = await LecturaInboundAutoridad.LegiblesAsync(contratos.ContratosAcceso, alcanceDatos, usuario, ct);
            var centros = await alcanceDatos.ObtenerCentroIdsParaGestionAsync(ct);
            if (centros is not null)
                actuales = actuales.Where(c => centros.Contains(c.CentroId));
            return await actuales.CountAsync(c => plan.Contratos.Contains(c.Id), ct) == plan.Contratos.Length
                ? Result.Exito() : NoDisponible();
        }, cancellationToken);
    }
}
