namespace CaeManager.Domain.Comunicaciones;

/// <summary>
/// Un correo ya recibido al que le faltan archivos: su conversación, el mensaje con los adjuntos que constan y un aviso
/// <see cref="TipoEventoConversacion.AdjuntosSinGuardar"/> por cada archivo que falta.
/// </summary>
public sealed record CorreoPorCompletar(Conversacion Conversacion, Mensaje Mensaje, IReadOnlyList<EventoConversacion> Avisos);
