using CaeManager.Application.Comunicaciones.Queries.ObtenerConversacionPorId;
using CaeManager.Application.Visitas.Queries.ObtenerDocumentacionVisita;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Documentos;
using Microsoft.AspNetCore.Components;

namespace CaeManager.Web.Features.Comunicaciones.Components;

public sealed partial class SituacionConversacion : IDisposable
{
    [Parameter, EditorRequired] public ConversacionDetalleDto Detalle { get; set; } = default!;

    private readonly CancellationTokenSource _ciclo = new();
    private ConversacionDetalleDto? _calculadoPara;
    private DateOnly _hoy;
    private int _calculo;
    private string? _documentos;

    /// <summary>De una persona: un acuse o una autorrespuesta ni contesta ni pide contestación, como en la lista de la bandeja.</summary>
    private MensajeDetalleDto? UltimoMensaje => Detalle.Mensajes.Where(m => !m.EsAutomatico).MaxBy(m => m.FechaUtc);

    private static string ClaveDelMensaje(MensajeDetalleDto mensaje) => mensaje switch
    {
        { Direccion: DireccionMensaje.Entrante } => "MensajeRecibido",
        { EstadoEntrega: EstadoEntregaMensaje.Fallido } => "MensajeNoEntregado",
        _ => "MensajeEnviado"
    };

    /// <summary>Aplicar una plantilla solo escribe en el borrador: no es un paso dado.</summary>
    private EventoDetalleDto? UltimoHecho =>
        Detalle.Eventos.Where(e => e.Tipo != TipoEventoConversacion.PlantillaAplicada).MaxBy(e => e.FechaUtc);

    /// <summary>La próxima en entrar o la que está en curso; si ya pasaron todas, la última.</summary>
    private VisitaDelHiloDto? Visita => VisitaVigente ?? Detalle.Visitas?.MaxBy(v => v.FechaInicio);

    /// <summary>Con el día del cálculo, no el del repintado: el enlace y los documentos son siempre de la misma Visita.</summary>
    private VisitaDelHiloDto? VisitaVigente => Detalle.Visitas?.Where(v => v.FechaFin >= _hoy).MinBy(v => v.FechaInicio);
    private int OtrasVisitas => (Detalle.Visitas?.Count ?? 0) - 1;

    private string Espera => Detalle.Estado switch
    {
        EstadoConversacion.EsperandoRespuestaExterna => ConFecha("EsperaExterna"),
        EstadoConversacion.EnEsperaDeTercero => ConFecha("EsperaTercero"),
        EstadoConversacion.Resuelta => ConFecha("Resuelta"),
        EstadoConversacion.Cerrada => ConFecha("Cerrada"),
        _ when UltimoMensaje is { Direccion: DireccionMensaje.Entrante } recibido => Textos["SinRespuestaNuestra", Momento(recibido.FechaUtc)],
        _ => Textos["SinEsperaAnotada"]
    };

    private string ConFecha(string clave) =>
        Detalle.EstadoDesdeUtc is { } desde ? Textos[clave + "Desde", Momento(desde)] : Textos[clave];

    private string TextoDe(EventoDetalleDto hecho) => hecho.Tipo switch
    {
        TipoEventoConversacion.AdjuntosSinGuardar => TextosAdjunto["FaltanArchivosDelCorreo"],
        TipoEventoConversacion.CorreoSinCompletar => TextosAdjunto["CorreoSinCompletar"],
        _ => hecho.Descripcion
    };

    private static string Momento(DateTime utc) => utc.EnHoraPeninsular().ToString("dd/MM/yyyy HH:mm");

    protected override async Task OnParametersSetAsync()
    {
        var hoy = DiaDeNegocio.Hoy();
        if (ReferenceEquals(_calculadoPara, Detalle) && _hoy == hoy) return;
        (_calculadoPara, _hoy) = (Detalle, hoy);
        var calculo = ++_calculo;
        _documentos = null;
        if (VisitaVigente is not { } visita) return;

        try
        {
            var documentacion = await Mediator.Send(new ObtenerDocumentacionVisitaQuery(visita.Id), _ciclo.Token);
            if (_calculo != calculo) return;
            _documentos = ResumirDocumentos(documentacion);
        }
        catch (OperationCanceledException) when (_ciclo.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (_calculo != calculo) return;
            // Callarlo se leería como «no falta nada».
            _documentos = Textos["DocumentosSinCalcular"];
            Logger.LogError("No se pudo calcular qué documentos faltan para la Visita {VisitaId}. {Diagnostico}", visita.Id, CaeManager.Application.Common.DiagnosticoExcepcion.Describir(ex));
        }
    }

    /// <summary>
    /// «Lo exigido está cubierto» solo cuando se sabe: sin gestión CAE no se exige nada, sin Trabajadores no hay a quién comprobar, uno
    /// eliminado no se puede comprobar, y una vigencia sin confirmar no es ni vigente ni vencida, así que se dice aparte.
    /// Cuenta Tipos de documento, no Documentos: dos caducados del mismo Tipo son una sola cosa que falta.
    /// </summary>
    private string ResumirDocumentos(DocumentacionVisitaDto? documentacion)
    {
        if (documentacion is null) return Textos["DocumentosSinCalcular"];
        if (!documentacion.RequiereGestionCae) return Textos["CentroSinGestionCae"];
        if (documentacion.Trabajadores.Count + documentacion.TrabajadoresNoEncontrados == 0) return Textos["VisitaSinTrabajadores"];

        var coberturas = documentacion.Trabajadores.Select(t => t.Documentacion).Prepend(documentacion.Empresa)
            .SelectMany(s => s.Documentos.DistinctBy(d => d.TipoDocumentoId)).Select(d => d.Cobertura).ToList();
        var faltan = coberturas.Count(c => c is CoberturaDeVisita.Falta or CoberturaDeVisita.VenceAntes);
        var sinConfirmar = coberturas.Count(c => c == CoberturaDeVisita.SinConfirmar);
        var noEncontrados = documentacion.TrabajadoresNoEncontrados;

        var partes = new List<string>();
        if (faltan > 0) partes.Add(Textos[faltan == 1 ? "UnDocumento" : "VariosDocumentos", faltan]);
        if (sinConfirmar > 0) partes.Add(Textos[sinConfirmar == 1 ? "UnoSinConfirmar" : "VariosSinConfirmar", sinConfirmar]);
        if (noEncontrados > 0) partes.Add(Textos[noEncontrados == 1 ? "UnTrabajadorEliminado" : "VariosTrabajadoresEliminados", noEncontrados]);
        return partes.Count == 0 ? Textos["NingunDocumento"] : string.Join("; ", partes);
    }

    public void Dispose()
    {
        _ciclo.Cancel();
        _ciclo.Dispose();
    }
}
