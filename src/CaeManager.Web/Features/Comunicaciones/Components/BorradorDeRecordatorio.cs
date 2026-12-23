namespace CaeManager.Web.Features.Comunicaciones.Components;

/// <summary>
/// Lo escrito y sin enviar en un recordatorio propuesto. Es de la página y dura lo que la apertura de la conversación:
/// <see cref="RecordatorioPropuesto"/> lo mantiene al día mientras se escribe y lo recupera al volver a montarse, así que retirar el
/// formulario (una relectura del hilo que falla, por ejemplo) no lo pierde. Leerlo no lo gasta: solo se borra al enviarlo, al descartarlo
/// o al dejar de haber recordatorio.
/// </summary>
public sealed class BorradorDeRecordatorio(Action alEmpezarOTerminar)
{
    private (Guid ConversacionId, string Texto)? _escrito;

    /// <summary>Hay algo escrito, con el formulario a la vista o sin él: la página pregunta antes de salir.</summary>
    public bool HayTexto => _escrito is not null;

    public string? Texto(Guid conversacionId) =>
        _escrito is { } escrito && escrito.ConversacionId == conversacionId ? escrito.Texto : null;

    public void Guardar(Guid conversacionId, string texto) => Fijar((conversacionId, texto));

    /// <summary>La persona ha aceptado perderlo al salir de la conversación.</summary>
    public void Olvidar() => Fijar(null);

    /// <summary>Lo de esa conversación ya se envió, se descartó o vuelve a ser el texto de partida.</summary>
    public void Olvidar(Guid conversacionId)
    {
        if (_escrito?.ConversacionId == conversacionId) Fijar(null);
    }

    /// <summary>
    /// La página se repinta cuando empieza o deja de haber texto, no con cada tecla: el aviso del navegador al cerrar la pestaña se decide
    /// al pintar.
    /// </summary>
    private void Fijar((Guid, string)? escrito)
    {
        var habia = HayTexto;
        _escrito = escrito;
        if (habia != HayTexto) alEmpezarOTerminar();
    }
}
