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
    private int? _documentosQueFaltan;
    private bool _documentosSinCalcular;

    private MensajeDetalleDto? UltimoMensaje => Detalle.Mensajes.MaxBy(m => m.FechaUtc);

    /// <summary>Aplicar una plantilla solo escribe en el borrador: no es un paso dado.</summary>
    private EventoDetalleDto? UltimoHecho =>
        Detalle.Eventos.Where(e => e.Tipo != TipoEventoConversacion.PlantillaAplicada).MaxBy(e => e.FechaUtc);

    /// <summary>La próxima en entrar o la que está en curso; si ya pasaron todas, la última.</summary>
    private VisitaDelHiloDto? Visita => VisitaVigente ?? Detalle.Visitas?.MaxBy(v => v.FechaInicio);
    private VisitaDelHiloDto? VisitaVigente
    {
        get
        {
            var hoy = DiaDeNegocio.Hoy();
            return Detalle.Visitas?.Where(v => v.FechaFin >= hoy).MinBy(v => v.FechaInicio);
        }
    }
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

    private static string Momento(DateTime utc) => utc.EnHoraPeninsular().ToString("dd/MM/yyyy HH:mm");

    protected override async Task OnParametersSetAsync()
    {
        if (ReferenceEquals(_calculadoPara, Detalle)) return;
        var detalle = _calculadoPara = Detalle;
        _documentosQueFaltan = null;
        _documentosSinCalcular = false;
        if (VisitaVigente is not { } visita) return;

        try
        {
            var documentacion = await Mediator.Send(new ObtenerDocumentacionVisitaQuery(visita.Id), _ciclo.Token);
            if (!ReferenceEquals(_calculadoPara, detalle)) return;
            _documentosQueFaltan = documentacion?.Trabajadores.Select(t => t.Documentacion).Prepend(documentacion.Empresa)
                .Sum(s => s.Documentos.Count(d => d.Estado is EstadoDocumento.Faltante or EstadoDocumento.Vencido));
        }
        catch (OperationCanceledException) when (_ciclo.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!ReferenceEquals(_calculadoPara, detalle)) return;
            // Callarlo se leería como «no falta nada».
            _documentosSinCalcular = true;
            Logger.LogError("No se pudo calcular qué documentos faltan para la Visita {VisitaId}. {Diagnostico}", visita.Id, CaeManager.Application.Common.DiagnosticoExcepcion.Describir(ex));
        }
    }

    public void Dispose()
    {
        _ciclo.Cancel();
        _ciclo.Dispose();
    }
}
