namespace CaeManager.Application.Common;

/// <summary>
/// Puerto hacia el sistema de alertas operativas (Horizonte 2.4 del plan
/// macro: cola de IA estancada, tasa de error, latencia degradada). Mismo
/// patrón que <see cref="IEmailService"/>: Application declara el qué,
/// Infrastructure decide el cómo — la implementación real
/// (<c>SentryAlertaOperativa</c>) envía el evento a Sentry, que ya tiene
/// Better Stack enganchado para el aviso de verdad al único operador de
/// guardia (decisión ya tomada: reutilizar el canal existente, no montar uno
/// nuevo). Application no puede depender del SDK de Sentry directamente sin
/// romper <c>FronterasDeCapaTests.Application_no_depende_de_Infrastructure</c>
/// — mismo motivo por el que <see cref="Observabilidad"/> mantiene el SDK de
/// OpenTelemetry fuera de aquí.
/// </summary>
public interface IAlertaOperativa
{
    void Emitir(string mensaje, NivelAlertaOperativa nivel);

    /// <summary>
    /// Reporta una excepción real (con su stack trace) a Sentry — distinto
    /// de <see cref="Emitir"/>, que manda un mensaje sin excepción asociada.
    /// Si la excepción puede llevar datos personales o texto libre, se usa <see cref="CapturarExcepcionSinMensaje"/>.
    /// </summary>
    void CapturarExcepcion(Exception excepcion);

    /// <summary>
    /// Reporta el tipo y la pila con un código fijo. Las implementaciones que solo admiten mensajes emiten el código.
    /// </summary>
    void CapturarExcepcionSinMensaje(Exception excepcion, string codigo) => Emitir(codigo, NivelAlertaOperativa.Critica);

    /// <summary>
    /// Deja constancia de un intento fallido SIN generar un evento propio —
    /// queda adjunto como historial al próximo evento emitido dentro del mismo <see cref="IniciarAmbitoDeCaptura"/>.
    /// El mensaje se compone con códigos, tipos e identificadores de correlación permitidos.
    /// </summary>
    void DejarMigaDePan(string mensaje);

    /// <summary>
    /// Abre un ámbito de captura aislado — los <see cref="DejarMigaDePan"/>
    /// emitidos mientras esté vivo solo se adjuntan a un
    /// evento emitido dentro de ESTE mismo ámbito, no
    /// a los de otro trabajo procesado antes o después. Sin esto, todos los
    /// breadcrumbs compartirían un único ámbito global y el historial
    /// adjunto a la alerta de un documento incluiría intentos de otros
    /// documentos sin relación. Se cierra con <see cref="IDisposable.Dispose"/>
    /// al terminar de procesar ese trabajo (con éxito o fallido), antes de
    /// abrir el siguiente.
    /// </summary>
    IDisposable IniciarAmbitoDeCaptura();
}

/// <summary>
/// Deliberadamente solo dos niveles: la guardia de una persona (ver
/// Project-Hydra-Negocio/tecnico/RUNBOOK-ALERTAS.md en el repositorio de negocio) no necesita más
/// granularidad que "esto puede esperar a mañana" frente a "esto hay que
/// mirarlo ahora".
/// </summary>
public enum NivelAlertaOperativa
{
    /// <summary>Degradación que conviene vigilar pero no impide operar (p. ej. latencia por encima de lo normal).</summary>
    Aviso,

    /// <summary>Algo que probablemente esté afectando a usuarios reales ahora mismo (cola de IA parada, tasa de error alta, backup ausente).</summary>
    Critica,
}
