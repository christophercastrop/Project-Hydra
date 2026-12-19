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
public sealed record ObtenerPreviaPermisoTrabajoQuery(Guid CentroId, Guid TrabajoId, Guid VersionTrabajo,
    DateTime DesdeUtc, DateTime HastaUtc) : IRequest<PreviaPermisoTrabajoDto?>
{
    public Guid? TrabajadorId { get; init; }
    public SimulacionDocumentalPermiso? Simulacion { get; init; }
    public TipoPermisoTrabajo? TipoConfigurado { get; init; }
}

/// <summary>Foto de hoy en Madrid. No anticipa la aptitud de otro día ni certifica formación o EPI.</summary>
public sealed record AptitudPreviaPermisoDto(DateOnly Dia, bool AcreditadaHoy);

/// <summary>La revisión previa no autoriza el trabajo.</summary>
public sealed record PreviaPermisoTrabajoDto(TrabajoPrevistoDto Trabajo, DateTime DesdeUtc, DateTime HastaUtc,
    Guid? RevisionMatrizId, bool ZonaParalizada, bool HayTrabajosPorRevisar, IReadOnlyList<Guid> TrabajosIncompatibles)
{
    public AptitudPreviaPermisoDto? Aptitud { get; init; }
    public ResultadoSimulacionPermiso? ResultadoDocumental { get; init; }
    public Guid? RevisionDocumentalId { get; init; }
    public SimulacionDocumentalPermiso? ConfiguracionDocumental { get; init; }
}

