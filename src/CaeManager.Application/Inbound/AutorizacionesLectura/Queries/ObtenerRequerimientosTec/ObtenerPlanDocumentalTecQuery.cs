using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ConsentimientoLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura.Queries.ObtenerQuienLee;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.Trabajadores;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.AutorizacionesLectura.Queries.ObtenerRequerimientosTec;

/// <summary>IN-12. Una tarea por requerimiento efectivo del contrato. No concede permisos ni envía reclamaciones.</summary>
[AreaDelEncargo("AutorizacionesLectura")]
public sealed record ObtenerPlanDocumentalTecQuery(Guid ContratoAccesoId) : IRequest<PlanDocumentalTecDto?>;

public enum TareaDocumentalTec
{
    Subir, Renovar, Corregir, Completar, AportarTrasReingreso, GuardadoSinEntrega, PendienteDeValidar, Validado
}

public enum SituacionLecturaTec
{
    SinConsentimiento, SinConfirmar, Rechazada, Revocada, ContratoSinVigencia, Vigente, Desconocida
}

public sealed record PlanDocumentalTecDto(Guid ContratoAccesoId, string Centro, SituacionLecturaTec Lectura,
    IReadOnlyList<PlanSujetoTecDto> Sujetos)
{
    public DatosContratoPlanTec? Contrato { get; init; }
    /// <summary>Solo se afirma con la definición leída del contrato vigente, antes de filtrar por persona.</summary>
    public bool SinDocumentosDeTrabajador { get; init; }

    // Sin tareas visibles no se puede deducir la aptitud de acceso ni que el Centro haya terminado la configuración.
    public bool SinRequerimientosVisibles => Sujetos.All(s => s.Requerimientos.Count == 0);
}

public sealed record DatosContratoPlanTec(Guid CentroId, string? NombreTce, string Estado, DateOnly FechaInicio,
    DateOnly? FechaFin, bool ParticipacionEnVigor);

public sealed record PlanSujetoTecDto(SujetoRequerimientoTec Sujeto, Guid SujetoId, string Nombre,
    bool FaltaConfirmarAsignacion, IReadOnlyList<TareaRequerimientoTecDto> Requerimientos)
{
    /// <summary>La asignación del Trabajador al contrato; nula para la Empresa.</summary>
    public Guid? AsignacionId { get; init; }
}

public enum MotivoBloqueoSubidaTec
{
    VariosOriginalesVigentes,
    SustitutaRechazadaConOtroOriginal,
    OtroOriginalVigente
}

public sealed record TareaRequerimientoTecDto(Guid RequerimientoId, Guid TipoDocumentoId, string TipoDocumento, TareaDocumentalTec Tarea,
    bool BloqueaAcceso, bool AdmiteSubida, OriginalParaCorreccionTec? OriginalParaCorreccion)
{
    public IReadOnlyList<OpcionFormularioCentroTec> Formularios { get; init; } = [];
    public MotivoBloqueoSubidaTec? MotivoBloqueoSubida { get; init; }
    public string? MotivoRechazo { get; init; }
    /// <summary>El tipo equivalente cuyo documento cubre la tarea; la subida que se ofrece lo actualiza a él, no al tipo pedido.</summary>
    public string? TipoQueCubre { get; init; }
}

