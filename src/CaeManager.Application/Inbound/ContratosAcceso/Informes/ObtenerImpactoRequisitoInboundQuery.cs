using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.PerfilesTrabajador;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.Requisitos;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.Informes;

/// <summary>
/// Previa de solo lectura para el Gestor CAE que puede editar y validar. Cuenta originales aceptados
/// que podrían revisarse por la regla actual, incluso si han caducado. No certifica que sigan vigentes
/// ni que el cambio propuesto vaya a invalidarlos. El mismo original cuenta una vez por contrato.
/// Para el alta de un específico solo devuelve cuántos accesos se perderían hoy en los Centros de Trabajo visibles.
/// </summary>
public sealed record ImpactoRequisitoInboundDto(
    DateTime CorteUtc, int ContratosConOriginales, int TotalOriginalesEnContratos)
{
    /// <summary>Solo para un alta. Cada Trabajador que pierde acceso cuenta una vez por Centro de Trabajo.</summary>
    public int? PerdidasDeAcceso { get; init; }
    public string? SelloDelImpacto { get; init; }
}

[AreaDelEncargo("ContratosAcceso")]
public sealed record ObtenerImpactoRequisitoInboundQuery(Guid PlantillaId, Guid RequisitoId, Guid Version)
    : IRequest<ImpactoRequisitoInboundDto?>
{
    public AtributosRequisito? AltaEspecifica { get; init; }
    public AmbitoAplicacion? AmbitoDelAlta { get; init; }

    // Solo lo establece el alta tras bloquear las filas. Es interno y queda fuera del sello de la previa.
    internal bool AlGuardar { get; init; }
}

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
        if (request.AltaEspecifica is not null)
        {
            if (request.RequisitoId != Guid.Empty || contratos.HayTransaccionAbierta != request.AlGuardar)
                return null;
            invalidador.Invalidar();
            var inicial = await SimularAsync(request, DiaDeNegocio.De(corte), cancellationToken);
            if (inicial is null) return null;
            invalidador.Invalidar();
            var final = await SimularAsync(request, DiaDeNegocio.De(corte), cancellationToken);
            if (final is null || !inicial.SetEquals(final) || tenant.TenantId != propietario)
                return null;

            // Una nueva Asignación de Cartera puede retirar la gestión durante el segundo cálculo
            // sin cambiar las personas afectadas. El sello también se usa al guardar.
            invalidador.Invalidar();
            if (await PrepararSimulacionAsync(request, cancellationToken) is null || tenant.TenantId != propietario
                || await usuario.ObtenerUsuarioActualIdAsync() != id || await actor.ObtenerAsync() != identidad
                || DiaDeNegocio.Hoy(reloj) != DiaDeNegocio.De(corte))
                return null;
            return new(corte, 0, 0)
            {
                PerdidasDeAcceso = final.Count,
                SelloDelImpacto = ConfirmacionImpacto.Sellar(request, propietario, id, DiaDeNegocio.De(corte), final)
            };
        }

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

    private async Task<(IQueryable<PlantillaRequisitos> Consulta, PlantillaRequisitos Plantilla)?> PrepararSimulacionAsync(
        ObtenerImpactoRequisitoInboundQuery request, CancellationToken ct)
    {
        if (contratos.HayTransaccionAbierta != request.AlGuardar
            || !await autorizacionInbound.TieneAsync(CapacidadInbound.LeerInbound, ct)
            || !await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, ct)
            || !await autorizacionInbound.TieneAsync(CapacidadInbound.ValidarInbound, ct)
            || !await alcanceDatos.OperaDesdeElLadoDeGestionAsync(ct)
            || !await mediador.Send(new LineaInboundVigenteQuery(), ct))
            return null;

        var filtro = await PlantillaRequisitosAutorizacion.FiltroDeLecturaAsync(alcanceDatos, ct);
        if (filtro is null) return null;
        var consulta = PlantillaRequisitosAutorizacion.AplicarA(plantillas.PlantillasRequisitos.AsNoTracking(), filtro)
            .Where(p => p.Id == request.PlantillaId && p.Activa && p.Version == request.Version
                && p.Tipo != TipoPlantillaRequisitos.PorPuesto);
        var plantilla = await consulta.SingleOrDefaultAsync(ct);
        if (plantilla is null || !await PlantillaRequisitosAutorizacion.PuedeEscribirAsync(plantilla, alcanceDatos, ct))
            return null;
        return (consulta, plantilla);
    }

    private async Task<HashSet<(Guid Centro, Guid Propietario, Guid Trabajador)>?> SimularAsync(
        ObtenerImpactoRequisitoInboundQuery request, DateOnly dia, CancellationToken ct)
    {
        if (request.Version == Guid.Empty || request.AmbitoDelAlta is not (AmbitoAplicacion.Empresa or AmbitoAplicacion.Trabajador)
            || request.AltaEspecifica is not { BloqueaAcceso: true, AmbitoDocumento: not AmbitoDocumentoRequisito.GeneralTec } alta
            || await PrepararSimulacionAsync(request, ct) is not { } preparacion)
            return null;
        var (consulta, plantilla) = preparacion;

        TipoDocumento tipo;
        RequisitoEnCapa capa;
        try
        {
            var fija = alta.ModoVigencia == ModoVigenciaRequisito.Fija;
            tipo = new TipoDocumento("Documento de la previa", fija ? alta.VigenciaMeses : null, fija, 0,
                request.AmbitoDelAlta.Value, RequisitoDocumental.No, NaturalezaJuridica.RequisitoCliente,
                criteriosValidacion: alta.Criterio);
            var origen = plantilla.Tipo == TipoPlantillaRequisitos.ExigenciasClienteEmpresarial
                ? OrigenRequisito.ExigenciaN3 : OrigenRequisito.PropioTenant;
            capa = new RequisitoEnCapa(plantilla.PreverAltaPropia(tipo, alta with { Origen = origen }), plantilla.Tipo)
            {
                ActividadId = plantilla.ActividadId
            };
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return null;
        }

        var ids = await ValoracionCumplimientoInbound.CentrosDelInformeAsync(contratos, alcanceDatos, dia, ct);
        if (plantilla.CentroId is { } centroId) ids.RemoveAll(id => id != centroId);
        var vigentes = await contratos.CentrosVigentes.Where(id => ids.Contains(id)).Distinct().ToListAsync(ct);
        var reemisiones = new HashSet<(Guid TenantTec, Guid Trabajador, Guid Contrato)>();
        var centros = await ValoracionCumplimientoInbound.CargarCentrosAsync(
            contratos, evidencias, plantillas, tipos, alcanceDatos, vigentes, dia, ct, reemisiones: reemisiones);
        if (centros.Count == 0) return await consulta.AnyAsync(ct) ? [] : null;
        var afectados = await ValoradorRequisitoInbound.ContratosDeLaPreviaAsync(
            contratos, centros.SelectMany(c => c.Contratos).ToList(), plantilla, dia, ct);
        var porPerfil = new HashSet<(Guid Contrato, Guid Trabajador)>();
        if (capa.Requisito.Entidad == EntidadRequisito.Trabajador
            && plantilla.Tipo is TipoPlantillaRequisitos.PorActividad or TipoPlantillaRequisitos.PorRiesgo)
        {
            if (plantillas is not ILotePerfilesAsignados lector) return null;
            // CargarCentrosAsync comparte el índice de asignaciones y las exigencias de todo el lote.
            var asignados = centros[0].AsignadosDeAptitud!
                .SelectMany(g => g.Select(t => (g.Key.Contrato, Trabajador: t, g.Key.TenantTec))).ToHashSet();
            var pares = asignados.Select(p => (p.Contrato, p.Trabajador)).Distinct().ToArray();
            if (pares.Length > 0)
            {
                foreach (var perfil in await lector.LeerPerfilesAsync(pares, ct))
                {
                    if (perfil.TenantTceId != plantilla.TenantId || perfil.TenantTecId == perfil.TenantTceId
                        || !asignados.Contains((perfil.ContratoAccesoId, perfil.TrabajadorId, perfil.TenantTecId)))
                        return null;
                    if ((plantilla.ActividadId is { } a && perfil.ActividadIds.Contains(a))
                        || (plantilla.RiesgoId is { } r && perfil.RiesgoIds.Contains(r)))
                        porPerfil.Add((perfil.ContratoAccesoId, perfil.TrabajadorId));
                }
            }
        }

        var propuesta = centros[0].Exigencias.ConAltaParaPrevia(afectados, porPerfil, capa, tipo);
        var perdidas = new HashSet<(Guid Centro, Guid Propietario, Guid Trabajador)>();
        foreach (var centro in centros)
        {
            IEnumerable<(Guid, Guid, Guid)> Admitidos(ExigenciasDelCentro exigencias) =>
                EvaluadorAptitudInbound.EvaluarDia(centro.Contratos, dia, exigencias, centro.Evidencias,
                    centro.AsignadosDeAptitud!, centro.ConclusionesDelCentro, reemisiones, null, ct).Trabajadores
                .Where(t => t.Dto.Estado is EstadoAptitudInbound.Apto or EstadoAptitudInbound.EnTolerancia)
                .Select(t => (centro.CentroId, t.IdentidadMasReciente.TenantOrigenId, t.Dto.TrabajadorId));

            perdidas.UnionWith(Admitidos(centro.Exigencias).Except(Admitidos(propuesta)));
        }
        return await consulta.AnyAsync(ct) ? perdidas : null;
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
