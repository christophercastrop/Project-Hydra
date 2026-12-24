using CaeManager.Application.Comunicaciones.Queries.ObtenerQueHayQueHacer;
using CaeManager.Domain.Centros;
using MediatR;
using Microsoft.AspNetCore.Components;

namespace CaeManager.Web.Features.Comunicaciones.Components;

/// <summary>Ver <c>QueHayQueHacer.razor</c>. Recibe la conversación o la Gestión; la consulta decide qué puede ver quien mira.</summary>
public partial class QueHayQueHacer : ComponentBase, IDisposable
{
    /// <summary>Cuántas tareas se enseñan antes de «Ver todas».</summary>
    internal const int TareasVisibles = 5;

    private readonly string _id = Guid.CreateVersion7().ToString("N");
    private (Guid?, Guid?, object?)? _pedido;
    private CancellationTokenSource? _carga;
    private IReadOnlyList<TareaPorHacerDto>? _tareas;
    private bool _cargando;
    private bool _error;
    private bool _verTodas;

    [Inject] private IMediator Mediator { get; set; } = default!;

    [Parameter] public Guid? ConversacionId { get; set; }

    [Parameter] public Guid? GestionId { get; set; }

    /// <summary>
    /// Cuando cambia, la lista se vuelve a leer aunque sea la misma conversación o Gestión: quien lo pinta pasa aquí el
    /// dato que acaba de cambiar (el estado de la Gestión al completarla, por ejemplo).
    /// </summary>
    [Parameter] public object? Revision { get; set; }

    private string IdTitulo => $"que-hay-que-hacer-{_id}";

    public void Dispose() => Cancelar();

    protected override async Task OnParametersSetAsync()
    {
        var pedido = (ConversacionId, GestionId, Revision);
        // Equals y no ==: el == de tuplas compara Revision por referencia y un enum llega en una caja nueva en cada pintado.
        if (_pedido is { } anterior && anterior.Equals(pedido)) return;

        _pedido = pedido;
        _verTodas = false;
        await CargarAsync();
    }

    private void Cancelar()
    {
        _carga?.Cancel();
        _carga?.Dispose();
        _carga = null;
    }

    /// <summary>
    /// La respuesta solo se escribe si sigue siendo la de la última petición: si mientras viajaba se cambió de Gestión
    /// (o se cerró el panel), se descarta, tanto el resultado como el fallo.
    /// </summary>
    private async Task CargarAsync()
    {
        Cancelar();
        var carga = _carga = new CancellationTokenSource();
        var token = carga.Token;
        _cargando = true;
        _error = false;
        _tareas = null;

        try
        {
            var tareas = await Mediator.Send(new ObtenerQueHayQueHacerQuery(ConversacionId, GestionId), token);
            if (carga == _carga) _tareas = tareas;
        }
        catch (Exception)
        {
            if (carga == _carga) _error = true;
        }
        finally
        {
            if (carga == _carga) _cargando = false;
        }
    }

    /// <summary>La tarea escrita con verbo y objeto. Un nombre que no llega se omite; no se rellena.</summary>
    private string Accion(TareaPorHacerDto tarea)
    {
        var centro = tarea.CentroNombre;
        var trabajador = tarea.TrabajadorNombre;
        var documento = tarea.TipoDocumentoNombre;
        var remitente = tarea.Fuente.Detalle;
        // En los requisitos de documento, sin Trabajador es la empresa la que lo debe.
        var titular = trabajador ?? Textos["TitularEmpresa"].Value;
        var nombreDocumento = documento ?? Textos["NoConsta"].Value;

        return tarea.Tipo switch
        {
            TipoTareaPorHacer.ContestarMensaje => string.IsNullOrWhiteSpace(remitente)
                ? Textos["ContestarSinRemitente"]
                : Textos["Contestar", remitente],
            TipoTareaPorHacer.RevisarVisitaPropuesta => centro is null
                ? Textos["RevisarVisitaSinCentro"]
                : Textos["RevisarVisita", centro],
            TipoTareaPorHacer.AveriguarDatosDeVisitaPropuesta => (centro, tarea.Fecha) switch
            {
                ({ } conocido, _) => Textos["DatosVisitaSinFecha", conocido],
                (null, null) => Textos["DatosVisitaSinCentroNiFecha"],
                _ => Textos["DatosVisitaSinCentro"]
            },
            TipoTareaPorHacer.RevisarGestionPropuesta => (documento, trabajador) switch
            {
                ({ } d, { } t) => Textos["RevisarGestion", d, t],
                ({ } d, null) => Textos["RevisarGestionSinTrabajador", d],
                (null, { } t) => Textos["RevisarGestionSinDocumento", t],
                _ => Textos["RevisarGestionSinDatos"]
            },
            TipoTareaPorHacer.AnotarVisitaPedida => string.IsNullOrWhiteSpace(remitente)
                ? Textos["AnotarVisitaSinRemitente"]
                : Textos["AnotarVisita", remitente],
            TipoTareaPorHacer.AveriguarAccesoAlCentro => centro is null
                ? Textos["AccesoSinCentro"]
                : Textos["Acceso", centro],
            TipoTareaPorHacer.AveriguarQuienEntra => centro is null
                ? Textos["QuienEntraSinCentro"]
                : Textos["QuienEntra", centro],
            TipoTareaPorHacer.ComprobarDocumentacion => centro is null
                ? Textos["ComprobarSinCentro"]
                : Textos["Comprobar", centro],
            TipoTareaPorHacer.PedirDocumento => Textos["Pedir", nombreDocumento, titular],
            TipoTareaPorHacer.RenovarDocumento => Textos["Renovar", nombreDocumento, titular],
            TipoTareaPorHacer.ConfirmarVigencia => Textos["Confirmar", nombreDocumento, titular],
            TipoTareaPorHacer.CompletarGestion => documento is null || trabajador is null
                ? Textos["CompletarSinDatos"]
                : Textos["Completar", documento, trabajador],
            // Un tipo nuevo sin texto no enseña su nombre interno; QueHayQueHacerTests falla si alguno cae aquí.
            _ => Textos["TareaSinTexto"]
        };
    }

