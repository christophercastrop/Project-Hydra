using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ConsentimientoLectura.Queries.ObtenerQuienLee;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Documentos;
using MediatR;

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
    IReadOnlyList<PlanSujetoTecDto> Sujetos);

public sealed record PlanSujetoTecDto(SujetoRequerimientoTec Sujeto, Guid SujetoId, string Nombre,
    bool FaltaConfirmarAsignacion, IReadOnlyList<TareaRequerimientoTecDto> Requerimientos);

public sealed record TareaRequerimientoTecDto(Guid RequerimientoId, Guid TipoDocumentoId, string TipoDocumento, TareaDocumentalTec Tarea,
    bool BloqueaAcceso, bool AdmiteSubida, OriginalParaCorreccionTec? OriginalParaCorreccion)
{
    public IReadOnlyList<OpcionFormularioCentroTec> Formularios { get; init; } = [];
}

public sealed class ObtenerPlanDocumentalTecQueryHandler(IAutorizacionInbound autorizacion, ICurrentUserService usuario,
    ITenantActual tenant, ISender mediador, ILectorFormulariosCentroTec formularios)
    : IRequestHandler<ObtenerPlanDocumentalTecQuery, PlanDocumentalTecDto?>
{
    public async Task<PlanDocumentalTecDto?> Handle(ObtenerPlanDocumentalTecQuery request, CancellationToken ct)
    {
        if (!await autorizacion.TieneAsync(CapacidadInbound.ParticipanteTec, ct)
            || request.ContratoAccesoId == Guid.Empty || tenant.TenantId is not { } propietario || propietario == Guid.Empty
            || !await AutorizacionLecturaAutoridad.EsAdministradorAsync(usuario)
            || await usuario.ObtenerUsuarioActualIdAsync() is not { } id || id == Guid.Empty)
            return null;

        var (filas, opciones, panorama) = await formularios.EnInstantaneaAsync(async token =>
        {
            var efectivos = await mediador.Send(new ObtenerRequerimientosTecQuery { ContratoDelPlanId = request.ContratoAccesoId }, token);
            IReadOnlyList<FormularioDisponibleTec> disponibles = efectivos.Any(f => f.Niveles.Any(EsDeCentro))
                ? await formularios.DisponiblesAsync(request.ContratoAccesoId, token) : [];
            var entrega = efectivos.Count == 0 || tenant.TenantId != propietario
                ? null : await mediador.Send(new ObtenerQuienLeeQuery(SoloEntrega: true), token);
            return (efectivos, disponibles, entrega);
        }, ct);
        if (panorama is null || tenant.TenantId != propietario || await usuario.ObtenerUsuarioActualIdAsync() != id
            || !await autorizacion.TieneAsync(CapacidadInbound.ParticipanteTec, ct)
            || !await AutorizacionLecturaAutoridad.EsAdministradorAsync(usuario))
            return null;
        return Componer(request.ContratoAccesoId, filas, panorama, opciones);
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
            var tareas = grupo.Select(f => Tarea(f, !pendiente && lectura == SituacionLecturaTec.Vigente) with
            {
                Formularios = f.EsAptitudMedica || pendiente ? [] : f.Niveles.Where(EsDeCentro)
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
            { Estado: EstadoRequerimientoTecSinVeredicto.RechazadoPorReingreso } => TareaDocumentalTec.AportarTrasReingreso,
            {
                Veredicto.Estado: EstadoVeredictoTec.Aceptada,
                EstadoDocumento: EstadoDocumento.Vencido or EstadoDocumento.SinConfirmar or EstadoDocumento.Faltante or EstadoDocumento.EnTolerancia
            } => TareaDocumentalTec.Renovar,
            { Veredicto.Estado: EstadoVeredictoTec.Aceptada, EstadoDocumento: not null } => TareaDocumentalTec.Validado,
            { Estado: EstadoRequerimientoTecSinVeredicto.PendienteDeSubir } => TareaDocumentalTec.Subir,
            { Veredicto: { Estado: EstadoVeredictoTec.Rechazada, EsIncompleto: true } } => TareaDocumentalTec.Completar,
            { Veredicto.Estado: EstadoVeredictoTec.Rechazada } => TareaDocumentalTec.Corregir,
            _ => lectura ? TareaDocumentalTec.PendienteDeValidar : TareaDocumentalTec.GuardadoSinEntrega
        };
        var pendiente = tarea is TareaDocumentalTec.PendienteDeValidar or TareaDocumentalTec.GuardadoSinEntrega;
        var original = pendiente && fila.AdmiteSubida && fila.DocumentosVigentes == 1 ? fila.PendienteDeValidacion : null;
        return new(fila.Id, fila.TipoDocumentoId, fila.TipoDocumentoNombre, tarea, fila.BloqueaAcceso,
            fila.AdmiteSubida && tarea != TareaDocumentalTec.Validado && (!pendiente || original is not null), original);
    }
}
