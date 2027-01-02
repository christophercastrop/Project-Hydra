using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Inbound.AutorizacionesLectura.Queries.ObtenerRequerimientosTec;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Web.Features.Inbound.TenantTec.Recursos;
using MediatR;
using Microsoft.Extensions.Localization;

namespace CaeManager.Web.Features.Inbound.TenantTec.Servicios;

/// <summary>
/// Requerimientos del Tenant TEC con datos reales (demo Inbound, P1): la pantalla recibe lo que calcula
/// <see cref="ObtenerRequerimientosTecQuery"/> (tipo de documento de la lectura inversa X-2, con los niveles que lo piden,
/// × sujeto asignado × documento propio, con el veredicto del Tenant TCE). La evidencia Aceptada conserva su propia vigencia.
/// La fila y el historial distinguen Incompleto cuando la causa es visible. La base oculta causa y motivo en salud.
/// La subida depende del criterio del requerimiento y se ofrece si falta el Documento, fue rechazado o está Validado. Un Validado
/// solo se sustituye si el original vigente es el que enseña la fila o el otro que ella nombra, rechazado o a la espera: lo
/// decide la consulta. El requerimiento conserva su estado y su vigencia hasta que el Tenant TCE gestione el
/// nuevo (decisión del 2026-12-18), que llega en
/// <see cref="RequerimientoTec.Sustituta"/>. Sin veredicto ni lectura vigente acreditada se muestra «Guardado».
/// Con un documento a la espera de validar, lectura vigente y original identificado, la acción es
/// <see cref="AccionRequerimientoTec.SubirOtro"/>; también si lo único que falta es que se confirme la asignación del Trabajador.
/// En la carga inicial, si falla la consulta de entrega se puede seguir subiendo. Durante el refresco
/// el fallo se propaga para conservar la última lista completa y espaciar los reintentos.
/// </summary>
public sealed class RequerimientosTenantTecConBackend(IMediator mediator, IStringLocalizer<TextosInboundTenantTec> textos)
    : IRequerimientosTenantTec
{
    public bool Disponible => true;

    // El refresco abreviado sin consentimiento llega sin contratos: se conserva la fecha de inicio ya leída.
    private readonly Dictionary<Guid, DateOnly> _inicios = [];

    // Los permisos pertenecen exclusivamente a la lectura actual, aunque no haya cambiado la entrega.
    private readonly HashSet<Guid> _seResuelvenEnQuienLee = [];

    public async Task<IReadOnlyList<RequerimientoTec>> ListarAsync(bool refresco = false, CancellationToken ct = default)
    {
        var filas = await mediator.Send(new ObtenerRequerimientosTecQuery(AvisarSinPermiso: true), ct);
        if (filas.Count == 0)
            return [];

        // Si la lectura estuviera revocada, ¿alguna fila necesitaría el enlace? Una sola consulta,
        // completa en ese caso, también detecta la pérdida o recuperación de la cuenta propia.
        var conAcciones = refresco && filas.Any(f =>
        {
            var situacion = SituacionDe(f, EstadoEntregaTec.SinEntrega);
            return situacion.Estado == EstadoRequerimientoTec.Guardado
                || situacion.Sustituta?.Estado == EstadoRequerimientoTec.Guardado;
        });
        var entrega = await EntregaDocumentalTec.ConsultarAsync(mediator, refresco, conAcciones, ct);
        foreach (var (contratoId, inicio) in entrega.Inicios)
            _inicios[contratoId] = inicio;
        _seResuelvenEnQuienLee.Clear();
        _seResuelvenEnQuienLee.UnionWith(entrega.SeResuelvenEnQuienLee);

        return filas.Select(f => Mapear(f, entrega.ParaContrato(f.ContratoAccesoId))).ToList();
    }

    internal readonly record struct Situacion(
        EstadoRequerimientoTec Estado, bool ConDocumento, VeredictoRequerimientoTecDto? Rechazo,
        SustitutaTec? Sustituta, EstadoRequerimientoTec? RevisionParaElPago, VigenciaRequerimientoTec Vigencia);

    // Con el contrato leído, lo de un Trabajador sin asignación confirmada sigue sin entregarse.
    // Con el Centro de baja, tampoco: nadie va a validarlo.
    private static EstadoEntregaTec EntregaDe(RequerimientoTecDto f, EstadoEntregaTec delContrato) =>
        f.CentroEliminado || f.EmpresaSinEleccion ? EstadoEntregaTec.SinEntrega
        : delContrato == EstadoEntregaTec.LecturaVigente && f.AsignacionSinConfirmar
            ? EstadoEntregaTec.AsignacionSinConfirmar : delContrato;

    // Sin lectura vigente acreditada, un documento sin veredicto es «Guardado»; Inicio usa esta misma situación.
    internal static Situacion SituacionDe(RequerimientoTecDto f, EstadoEntregaTec entrega)
    {
        entrega = EntregaDe(f, entrega);
        var conDocumentoVigente = f.Estado == EstadoRequerimientoTecSinVeredicto.PendienteDeValidar;
        var evidenciaAceptada = f.Veredicto is { Estado: EstadoVeredictoTec.Aceptada } && f.EstadoDocumento is not null;
        var conDocumento = conDocumentoVigente || evidenciaAceptada;
        // La aceptación de un certificado de aptitud no se enseña: se ve igual que uno a la espera. La función de base ya no la
        // entrega; esto evita que la regla dependa solo de ella.
        var veredicto = !conDocumento || f.EsAptitudMedica && f.Veredicto is { Estado: EstadoVeredictoTec.Aceptada }
            ? null : f.Veredicto;
        var estado = veredicto?.Estado switch
        {
            EstadoVeredictoTec.Aceptada => EstadoRequerimientoTec.Validado,
            EstadoVeredictoTec.Rechazada when veredicto is { EsIncompleto: true } => EstadoRequerimientoTec.Incompleto,
            EstadoVeredictoTec.Rechazada => EstadoRequerimientoTec.Rechazado,
            _ when f.Estado == EstadoRequerimientoTecSinVeredicto.RechazadoPorReingreso => EstadoRequerimientoTec.Rechazado,
            _ when !conDocumento => EstadoRequerimientoTec.PendienteDeSubir,
            _ when entrega == EstadoEntregaTec.LecturaVigente => EstadoRequerimientoTec.PendienteDeValidar,
            _ => EstadoRequerimientoTec.Guardado,
        };
        var rechazo = veredicto is { Estado: EstadoVeredictoTec.Rechazada } ? veredicto : null;
        var sustituta = estado == EstadoRequerimientoTec.Validado ? SustitutaDe(f, entrega) : null;
        EstadoRequerimientoTec? revision = estado != EstadoRequerimientoTec.Validado ? null : f.SubsanacionPago?.Estado switch
        {
            EstadoRevisionNivelTec.Incompleta => EstadoRequerimientoTec.Incompleto,
            EstadoRevisionNivelTec.Rechazada => EstadoRequerimientoTec.Rechazado,
            _ => null,
        };
        return new(estado, conDocumento, rechazo, sustituta, revision, VigenciaDe(f.EstadoDocumento));
    }

    private RequerimientoTec Mapear(RequerimientoTecDto f, EstadoEntregaTec entrega)
    {
        entrega = EntregaDe(f, entrega);
        var (estado, conDocumento, rechazo, sustituta, revision, vigencia) = SituacionDe(f, entrega);
        var puedeSubir = PuedeSubir(f, estado, sustituta);
        return new RequerimientoTec(
            f.Id,
            f.ClienteEmpresarialNombre,
            f.TipoDocumentoNombre,
            f.EmpresaNombre,
            PapelEmpresa: null,
            f.Sujeto == SujetoRequerimientoTec.Empresa ? EntidadRequerimientoTec.Empresa : EntidadRequerimientoTec.Trabajador,
            f.SujetoNombre,
            AmbitoEntidad: null,
            f.CentroNombre,
            estado,
            vigencia,
            f.DocumentoVencimiento,
            f.DocumentosVigentes,
            Motivo: rechazo?.MotivoRechazo,
            Falta: null,
            f.Criterio,
            !f.AdmiteSubida ? AccionRequerimientoTec.Ninguna
                : puedeSubir ? AccionRequerimientoTec.Subir
                // Sin la referencia del original, la subida no sabría qué sustituye y el servidor la rechazaría.
                : (estado == EstadoRequerimientoTec.PendienteDeValidar
                    || estado == EstadoRequerimientoTec.Guardado && entrega == EstadoEntregaTec.AsignacionSinConfirmar)
                    && f.OriginalParaCotejo is not null ? AccionRequerimientoTec.SubirOtro
                : AccionRequerimientoTec.Ninguna,
            f.AdmiteSubida,
            conDocumento,
            f.EsAptitudMedica,
            Lectura: [],
            // «Cubre N niveles»: un requerimiento por tipo de documento y sujeto, con un nivel por cada capa que lo pide.
            f.Niveles.Select(n => new NivelRequerimientoTec(NivelDe(n.CapaPlantilla))).ToList(),
            Historial: rechazo is null ? [] :
            [
                new VersionDocumentoTec(rechazo.DocumentoOrigenId, rechazo.FechaVeredictoUtc, estado,
                    SubidoPor: null, AportadoPorAutorizacionUnica: false, Motivo: rechazo.MotivoRechazo, Emision: null),
            ],
            Entrega: entrega,
            Sustituta: sustituta,
            RevisionParaElPago: revision,
            Original: f.OriginalParaCotejo,
            OtroOriginalVigente: f.OtroOriginalVigente,
            // A la espera de validación también se dice: sin el motivo, no se entendería por qué no se ofrece «Subir otro».
            ProblemaTipo: puedeSubir || estado is EstadoRequerimientoTec.PendienteDeValidar or EstadoRequerimientoTec.Guardado
                ? f.ProblemaTipoPropio : null,
            // Ya validado y sin nada que entregar, pedir que se retire un documento solo arriesgaría el validado. En salud no se
            // distingue, para que la ficha no diga nada del veredicto.
            Impedimento: f.CentroEliminado ? ImpedimentoSubidaTec.CentroEliminado
                : estado == EstadoRequerimientoTec.Validado && !puedeSubir && !f.EsAptitudMedica ? null : ImpedimentoDe(f),
            InicioContrato: _inicios.TryGetValue(f.ContratoAccesoId, out var inicioContrato) ? inicioContrato : null,
            SeResuelveEnQuienLee: _seResuelvenEnQuienLee.Contains(f.ContratoAccesoId),
            DocumentoQueCubre: f.TipoQueCubreNombre,
            TambienVale: f.TiposEquivalentesNombres is { Count: > 0 } tipos ? string.Join(", ", tipos) : null,
            SubidaTipoPedido: f.SubidaDelTipoPedido is { } pedido ? Mapear(pedido, entrega) : null)
        {
            ContratoAccesoId = f.ContratoAccesoId,
            DocumentoEntidad = f.SujetoDocumento,
            DestinoPropuesto = f.DestinoPropuesto,
            NombreDestinatario = f.DestinoPropuesto is null ? null : f.TenantTceNombre,
        };
    }

    /// <summary>La lista y el siguiente pendiente tras una subida usan esta misma regla. No mira si el requerimiento admite la subida.</summary>
    internal static bool PuedeSubir(RequerimientoTecDto f, EstadoRequerimientoTec estado, SustitutaTec? sustituta) =>
        estado is EstadoRequerimientoTec.PendienteDeSubir or EstadoRequerimientoTec.Rechazado or EstadoRequerimientoTec.Incompleto
            || estado == EstadoRequerimientoTec.Validado
                && (f.EstadoDocumento is EstadoDocumento.Vencido or EstadoDocumento.SinConfirmar
                    || sustituta?.Estado is EstadoRequerimientoTec.Rechazado or EstadoRequerimientoTec.Incompleto
                    || sustituta is null && f.DocumentosVigentes == 1
                    // El registro sin archivo que queda con una aceptada en vigor no se cuenta, pero la subida lo sustituye.
                    || f.RegistroSinArchivo is not null
                    // Sin original vigente, la corrección para el pago es un alta, igual que en el plan documental.
                    || f.SubsanacionPago is not null && f.DocumentosVigentes == 0);

    /// <summary>
    /// Lee lo que la consulta ya decidió: solo da motivo si <see cref="RequerimientoTecDto.AdmiteSubida"/> es falso y ningún otro
    /// texto lo explica. No mira el veredicto, para que en salud el motivo no diga nada de él.
    /// </summary>
    private static ImpedimentoSubidaTec? ImpedimentoDe(RequerimientoTecDto f) =>
        f.AdmiteSubida || f.OtroOriginalVigente || f.ProblemaTipoPropio is not null ? null
        : f.DocumentosVigentes > 1 ? ImpedimentoSubidaTec.VariosVigentes
        : f.Niveles.Any(n => n.AmbitoDocumento == nameof(AmbitoDocumentoRequisito.EspecificoCentro)) ? ImpedimentoSubidaTec.DocumentoDelCentro
        : f.Niveles.Any(n => n.AmbitoDocumento == nameof(AmbitoDocumentoRequisito.EspecificoTce)) ? ImpedimentoSubidaTec.DocumentoDelCliente
        : null;

    /// <summary>
    /// Con una evidencia Aceptada, <see cref="RequerimientoTecDto.PendienteDeValidacion"/> es el único original vigente y sin
    /// veredicto, así que nunca es el aceptado; la comparación de Ids lo deja explícito. Un rechazo manda: es lo que hay que corregir.
    /// </summary>
    private static SustitutaTec? SustitutaDe(RequerimientoTecDto f, EstadoEntregaTec entrega)
    {
        if ((f.RechazoSustituta ?? f.RechazoIndependiente) is { } rechazo)
            return new(rechazo.EsIncompleto ? EstadoRequerimientoTec.Incompleto : EstadoRequerimientoTec.Rechazado,
                rechazo.FechaVeredictoUtc, rechazo.MotivoRechazo);

        return f.PendienteDeValidacion is { } nueva && nueva.DocumentoId != f.Veredicto?.DocumentoOrigenId
            ? new(entrega == EstadoEntregaTec.LecturaVigente ? EstadoRequerimientoTec.PendienteDeValidar : EstadoRequerimientoTec.Guardado)
            : null;
    }

    /// <summary>
    /// Nombre visible de la capa que pide el requisito. Las cuatro capas de plantilla que devuelve la lectura X-2 y el requisito
    /// incluido en el contrato con «Incluir» («Exigencia del contrato», decisión del 2026-12-03) tienen texto propio; una capa
    /// que no se conozca se enseña con un texto genérico, nunca con el valor interno.
    /// </summary>
    private string NivelDe(string capa) => capa switch
    {
        "PorActividad" => textos["NivelActividad"].Value,
        "PorRiesgo" => textos["NivelRiesgo"].Value,
        "DeCentro" => textos["NivelCentro"].Value,
        "ExigenciasClienteEmpresarial" => textos["NivelClienteEmpresarial"].Value,
        RequisitoTecDto.CapaExigenciaContrato => textos["NivelExigenciaContrato"].Value,
        _ => textos["NivelOtro"].Value,
    };

    private static VigenciaRequerimientoTec VigenciaDe(EstadoDocumento? estado) => estado switch
    {
        EstadoDocumento.SinCaducidad or EstadoDocumento.Vigente => VigenciaRequerimientoTec.Vigente,
        EstadoDocumento.Proximo => VigenciaRequerimientoTec.Proximo,
        EstadoDocumento.Urgente => VigenciaRequerimientoTec.Urgente,
        EstadoDocumento.Vencido => VigenciaRequerimientoTec.Vencido,
        EstadoDocumento.EnTolerancia => VigenciaRequerimientoTec.VencidoEnTolerancia,
        _ => VigenciaRequerimientoTec.SinVigencia,
    };
}
