using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.ContratosAcceso.Informes;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.CoordinacionPreventiva;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.AccesoFisico.Presentes;

[AreaDelEncargo("ContratosAcceso")]
public sealed record ObtenerSolicitudesPermisoTrabajoQuery(Guid CentroId, DateOnly Dia) : IRequest<SolicitudesPermisoTrabajoDto?>;

public sealed record SolicitudesPermisoTrabajoDto(DateTime ConsultadasEnUtc, IReadOnlyList<SolicitudPermisoTrabajoDto> Solicitudes);

public sealed record SolicitudPermisoTrabajoDto(Guid Id, Guid TrabajoId, Guid VersionTrabajo, Guid ContratoAccesoId,
    Guid ParticipacionId, Guid ZonaId, TipoPermisoTrabajo Tipo, DateTime DesdeUtc, DateTime HastaUtc,
    DateTime SolicitadaEnUtc, DateTime? RetiradaEnUtc, EstadoSolicitudPermisoTrabajo Estado, RevisionPermisoTrabajoDto? RevisionActual);

/// <summary>Comprobaciones parciales en el momento de la consulta. No habilitan el trabajo ni la entrada.</summary>
public sealed record RevisionPermisoTrabajoDto(bool AsignacionConfirmadaHoy, AptitudPreviaPermisoDto Aptitud,
    bool RevisarVigencia, bool ZonaParalizada, bool HayTrabajosPorRevisar, Guid? RevisionMatrizId,
    IReadOnlyList<Guid> TrabajosIncompatibles)
{
    public Guid? RevisionDocumentalId { get; init; }
    public ResultadoSimulacionPermiso? ResultadoDocumental { get; init; }
}

