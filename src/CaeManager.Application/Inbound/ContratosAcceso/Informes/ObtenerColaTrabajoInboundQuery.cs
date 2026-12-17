using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerColaValidacionInbound;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.Informes;

/// <summary>
/// IN-16. Consulta interactiva del Centro de Trabajo. La apertura de originales deja traza en el Tenant TEC.
/// Los días de previsión limitan las pérdidas proyectadas. La cola de validación incluye todo lo pendiente hoy.
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public sealed record ObtenerColaTrabajoInboundQuery(Guid CentroId, int Dias,
    SimulacionPlazosValidacionInbound? SimularPlazos = null) : IRequest<ColaTrabajoInboundDto?>;

/// <summary>Las dos lecturas son independientes. Sus intervalos identifican cuándo se obtuvo cada resultado.</summary>
public sealed record LecturaTrabajoInboundDto(DateTime InicioUtc, DateTime FinUtc);

public sealed record ColaTrabajoInboundDto(Guid CentroId, DateOnly Dia, DateOnly PrevisionHasta,
    bool HayAltasProgramadasSinValorar, bool ValidacionDisponible, bool PlazosSimulados,
    LecturaTrabajoInboundDto LecturaPrevision, LecturaTrabajoInboundDto? LecturaValidacion,
    IReadOnlyList<TareaTrabajoInboundDto> Tareas);

/// <summary>
/// Una revisión de acceso o una validación. El impacto se atribuye solo a la previsión de la Empresa,
/// sin asumir que una nueva versión resolverá el bloqueo. Los impactos de distintas Empresas pueden solaparse.
/// </summary>
public sealed record TareaTrabajoInboundDto(PrioridadPrevisionInboundDto? Prevision, ValidacionPendienteTrabajoDto? Validacion);

public sealed record ValidacionPendienteTrabajoDto(Guid ContratoAccesoId, Guid DocumentoOrigenId,
    bool RequiereOtroGestorCae, bool NuevaVersionEnRevision, PreviaPlazoValidacionInbound? PlazoSimulado);