public sealed class ObtenerPlanDocumentalTecQueryHandler(IAutorizacionInbound autorizacion, ICurrentUserService usuario,
    ITenantActual tenant, ISender mediador, ILectorFormulariosCentroTec formularios, ILectorContratosVinculadosTec contratos,
    IConsentimientoLecturaQueryContext contexto, ITrabajadoresQueryContext trabajadores)
    : IRequestHandler<ObtenerPlanDocumentalTecQuery, PlanDocumentalTecDto?>
{
    public async Task<PlanDocumentalTecDto?> Handle(ObtenerPlanDocumentalTecQuery request, CancellationToken ct)
    {
        if (!await autorizacion.TieneAsync(CapacidadInbound.ParticipanteTec, ct)
            || request.ContratoAccesoId == Guid.Empty || tenant.TenantId is not { } propietario || propietario == Guid.Empty
            || !await AutorizacionLecturaAutoridad.EsAdministradorAsync(usuario)
            || await usuario.ObtenerUsuarioActualIdAsync() is not { } id || id == Guid.Empty)
            return null;

        var plan = await formularios.EnInstantaneaAsync<PlanDocumentalTecDto?>(async token =>
        {
            var vinculos = (await contratos.ContratosVinculadosAsync(token))
                .Where(c => c.ContratoAccesoId == request.ContratoAccesoId).Take(2).ToArray();
            if (vinculos.Length != 1 || vinculos[0].TenantTceId == propietario || vinculos[0].TenantTceId == Guid.Empty
                || vinculos[0].CentroId == Guid.Empty || tenant.TenantId != propietario)
                return null;
            var contrato = vinculos[0];
            var efectivos = await mediador.Send(new ObtenerRequerimientosTecQuery { ContratoDelPlanId = request.ContratoAccesoId }, token);
            if (efectivos.Any(f => f.ContratoAccesoId != contrato.ContratoAccesoId || f.CentroDelContratoId != contrato.CentroId))
                return null;
            IReadOnlyList<FormularioDisponibleTec> disponibles = efectivos.Any(f => f.Niveles.Any(EsDeCentro))
                ? await formularios.DisponiblesAsync(request.ContratoAccesoId, token) : [];
            var entrega = tenant.TenantId != propietario
                ? null : await mediador.Send(new ObtenerQuienLeeQuery(SoloEntrega: true), token);
            if (entrega is null)
                return null;

            // SoloEntrega omite los vínculos cuando no hay consentimiento.
            var enVigor = entrega.Consentimiento is null
                ? (await contratos.ContratosConParticipacionVigenteAsync(token)).Contains(contrato.ContratoAccesoId)
                : ParticipacionEnVigor(contrato, entrega);
            if (enVigor is null)
                return null;
            var asignaciones = await (from a in contexto.AsignacionesTrabajadorContratoAcceso.SinCierreEfectivo().AsNoTracking()
                                      join t in trabajadores.Trabajadores.AsNoTracking() on a.TrabajadorId equals t.Id
                                      where a.TenantId == propietario && t.TenantId == propietario && !t.EstaEliminado
                                          && t.AnonimizadoEnUtc == null && a.TenantTceId == contrato.TenantTceId
                                          && a.ContratoAccesoId == contrato.ContratoAccesoId && a.CentroId == contrato.CentroId
                                          && a.RetiradaEnUtc == null && (a.Estado == EstadoAsignacionTrabajadorContrato.Confirmada
                                              || a.Estado == EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar)
                                      select new AsignacionPlanTec(a.Id, t.Id, t.Nombre, t.Apellidos,
                                          a.Estado == EstadoAsignacionTrabajadorContrato.Confirmada)).ToListAsync(token);
            return ConAsignaciones(contrato, enVigor.Value, asignaciones, efectivos, entrega, disponibles);
        }, ct);
        if (plan is null || tenant.TenantId != propietario || await usuario.ObtenerUsuarioActualIdAsync() != id
            || !await autorizacion.TieneAsync(CapacidadInbound.ParticipanteTec, ct)
            || !await AutorizacionLecturaAutoridad.EsAdministradorAsync(usuario))
            return null;
        return plan;
    }

    internal sealed record AsignacionPlanTec(Guid Id, Guid TrabajadorId, string Nombre, string Apellidos, bool Confirmada);

    internal static PlanDocumentalTecDto? ConAsignaciones(ContratoVinculadoTecDto contrato, bool enVigor,
        IReadOnlyList<AsignacionPlanTec> asignaciones, IReadOnlyList<RequerimientoTecDto> filas, QuienLeeDto panorama,
        IReadOnlyList<FormularioDisponibleTec> opciones)
    {
        var id = contrato.ContratoAccesoId;
        var plan = filas.Count == 0
            ? new PlanDocumentalTecDto(id, contrato.CentroNombre ?? string.Empty, Lectura(id, panorama), [])
            : Componer(id, filas, panorama, opciones);
        if (plan is null || (!enVigor && plan.Lectura == SituacionLecturaTec.Vigente)
            || asignaciones.DistinctBy(a => a.TrabajadorId).Count() != asignaciones.Count)
            return null;
        var porTrabajador = asignaciones.ToDictionary(a => a.TrabajadorId);
        foreach (var fila in filas.Where(f => f.Sujeto == SujetoRequerimientoTec.Trabajador))
            if (!porTrabajador.TryGetValue(fila.SujetoId, out var a) || a.Confirmada != fila.AsignacionConfirmada
                || (a.Confirmada && a.Id != fila.AsignacionId))
                return null;

        var conTareas = plan.Sujetos.Where(s => s.Sujeto == SujetoRequerimientoTec.Trabajador).Select(s => s.SujetoId).ToHashSet();
        var sinTareas = asignaciones.Where(a => !conTareas.Contains(a.TrabajadorId))
            .Select(a => new PlanSujetoTecDto(SujetoRequerimientoTec.Trabajador, a.TrabajadorId,
                $"{a.Nombre} {a.Apellidos}".Trim(), !a.Confirmada, []));
        return plan with
        {
            SinDocumentosDeTrabajador = enVigor && filas is RequerimientosDelPlanTec
            { SinDocumentosDeTrabajador: true } lectura && lectura.ContratoId == id,
            Contrato = new(contrato.CentroId, contrato.NombreTce, ObtenerQuienLeeQueryHandler.EstadoMostrado(contrato),
                contrato.FechaInicio, contrato.FechaFin, enVigor),
            Sujetos = plan.Sujetos.Concat(sinTareas).OrderBy(s => s.Sujeto)
                .ThenBy(s => s.Nombre, StringComparer.InvariantCultureIgnoreCase).ThenBy(s => s.SujetoId)
                .Select(s => s.Sujeto == SujetoRequerimientoTec.Trabajador ? s with { AsignacionId = porTrabajador[s.SujetoId].Id } : s)
                .ToArray()
        };
    }

    internal static bool? ParticipacionEnVigor(ContratoVinculadoTecDto contrato, QuienLeeDto panorama)
    {
        var pares = panorama.TenantsTce.SelectMany(t => t.Contratos
            .Where(c => c.ContratoAccesoId == contrato.ContratoAccesoId)
            .Select(c => (t.TenantTceId, c.CentroId, c.EnVigor))).Take(2).ToArray();
        return pares.Length == 1 && pares[0].TenantTceId == contrato.TenantTceId && pares[0].CentroId == contrato.CentroId
            ? pares[0].EnVigor : null;
    }

    private static bool EsDeCentro(NivelRequerimientoTecDto nivel) =>
        nivel.CapaPlantilla == "DeCentro" && nivel.AmbitoDocumento == "EspecificoCentro";

    internal static PlanDocumentalTecDto? Componer(Guid contrato, IReadOnlyList<RequerimientoTecDto> filas, QuienLeeDto panorama,
        IReadOnlyList<FormularioDisponibleTec>? opciones = null)
    {
        if (filas.Count == 0 || filas.Any(f => f.ContratoAccesoId != contrato)
            || filas.DistinctBy(f => (f.Sujeto, f.SujetoId, f.TipoDocumentoId)).Count() != filas.Count)
            return null;
        var lectura = Lectura(contrato, panorama);
        var porNivel = (opciones ?? []).Where(o => o.ContratoAccesoId == contrato)
            .ToLookup(o => (o.TipoDocumentoId, o.Entidad, o.Opcion.RequisitoId), o => o.Opcion);
        var sujetos = filas.GroupBy(f => (f.Sujeto, f.SujetoId)).Select(grupo =>
        {
            var pendiente = grupo.Key.Sujeto == SujetoRequerimientoTec.Trabajador && grupo.Any(f => !f.AsignacionConfirmada);
            var tareas = grupo.Select(f => Tarea(f, !pendiente && !f.EmpresaSinEleccion && lectura == SituacionLecturaTec.Vigente) with
            {
                Formularios = f.EsAptitudMedica || pendiente || f.Sujeto == SujetoRequerimientoTec.Trabajador && !f.AdmiteFormulario ? [] : f.Niveles.Where(EsDeCentro)
                    .SelectMany(n => porNivel[(f.TipoDocumentoId, f.Sujeto.ToString(), n.RequisitoId)])
                    .Where(o => !o.Colectivo || f.Sujeto == SujetoRequerimientoTec.Trabajador)
                    .Distinct().OrderBy(o => o.Idioma, StringComparer.Ordinal).ThenBy(o => o.PublicacionId).ToArray()
            })
                .OrderBy(t => t.Tarea is TareaDocumentalTec.PendienteDeValidar or TareaDocumentalTec.Validado)
                .ThenByDescending(t => t.BloqueaAcceso)
                .ThenBy(t => t.TipoDocumento, StringComparer.InvariantCultureIgnoreCase)
                .ThenBy(t => t.RequerimientoId).ToArray();
            return new PlanSujetoTecDto(grupo.Key.Sujeto, grupo.Key.SujetoId, grupo.First().SujetoNombre, pendiente, tareas);
        }).OrderBy(s => s.Sujeto).ThenBy(s => s.Nombre, StringComparer.InvariantCultureIgnoreCase).ThenBy(s => s.SujetoId).ToArray();
        return new(contrato, filas[0].CentroNombre, lectura, sujetos);
    }

    private static SituacionLecturaTec Lectura(Guid contrato, QuienLeeDto panorama)
    {
        if (panorama.Consentimiento is null)
            return SituacionLecturaTec.SinConsentimiento;
        var pares = panorama.TenantsTce.SelectMany(t => t.Contratos.Where(c => c.ContratoAccesoId == contrato)
            .Select(c => (t.Estado, c.EnVigor))).ToArray();
        return pares.Length != 1 ? SituacionLecturaTec.Desconocida : pares[0].Estado switch
        {
            EstadoLecturaTenantTce.Lee when pares[0].EnVigor => SituacionLecturaTec.Vigente,
            EstadoLecturaTenantTce.Lee or EstadoLecturaTenantTce.SinContratoEnVigor => SituacionLecturaTec.ContratoSinVigencia,
            EstadoLecturaTenantTce.SinConfirmar => SituacionLecturaTec.SinConfirmar,
            EstadoLecturaTenantTce.Rechazado => SituacionLecturaTec.Rechazada,
            EstadoLecturaTenantTce.RevocadaPorTi => SituacionLecturaTec.Revocada,
            EstadoLecturaTenantTce.SinConsentimiento => SituacionLecturaTec.SinConsentimiento,
            _ => SituacionLecturaTec.Desconocida
        };
    }

    private static TareaRequerimientoTecDto Tarea(RequerimientoTecDto fila, bool lectura)
    {
        var tarea = fila switch
        {
            // Con el Centro de baja no queda nada que hacer: lo entregado se consulta sin pedir que se corrija ni se renueve.
            { CentroEliminado: true } => fila is { Veredicto.Estado: EstadoVeredictoTec.Aceptada, EstadoDocumento: not null }
                ? TareaDocumentalTec.Validado : TareaDocumentalTec.GuardadoSinEntrega,
            { RechazoSustituta.EsIncompleto: true } => TareaDocumentalTec.Completar,
            { RechazoSustituta: not null } => TareaDocumentalTec.Corregir,
            { DebeRenovar: true } => TareaDocumentalTec.Renovar,
            { Estado: EstadoRequerimientoTecSinVeredicto.RechazadoPorReingreso } => TareaDocumentalTec.AportarTrasReingreso,
            { SubsanacionPago.Estado: EstadoRevisionNivelTec.Incompleta } => TareaDocumentalTec.Completar,
            { SubsanacionPago.Estado: EstadoRevisionNivelTec.Rechazada } => TareaDocumentalTec.Corregir,
            { OriginalRechazado.Rechazo.Revision.Estado: EstadoRevisionNivelTec.Incompleta } => TareaDocumentalTec.Completar,
            { OriginalRechazado.Rechazo.Revision.Estado: EstadoRevisionNivelTec.Rechazada } => TareaDocumentalTec.Corregir,
            { Veredicto.Estado: EstadoVeredictoTec.Aceptada, EstadoDocumento: not null } => TareaDocumentalTec.Validado,
            { Estado: EstadoRequerimientoTecSinVeredicto.PendienteDeSubir } => TareaDocumentalTec.Subir,
            { Veredicto: { Estado: EstadoVeredictoTec.Rechazada, EsIncompleto: true } } => TareaDocumentalTec.Completar,
            { Veredicto.Estado: EstadoVeredictoTec.Rechazada } => TareaDocumentalTec.Corregir,
            _ => lectura ? TareaDocumentalTec.PendienteDeValidar : TareaDocumentalTec.GuardadoSinEntrega
        };
        // Renovar una aceptación vencida sustituye a su original (decisión del 2026-12-18), aunque no quede ninguno vigente.
        // Un registro sin archivo se sustituye igual, también con la aceptación en vigor.
        var renovacionVencida = fila.DocumentosVigentes == 0 && (fila.RenovacionOfrecida ?? fila.RegistroSinArchivo) is not null;
        var original = fila.AdmiteSubida && (fila.DocumentosVigentes == 1 || fila.RechazoSustituta is not null || renovacionVencida)
            ? fila.OriginalParaCotejo : null;
        var alta = fila.DocumentosVigentes == 0 && !renovacionVencida
            && (fila.SubsanacionPago is not null || fila.RechazoSustituta is not null
                || tarea is TareaDocumentalTec.Subir or TareaDocumentalTec.AportarTrasReingreso or TareaDocumentalTec.Renovar or TareaDocumentalTec.Validado);
        return new(fila.Id, fila.TipoDocumentoId, fila.TipoDocumentoNombre, tarea, fila.BloqueaAcceso,
            fila.AdmiteSubida && (alta || original is not null), original)
        {
            MotivoRechazo = fila.RechazoSustituta?.MotivoRechazo,
            TipoQueCubre = fila.TipoQueCubreNombre,
            MotivoBloqueoSubida = fila.BloqueadoPorVariosOriginales
                ? MotivoBloqueoSubidaTec.VariosOriginalesVigentes
                : fila.BloqueadoPorSustitutaRechazada
                    ? MotivoBloqueoSubidaTec.SustitutaRechazadaConOtroOriginal
                    : fila.OtroOriginalVigente ? MotivoBloqueoSubidaTec.OtroOriginalVigente : null
        };
    }
}