    private string Fuente(FuenteTareaPorHacer fuente)
    {
        var fecha = Dia(fuente.Fecha);
        var detalle = string.IsNullOrWhiteSpace(fuente.Detalle) ? null : fuente.Detalle;
        return fuente.Origen switch
        {
            OrigenTareaPorHacer.Mensaje => detalle is null
                ? Textos["FuenteMensajeSinRemitente", fecha]
                : Textos["FuenteMensaje", detalle, fecha],
            OrigenTareaPorHacer.Visita => detalle is null
                ? Textos["FuenteVisitaSinCentro", fecha]
                : Textos["FuenteVisita", detalle, fecha],
            _ when fuente.Id == GestionId => Textos["FuenteEstaGestion", fecha],
            _ => detalle is null
                ? Textos["FuenteGestionSinCentro", fecha]
                : Textos["FuenteGestion", detalle, fecha]
        };
    }

    /// <summary>
    /// <c>Fecha</c> no significa lo mismo en todas las tareas: entrada propuesta en las de Visita propuesta, vencimiento
    /// para ese Centro en la de renovar. En las demás no se rotula.
    /// </summary>
    private string? FechaRotulada(TareaPorHacerDto tarea) => (tarea.Tipo, tarea.Fecha) switch
    {
        (TipoTareaPorHacer.RevisarVisitaPropuesta or TipoTareaPorHacer.AveriguarDatosDeVisitaPropuesta, { } entrada)
            => Textos["EntradaPropuesta", Dia(entrada)].Value,
        (TipoTareaPorHacer.RenovarDocumento, { } vencimiento) => Textos["VencimientoEnElCentro", Dia(vencimiento)].Value,
        _ => null
    };

    private string Destino(AccesoAlCentro acceso) => acceso.Tipo == TipoCanalGestion.Email
        ? Textos["AccesoCorreo", acceso.Destino]
        : Textos["AccesoPlataforma", acceso.Destino];

    /// <summary>
    /// Solo rutas que existen y que se pueden construir con lo que trae la tarea. Una tarea de mensaje abre su
    /// conversación, salvo dentro de ella misma; una Gestión manual no tiene página propia y va sin enlace.
    /// </summary>
    private (string Ruta, string Texto)? Enlace(TareaPorHacerDto tarea) => tarea.Tipo switch
    {
        TipoTareaPorHacer.AveriguarAccesoAlCentro when tarea.CentroId is { } centroId
            => ($"/centros/{centroId}", Textos["AbrirCentro"].Value),
        TipoTareaPorHacer.AveriguarQuienEntra or TipoTareaPorHacer.ComprobarDocumentacion or TipoTareaPorHacer.PedirDocumento
            or TipoTareaPorHacer.RenovarDocumento or TipoTareaPorHacer.ConfirmarVigencia
            when tarea.Fuente.Origen == OrigenTareaPorHacer.Visita
            => ($"/visitas/{tarea.Fuente.Id}", Textos["AbrirVisita"].Value),
        _ when tarea.Fuente.ConversacionId is { } conversacionId && conversacionId != ConversacionId
            => ($"/comunicaciones?conversacion={conversacionId}", Textos["AbrirConversacion"].Value),
        _ => null
    };

    private static string Dia(DateOnly fecha) => fecha.ToString("dd/MM/yyyy");
}