public sealed class ObtenerPreviaPermisoTrabajoQueryHandler(ILectorPlanificacionCentro plan,
    IContratosAccesoQueryContext contratos, IAlcanceDatosService alcance, IAutorizacionInbound autorizacion,
    ISender mediador, IInvalidadorAlcance invalidador, ITenantActual tenant, ICurrentUserService usuario, TimeProvider reloj,
    ILectorMatrizConcurrencia matrices, ILectorSucesosCentro sucesos, IEvidenciasInboundQueryContext evidencias,
    IPlantillasRequisitosQueryContext plantillas, ITiposDocumentoQueryContext tipos)
    : IRequestHandler<ObtenerPreviaPermisoTrabajoQuery, PreviaPermisoTrabajoDto?>
{
    public async Task<PreviaPermisoTrabajoDto?> Handle(ObtenerPreviaPermisoTrabajoQuery request, CancellationToken ct)
    {
        if (!await autorizacion.TieneAsync(CapacidadInbound.GestionarInbound, ct)
            || !await autorizacion.TieneAsync(CapacidadInbound.LeerInbound, ct)
            || request.Simulacion is { } seleccion && (!seleccion.Valida || request.TrabajadorId is null
                || !await autorizacion.TieneAsync(CapacidadInbound.ValidarInbound, ct))
            || request.TipoConfigurado is { } tipo && (request.Simulacion is not null || !Enum.IsDefined(tipo)
                || !await autorizacion.TieneAsync(CapacidadInbound.ValidarInbound, ct))
            || request.CentroId == Guid.Empty || contratos.HayTransaccionAbierta
            || tenant.TenantId is not { } propietario || propietario == Guid.Empty
            || await usuario.ObtenerUsuarioActualIdAsync() is not { } actor || actor == Guid.Empty
            || !await mediador.Send(new LineaInboundVigenteQuery(), ct)
            || request.TrabajoId == Guid.Empty || request.VersionTrabajo == Guid.Empty || request.TrabajadorId == Guid.Empty
            || request.DesdeUtc.Kind != DateTimeKind.Utc || request.HastaUtc.Kind != DateTimeKind.Utc
            || request.DesdeUtc.Ticks % 10 != 0 || request.HastaUtc.Ticks % 10 != 0
            || request.DesdeUtc >= request.HastaUtc || request.HastaUtc <= reloj.GetUtcNow().UtcDateTime)
            return null;

        var centro = request.CentroId;
        var dia = DiaDeNegocio.De(reloj.GetUtcNow());
        HashSet<Guid>? cartera = null;
        Guid? clienteEmpresarial = null;
        var resultado = await contratos.EnInstantaneaDeLecturaAsync<PreviaPermisoTrabajoDto?>(async dentro =>
        {
            invalidador.Invalidar();
            if (!await Visible(centro, dentro))
                return null;
            cartera = (await ContratoAccesoAutorizacion.CarteraDeClientesEmpresarialesAsync(alcance, dentro))?.ToHashSet();
            clienteEmpresarial = await matrices.ClienteEmpresarialAsync(centro, dentro);
            if (clienteEmpresarial is not { } empresa || cartera is not null && !cartera.Contains(empresa))
                return null;
            var guardada = await matrices.ActualAsync(centro, dentro);
            if (guardada is not null && (guardada.TenantId != propietario || guardada.CentroId != centro))
                return null;
            if (!await plan.CubreFranjaAsync(centro, request.TrabajoId, request.VersionTrabajo,
                request.DesdeUtc, request.HastaUtc, dentro))
                return null;
            var (_, trabajos, franjas) = await ObtenerPlanificacionCentroQueryHandler.CargarAsync(
                plan, contratos, alcance, centro, empresa, request.DesdeUtc, request.HastaUtc, dentro);
            var objetivo = trabajos.SingleOrDefault(t => t.Id == request.TrabajoId && t.Version == request.VersionTrabajo);
            if (objetivo is null || request.Simulacion is { } propuesta && propuesta.ActividadId != objetivo.ActividadId)
                return null;
            var paralizada = await sucesos.ParalizadaAsync(centro, objetivo.ZonaId, dentro);
            var revisar = trabajos.Any(t => t.RequiereRevision && t.ZonaId == objetivo.ZonaId);
            var cruces = Incompatibles(objetivo, request.DesdeUtc, request.HastaUtc, franjas, guardada?.Pares().ToHashSet(), dentro);
            AptitudPreviaPermisoDto? aptitud = null;
            ResultadoSimulacionPermiso? documentos = null;
            var mapa = request.Simulacion;
            Guid? revision = null;
            if (request.TipoConfigurado is { } solicitado)
            {
                var regla = (await plan.ReglasActualesAsync(centro, [objetivo.ActividadId], dentro))
                    .SingleOrDefault(r => r.Tipo == solicitado);
                if (regla is not null && (regla.TenantId != propietario || regla.CentroId != centro
                    || regla.ActividadId != objetivo.ActividadId))
                    return null;
                revision = regla?.Id;
                mapa = regla is null ? new(objetivo.ActividadId, solicitado, [], []) : SimulacionDocumentalPermiso.Desde(regla);
            }
            if (request.TrabajadorId is { } trabajador)
            {
                var evaluacion = await new EvaluadorAptitudInbound(contratos, evidencias, plantillas, tipos, alcance)
                    .EvaluarAsync(centro, trabajador, dentro, dia: dia, permisos: mapa is null ? null
                        : [new(objetivo.ContratoAccesoId, objetivo.ParticipacionId, trabajador, mapa)]);
                documentos = evaluacion.DocumentosPermisos.Values.SingleOrDefault();
                aptitud = new(dia, evaluacion.AcreditaParaPermiso(centro, trabajador, objetivo.ContratoAccesoId,
                    objetivo.ParticipacionId, objetivo.EmpresaContratistaId, dia));
            }
            return new PreviaPermisoTrabajoDto(objetivo, request.DesdeUtc, request.HastaUtc,
                guardada?.Id, paralizada, revisar, cruces)
            {
                Aptitud = aptitud,
                ResultadoDocumental = documentos,
                RevisionDocumentalId = revision,
                ConfiguracionDocumental = request.TipoConfigurado.HasValue ? mapa : null
            };
        }, ct);

        invalidador.Invalidar();
        if (resultado is null || tenant.TenantId != propietario || await usuario.ObtenerUsuarioActualIdAsync() != actor
            || !await Visible(centro, ct)
            || await matrices.ClienteEmpresarialAsync(centro, ct) != clienteEmpresarial
            || !ObtenerInicioInboundQueryHandler.MismaCartera(cartera, await ContratoAccesoAutorizacion.CarteraDeClientesEmpresarialesAsync(alcance, ct))
            || !await autorizacion.TieneAsync(CapacidadInbound.GestionarInbound, ct)
            || !await autorizacion.TieneAsync(CapacidadInbound.LeerInbound, ct)
            || (request.Simulacion is not null || request.TipoConfigurado.HasValue)
                && !await autorizacion.TieneAsync(CapacidadInbound.ValidarInbound, ct)
            || !await mediador.Send(new LineaInboundVigenteQuery(), ct) || DiaDeNegocio.De(reloj.GetUtcNow()) != dia
            || request.HastaUtc <= reloj.GetUtcNow().UtcDateTime)
            return null;
        return resultado;
    }

    internal static IReadOnlyList<Guid> Incompatibles(TrabajoPrevistoDto objetivo, DateTime desde, DateTime hasta,
        IReadOnlyList<FranjaActividad> franjas, IReadOnlySet<ParActividades>? pares, CancellationToken ct)
    {
        if (objetivo.RequiereRevision || pares is null || pares.Count == 0)
            return [];
        var propia = franjas.Single(f => f.TrabajoProgramadoId == objetivo.Id) with { DesdeUtc = desde, HastaUtc = hasta };
        var cruces = new List<Guid>();
        foreach (var otra in franjas)
        {
            ct.ThrowIfCancellationRequested();
            if (otra.TrabajoProgramadoId == objetivo.Id || otra.ZonaId != propia.ZonaId
                || otra.HastaUtc <= desde || otra.DesdeUtc >= hasta)
                continue;
            var par = new ParActividades(propia.ActividadId, otra.ActividadId);
            if ((pares.Contains(par) || pares.Contains(new(par.Segunda, par.Primera)))
                && ConcurrenciaActividades.Detectar([propia, otra], [par], ct).Any())
                cruces.Add(otra.TrabajoProgramadoId!.Value);
        }
        return cruces;
    }

    private async Task<bool> Visible(Guid centro, CancellationToken ct) =>
        await alcance.OperaDesdeElLadoDeGestionAsync(ct) && await alcance.CentroVisibleAsync(centro, ct)
        && await contratos.CentrosVigentes.AnyAsync(c => c == centro, ct);
}