public sealed class ObtenerColaTrabajoInboundQueryHandler(
    IAutorizacionInbound autorizacion, IAlcanceDatosService alcance, IContratosAccesoQueryContext contratos,
    ISender mediador, ITenantActual tenant, ICurrentUserService usuario, IInvalidadorAlcance invalidador,
    DisponibilidadColaInicioInbound disponibilidad, IActorAuditoria actor, TimeProvider reloj)
    : IRequestHandler<ObtenerColaTrabajoInboundQuery, ColaTrabajoInboundDto?>
{
    public async Task<ColaTrabajoInboundDto?> Handle(ObtenerColaTrabajoInboundQuery request, CancellationToken ct)
    {
        if (!await autorizacion.TieneAsync(CapacidadInbound.ValidarInbound, ct)
            || request.CentroId == Guid.Empty || request.Dias is < 1 or > 366
            || tenant.TenantId is not { } propietario || propietario == Guid.Empty
            || await usuario.ObtenerUsuarioActualIdAsync() is not { } id || id == Guid.Empty)
            return null;

        var identidad = await actor.ObtenerAsync();
        if (identidad.ResolverTipoActor() != TipoActor.Persona || identidad.ActorRealUsuarioId != id
            || identidad.UsuarioSimuladoId.HasValue || identidad.Via is TipoViaAcceso.SesionPrivilegiada or TipoViaAcceso.Desconocida)
            return null;

        var hoy = DiaDeNegocio.Hoy();
        var habilitada = disponibilidad.Habilitada;
        invalidador.Invalidar();
        var cartera = (await ContratoAccesoAutorizacion.CarteraDeClientesEmpresarialesAsync(alcance, ct))?.ToHashSet();

        async Task<bool> SigueVisibleAsync()
        {
            invalidador.Invalidar();
            return !contratos.HayTransaccionAbierta && tenant.TenantId == propietario
                && await usuario.ObtenerUsuarioActualIdAsync() == id && await actor.ObtenerAsync() == identidad
                && await autorizacion.TieneAsync(CapacidadInbound.ValidarInbound, ct)
                && await autorizacion.TieneAsync(CapacidadInbound.GestionarInbound, ct)
                && await autorizacion.TieneAsync(CapacidadInbound.LeerInbound, ct)
                && await alcance.OperaDesdeElLadoDeGestionAsync(ct) && await alcance.CentroVisibleAsync(request.CentroId, ct)
                && ObtenerInicioInboundQueryHandler.MismaCartera(cartera,
                    await ContratoAccesoAutorizacion.CarteraDeClientesEmpresarialesAsync(alcance, ct))
                && await contratos.CentrosVigentes.AnyAsync(c => c == request.CentroId, ct)
                && await mediador.Send(new LineaInboundVigenteQuery(), ct)
                && DiaDeNegocio.Hoy() == hoy && habilitada == disponibilidad.Habilitada;
        }

        if (!await SigueVisibleAsync())
            return null;

        if (habilitada)
            request.SimularPlazos?.Comprobar();
        var inicioPrevision = reloj.GetUtcNow().UtcDateTime;
        var prevision = await mediador.Send(new ObtenerPrevisionAccesoInboundQuery(request.CentroId, request.Dias), ct);
        var lecturaPrevision = new LecturaTrabajoInboundDto(inicioPrevision, reloj.GetUtcNow().UtcDateTime);
        if (prevision is null || prevision.CentroId != request.CentroId || prevision.Desde != hoy
            || prevision.Hasta != hoy.AddDays(request.Dias) || !await SigueVisibleAsync())
            return null;

        IReadOnlyList<DocumentoPendienteInboundDto> pendientes = [];
        LecturaTrabajoInboundDto? lecturaValidacion = null;
        if (habilitada)
        {
            var inicioValidacion = reloj.GetUtcNow().UtcDateTime;
            pendientes = await mediador.Send(new ObtenerColaValidacionInboundQuery
            {
                SoloCentroId = request.CentroId,
                SinAntecedentesNiLotes = true,
                SimularPlazos = request.SimularPlazos
            }, ct);
            lecturaValidacion = new(inicioValidacion, reloj.GetUtcNow().UtcDateTime);
        }

        var tareas = Ordenar(prevision, pendientes);
        if (!await SigueVisibleAsync())
            return null;

        return new(request.CentroId, hoy, prevision.Hasta, prevision.HayAltasProgramadasSinValorar,
            habilitada, habilitada && request.SimularPlazos is not null, lecturaPrevision, lecturaValidacion, tareas);
    }

    private static TareaTrabajoInboundDto[] Ordenar(PrevisionAccesoInboundDto prevision,
        IReadOnlyList<DocumentoPendienteInboundDto> pendientes)
    {
        // Como en la cola de validación, las urgencias explícitas van primero, incluso sin fecha de indexación.
        // Para el resto decide el día de negocio, con prioridad para el mayor impacto en el Centro a igual día.
        DateOnly Dia(TareaTrabajoInboundDto tarea)
        {
            if (tarea.Prevision is { } riesgo)
                return riesgo.Dia;
            var plazo = tarea.Validacion!.PlazoSimulado;
            return plazo?.LimiteUtc is { } limite ? DiaDeNegocio.De(limite) : DateOnly.MaxValue;
        }

        return prevision.Prioridades.Select(p => new TareaTrabajoInboundDto(p, null))
            .Concat(pendientes.Select(p => new TareaTrabajoInboundDto(null,
                new(p.ContratoAccesoId, p.DocumentoOrigenId, p.SubidoPorQuienValida, p.NuevaVersionEnRevision, p.PreviaPlazo))))
            .OrderByDescending(t => t.Validacion?.PlazoSimulado?.Urgente == true)
            .ThenBy(Dia)
            .ThenByDescending(t => t.Prevision?.AfectadosEnElCentro ?? 0)
            .ThenByDescending(t => t.Prevision?.TrabajadoresDeLaEmpresa ?? 0)
            .ThenBy(t => t.Validacion?.PlazoSimulado?.LimiteUtc ?? DateTime.MaxValue)
            .ThenBy(t => t.Prevision?.EmpresaContratistaId).ThenBy(t => t.Prevision?.Accion)
            .ThenBy(t => t.Validacion?.ContratoAccesoId).ThenBy(t => t.Validacion?.DocumentoOrigenId)
            .ToArray();
    }
}
