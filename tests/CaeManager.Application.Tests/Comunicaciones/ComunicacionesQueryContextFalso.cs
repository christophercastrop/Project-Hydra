using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Domain.Comunicaciones;

namespace CaeManager.Application.Tests.Comunicaciones;

public class ComunicacionesQueryContextFalso : IComunicacionesQueryContext
{
    public List<Conversacion> ListaConversaciones { get; } = [];
    public IQueryable<Conversacion> Conversaciones
    {
        get
        {
            ContarConsultaFueraDeInstantanea();
            return new TestAsyncQueryable<Conversacion>(ListaConversaciones.AsQueryable());
        }
    }
    public List<Mensaje> ListaMensajes { get; } = [];

    /// <summary>Si se informa, la base no responde: toda consulta a Mensajes falla con esta excepción.</summary>
    public Exception? ExcepcionAlLeerMensajes { get; set; }

    public IQueryable<Mensaje> Mensajes
    {
        get
        {
            if (ExcepcionAlLeerMensajes is { } fallo) throw fallo;
            ContarConsultaFueraDeInstantanea();
            return new TestAsyncQueryable<Mensaje>(ListaMensajes.AsQueryable());
        }
    }
    public List<ParticipanteConversacion> ListaParticipantesConversacion { get; } = [];
    public IQueryable<ParticipanteConversacion> ParticipantesConversacion => Contada(ListaParticipantesConversacion);
    public List<MacroRespuesta> ListaMacrosRespuesta { get; } = [];
    public IQueryable<MacroRespuesta> MacrosRespuesta => new TestAsyncQueryable<MacroRespuesta>(ListaMacrosRespuesta.AsQueryable());
    public List<AdjuntoMensaje> ListaAdjuntosMensaje { get; } = [];
    public IQueryable<AdjuntoMensaje> AdjuntosMensaje => Contada(ListaAdjuntosMensaje);
    public List<SugerenciaVisitaCorreo> ListaSugerenciasVisitaCorreo { get; } = [];
    public IQueryable<SugerenciaVisitaCorreo> SugerenciasVisitaCorreo => Contada(ListaSugerenciasVisitaCorreo);
    public List<SugerenciaGestionCorreo> ListaSugerenciasGestionCorreo { get; } = [];
    public IQueryable<SugerenciaGestionCorreo> SugerenciasGestionCorreo => Contada(ListaSugerenciasGestionCorreo);
    public List<DetalleSugerenciaGestionCorreo> ListaDetallesSugerenciaGestionCorreo { get; } = [];
    public IQueryable<DetalleSugerenciaGestionCorreo> DetallesSugerenciaGestionCorreo => Contada(ListaDetallesSugerenciaGestionCorreo);
    public List<ClasificacionRuidoDetalleGestion> ListaClasificacionesRuidoDetalleGestion { get; } = [];
    public IQueryable<ClasificacionRuidoDetalleGestion> ClasificacionesRuidoDetalleGestion => Contada(ListaClasificacionesRuidoDetalleGestion);
    public List<ContactoWhatsApp> ListaContactosWhatsApp { get; } = [];
    public IQueryable<ContactoWhatsApp> ContactosWhatsApp => new TestAsyncQueryable<ContactoWhatsApp>(ListaContactosWhatsApp.AsQueryable());
    public List<SolicitudPrioridadDocumento> ListaSolicitudesPrioridadDocumento { get; } = [];
    public IQueryable<SolicitudPrioridadDocumento> SolicitudesPrioridadDocumento => new TestAsyncQueryable<SolicitudPrioridadDocumento>(ListaSolicitudesPrioridadDocumento.AsQueryable());
    public List<EventoConversacion> ListaEventosConversacion { get; } = [];
    public IQueryable<EventoConversacion> EventosConversacion => Contada(ListaEventosConversacion);
    public List<NotaInternaConversacion> ListaNotasInternasConversacion { get; } = [];
    public IQueryable<NotaInternaConversacion> NotasInternasConversacion => Contada(ListaNotasInternasConversacion);
    public List<PropuestaRecordatorioConversacion> ListaPropuestasRecordatorioConversacion { get; } = [];
    public IQueryable<PropuestaRecordatorioConversacion> PropuestasRecordatorioConversacion => Contada(ListaPropuestasRecordatorioConversacion);
    public List<RespuestaSugerida> ListaRespuestasSugeridas { get; } = [];
    public List<LecturaVegaAdjunto> ListaLecturasVegaAdjunto { get; } = [];
    public IQueryable<LecturaVegaAdjunto> LecturasVegaAdjunto => Contada(ListaLecturasVegaAdjunto);