public sealed class ObtenerSolicitudesPermisoTrabajoQueryHandler(ILectorPlanificacionCentro plan,
    IContratosAccesoQueryContext contratos, IAlcanceDatosService alcance, IAutorizacionInbound autorizacion,
    ISender mediador, IInvalidadorAlcance invalidador, ITenantActual tenant, ICurrentUserService usuario, TimeProvider reloj,
    ILectorMatrizConcurrencia matrices, ILectorSucesosCentro sucesos, IEvidenciasInboundQueryContext evidencias,
    IPlantillasRequisitosQueryContext plantillas, ITiposDocumentoQueryContext tipos)
    : IRequestHandler<ObtenerSolicitudesPermisoTrabajoQuery, SolicitudesPermisoTrabajoDto?>
{
    public async Task<SolicitudesPermisoTrabajoDto?> Handle(ObtenerSolicitudesPermisoTrabajoQuery request, CancellationToken ct)
    {
        if (!await autorizacion.TieneAsync(CapacidadInbound.GestionarInbound, ct)
            || !await autorizacion.TieneAsync(CapacidadInbound.LeerInbound, ct)
            || request.CentroId == Guid.Empty || contratos.HayTransaccionAbierta
            || tenant.TenantId is not { } propietario || propietario == Guid.Empty
            || await usuario.ObtenerUsuarioActualIdAsync() is not { } actor || actor == Guid.Empty
            || !await mediador.Send(new LineaInboundVigenteQuery(), ct)
            || !SucesoPreventivoCentro.DiaConsultable(request.Dia))
            return null;

        var centro = request.CentroId;
        var conDocumentos = await autorizacion.TieneAsync(CapacidadInbound.ValidarInbound, ct);
        var dia = DiaDeNegocio.De(reloj.GetUtcNow());
        HashSet<Guid>? cartera = null;
        Guid? clienteEmpresarial = null;
        var resultado = await contratos.EnInstantaneaDeLecturaAsync<SolicitudesPermisoTrabajoDto?>(async dentro =>
        {
            invalidador.Invalidar();
            if (!await Visible(centro, dentro))
                return null;
            cartera = (await ContratoAccesoAutorizacion.CarteraDeClientesEmpresarialesAsync(alcance, dentro))?.ToHashSet();
            clienteEmpresarial = await matrices.ClienteEmpresarialAsync(centro, dentro);
            if (clienteEmpresarial is not { } empresa || cartera is not null && !cartera.Contains(empresa))
                return null;
            var inicio = DiaDeNegocio.InicioEnUtc(request.Dia);
            var fin = DiaDeNegocio.InicioEnUtc(request.Dia.AddDays(1));
            var filas = await plan.SolicitudesAsync(centro, inicio, fin, dentro);
            var ahora = reloj.GetUtcNow().UtcDateTime;
            if (filas.Any(f => f.Solicitud.TenantId != propietario || f.Trabajo.TenantId != propietario
                || f.Solicitud.CentroId != centro || f.Trabajo.CentroId != centro || f.Solicitud.SolicitadaEnUtc > ahora))
                return null;
            var ids = filas.Select(f => f.Solicitud.ContratoAccesoId).Distinct().ToArray();
            var visibles = await ContratoAccesoAutorizacion.VisiblesAsync(contratos.ContratosAcceso.Where(c =>
                ids.Contains(c.Id) && c.CentroId == centro && c.ClienteEmpresarialId == empresa && !c.EstaEliminado), alcance, dentro);
            var permitidos = (await visibles.Select(c => c.Id).ToListAsync(dentro)).ToHashSet();
            var solicitudes = filas.Where(f => permitidos.Contains(f.Solicitud.ContratoAccesoId))
                .Select(f => (Dato: f.Solicitud, Estado: f.Solicitud.Estado(f.Trabajo, ahora))).ToArray();
            var pendientes = solicitudes.Where(s => s.Estado == EstadoSolicitudPermisoTrabajo.PendienteDeRevision)
                .Select(s => s.Dato).ToArray();
            var revisiones = new Dictionary<Guid, RevisionPermisoTrabajoDto>();
            if (pendientes.Length > 0)
            {
                var matriz = await matrices.ActualAsync(centro, dentro);
                if (matriz is not null && (matriz.TenantId != propietario || matriz.CentroId != centro))
                    return null;
                var pares = matriz?.Pares().ToHashSet();
                var paralizadas = (await sucesos.ParalizadasAsync(centro, dentro)).ToHashSet();
                var (_, trabajos, franjas) = await ObtenerPlanificacionCentroQueryHandler.CargarAsync(plan, contratos, alcance,
                    centro, empresa, pendientes.Min(s => s.DesdeUtc), pendientes.Max(s => s.HastaUtc), dentro);
                var porTrabajo = trabajos.ToDictionary(t => t.Id);
                var confirmadas = new HashSet<(Guid TenantTec, Guid Contrato, Guid Trabajador)>();
                foreach (var lote in pendientes.GroupBy(s => s.TenantOrigenId))
                {
                    var uno = lote.Select(s => s.TrabajadorOrigenId).Distinct().Take(2).ToArray();
                    var asignaciones = await contratos.ListarAsignacionesConfirmadasAsync(lote.Key, centro,
                        uno.Length == 1 ? uno[0] : null, dentro);
                    foreach (var a in asignaciones.Where(a => a.CentroId == centro && permitidos.Contains(a.ContratoAccesoId)))
                        confirmadas.Add((lote.Key, a.ContratoAccesoId, a.TrabajadorId));
                }
                var sujetos = pendientes.Select(s => s.TrabajadorOrigenId).Distinct().Take(2).ToArray();
                var cotejos = new Dictionary<Guid, CotejoPermiso>();
                var versiones = new Dictionary<Guid, Guid>();
                if (conDocumentos)
                {
                    var actividades = pendientes.Select(s => porTrabajo.GetValueOrDefault(s.TrabajoId)?.ActividadId)
                        .OfType<Guid>().Distinct().ToArray();
                    var reglas = await plan.ReglasActualesAsync(centro, actividades, dentro);
                    if (reglas.Any(r => r.TenantId != propietario || r.CentroId != centro))
                        return null;
                    var porClave = reglas.ToDictionary(r => (r.ActividadId, r.Tipo));
                    foreach (var s in pendientes)
                    {
                        if (!porTrabajo.TryGetValue(s.TrabajoId, out var trabajo)
                            || !confirmadas.Contains((s.TenantOrigenId, s.ContratoAccesoId, s.TrabajadorOrigenId)))
                            continue;
                        var regla = porClave.GetValueOrDefault((trabajo.ActividadId, s.Tipo));
                        if (regla is not null)
                            versiones[s.Id] = regla.Id;
                        cotejos[s.Id] = new(s.ContratoAccesoId, s.ParticipacionId, s.TrabajadorOrigenId,
                            regla is null ? new(trabajo.ActividadId, s.Tipo, [], []) : SimulacionDocumentalPermiso.Desde(regla));
                    }
                }
                var evaluacion = await new EvaluadorAptitudInbound(contratos, evidencias, plantillas, tipos, alcance)
                    .EvaluarAsync(centro, sujetos.Length == 1 ? sujetos[0] : null, dentro, dia: dia, permisos: cotejos.Values);
                foreach (var s in pendientes)
                {
                    dentro.ThrowIfCancellationRequested();
                    if (!porTrabajo.TryGetValue(s.TrabajoId, out var t) || t.Version != s.VersionTrabajo
                        || t.ContratoAccesoId != s.ContratoAccesoId || t.ParticipacionId != s.ParticipacionId || t.ZonaId != s.ZonaId)
                        return null;
                    var confirmada = confirmadas.Contains((s.TenantOrigenId, s.ContratoAccesoId, s.TrabajadorOrigenId));
                    var apta = confirmada && evaluacion.AcreditaParaPermiso(centro, s.TrabajadorOrigenId, s.ContratoAccesoId,
                        s.ParticipacionId, t.EmpresaContratistaId, dia);
                    var revisar = trabajos.Any(o => o.ZonaId == s.ZonaId && o.RequiereRevision
                        && o.HastaUtc > s.DesdeUtc && o.DesdeUtc < s.HastaUtc);
                    var cruces = ObtenerPreviaPermisoTrabajoQueryHandler.Incompatibles(t, s.DesdeUtc, s.HastaUtc, franjas, pares, dentro);
                    revisiones.Add(s.Id, new(confirmada, new(dia, apta), t.RequiereRevision, paralizadas.Contains(s.ZonaId),
                        revisar, matriz?.Id, cruces)
                    {
                        RevisionDocumentalId = versiones.TryGetValue(s.Id, out var revision) ? revision : null,
                        ResultadoDocumental = cotejos.TryGetValue(s.Id, out var cotejo)
                            ? evaluacion.DocumentosPermisos.GetValueOrDefault(cotejo) : null
                    });
                }
            }

            return new SolicitudesPermisoTrabajoDto(ahora, solicitudes.Select(f =>
            {
                var s = f.Dato;
                return new SolicitudPermisoTrabajoDto(s.Id, s.TrabajoId, s.VersionTrabajo, s.ContratoAccesoId,
                    s.ParticipacionId, s.ZonaId, s.Tipo, s.DesdeUtc, s.HastaUtc, s.SolicitadaEnUtc, s.RetiradaEnUtc,
                    f.Estado, revisiones.GetValueOrDefault(s.Id));
            }).ToArray());
        }, ct);

        invalidador.Invalidar();
        if (resultado is null || tenant.TenantId != propietario || await usuario.ObtenerUsuarioActualIdAsync() != actor
            || !await Visible(centro, ct)
            || await matrices.ClienteEmpresarialAsync(centro, ct) != clienteEmpresarial
            || !ObtenerInicioInboundQueryHandler.MismaCartera(cartera, await ContratoAccesoAutorizacion.CarteraDeClientesEmpresarialesAsync(alcance, ct))
            || !await autorizacion.TieneAsync(CapacidadInbound.GestionarInbound, ct)
            || !await autorizacion.TieneAsync(CapacidadInbound.LeerInbound, ct)
            || conDocumentos && !await autorizacion.TieneAsync(CapacidadInbound.ValidarInbound, ct)
            || !await mediador.Send(new LineaInboundVigenteQuery(), ct) || DiaDeNegocio.De(reloj.GetUtcNow()) != dia
            || resultado.Solicitudes.Any(s => s.Estado is EstadoSolicitudPermisoTrabajo.PendienteDeRevision
                or EstadoSolicitudPermisoTrabajo.TrabajoModificado && s.HastaUtc <= reloj.GetUtcNow().UtcDateTime))
            return null;
        return resultado;
    }

    private async Task<bool> Visible(Guid centro, CancellationToken ct) =>
        await alcance.OperaDesdeElLadoDeGestionAsync(ct) && await alcance.CentroVisibleAsync(centro, ct)
        && await contratos.CentrosVigentes.AnyAsync(c => c == centro, ct);
}