    /// <summary>Instantáneas de lectura abiertas (<see cref="EnInstantaneaDeLecturaAsync{T}"/>).</summary>
    public int InstantaneasAbiertas { get; private set; }

    public bool DentroDeInstantanea { get; private set; }

    /// <summary>
    /// Consultas hechas sin instantánea abierta a las conversaciones o a lo que sale de ellas: mensajes, adjuntos, participantes,
    /// notas, propuestas, sugerencias, clasificaciones, eventos, lecturas de Vega e intenciones. No cuenta las macros, los
    /// contactos de WhatsApp ni las solicitudes de prioridad, que no cuelgan de una conversación.
    /// </summary>
    public int ConsultasFueraDeInstantanea { get; private set; }

    /// <summary>Veces que se ejecuta la lectura estricta: más de una modela la repetición de la estrategia de reintentos.</summary>
    public int IntentosDeLaInstantaneaEstricta { get; set; } = 1;

    private List<RespuestaSugerida>? _respuestasAlAbrirLaInstantanea;

    private void ContarConsultaFueraDeInstantanea()
    {
        if (!DentroDeInstantanea)
            ConsultasFueraDeInstantanea++;
    }

    private TestAsyncQueryable<T> Contada<T>(List<T> lista)
    {
        ContarConsultaFueraDeInstantanea();
        return new TestAsyncQueryable<T>(lista.AsQueryable());
    }

    /// <summary>
    /// Modela la instantánea en lo que un doble en memoria puede: mientras está abierta, las sugerencias que se añaden a la
    /// lista no se ven. No modela los cambios de estado de las entidades ya existentes (comparten referencia). Dentro de
    /// otra instantánea (ambiente) ejecuta la lectura sin abrir una nueva, como la implementación real.
    /// </summary>
    public async Task<T> EnInstantaneaDeLecturaAsync<T>(Func<CancellationToken, Task<T>> lectura, CancellationToken cancellationToken = default)
    {
        if (DentroDeInstantanea)
            return await lectura(cancellationToken);

        InstantaneasAbiertas++;
        _respuestasAlAbrirLaInstantanea = [.. ListaRespuestasSugeridas];
        DentroDeInstantanea = true;
        try
        {
            return await lectura(cancellationToken);
        }
        finally
        {
            DentroDeInstantanea = false;
            _respuestasAlAbrirLaInstantanea = null;
        }
    }

    /// <summary>
    /// La misma instantánea: el doble no tiene transacciones ambiente más débiles que rechazar. Con más de un intento descarta
    /// el resultado de los anteriores, como un fallo transitorio al confirmar.
    /// </summary>
    public Task<T> EnInstantaneaDeLecturaEstrictaAsync<T>(Func<CancellationToken, Task<T>> lectura, CancellationToken cancellationToken = default) =>
        EnInstantaneaDeLecturaAsync(async dentro =>
        {
            for (var intento = 1; intento < IntentosDeLaInstantaneaEstricta; intento++) await lectura(dentro);
            return await lectura(dentro);
        }, cancellationToken);

    public int LecturasDeRespuestasSugeridas { get; private set; }

    /// <summary>Se invoca al empezar cada lectura de sugerencias, con su número de orden (1 la primera): permite cambiar los datos entre dos lecturas.</summary>
    public Action<int>? AlLeerRespuestasSugeridas { get; set; }

    public IQueryable<RespuestaSugerida> RespuestasSugeridas
    {
        get
        {
            LecturasDeRespuestasSugeridas++;
            ContarConsultaFueraDeInstantanea();
            AlLeerRespuestasSugeridas?.Invoke(LecturasDeRespuestasSugeridas);
            // Dentro de la instantánea se lee la lista tal como estaba al abrirla: lo añadido después, no se ve.
            return new TestAsyncQueryable<RespuestaSugerida>((_respuestasAlAbrirLaInstantanea ?? ListaRespuestasSugeridas).AsQueryable());
        }
    }
    public List<ClasificacionRuidoMensaje> ListaClasificacionesRuidoMensaje { get; } = [];
    public IQueryable<ClasificacionRuidoMensaje> ClasificacionesRuidoMensaje => Contada(ListaClasificacionesRuidoMensaje);
    public List<ClasificacionRelevanciaCae> ListaClasificacionesRelevanciaCae { get; } = [];
    public IQueryable<ClasificacionRelevanciaCae> ClasificacionesRelevanciaCae => Contada(ListaClasificacionesRelevanciaCae);
    public List<IntencionConversacion> ListaIntencionesConversacion { get; } = [];
    public IQueryable<IntencionConversacion> IntencionesConversacion => Contada(ListaIntencionesConversacion);
}
