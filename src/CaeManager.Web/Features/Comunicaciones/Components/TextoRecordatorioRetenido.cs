namespace CaeManager.Web.Features.Comunicaciones.Components;

/// <summary>
/// Lo escrito en un recordatorio propuesto cuyo formulario se ha retirado sin que nadie lo descarte: una relectura del hilo que falla, por
/// ejemplo. Es de la página y dura lo que la apertura de la conversación; al volver a pintarla, <see cref="RecordatorioPropuesto"/> lo recupera.
/// </summary>
public sealed class TextoRecordatorioRetenido(Action alRetener)
{
    private (Guid ConversacionId, string Texto)? _retenido;

    /// <summary>Hay texto sin formulario que lo enseñe: la página pregunta antes de salir.</summary>
    public bool HayTexto => _retenido is not null;

    /// <summary>La página se repinta al retener, para que el aviso del navegador al cerrar la pestaña también lo tenga en cuenta.</summary>
    public void Retener(Guid conversacionId, string texto)
    {
        _retenido = (conversacionId, texto);
        alRetener();
    }

    /// <summary>Lo devuelve una sola vez, y solo a la conversación para la que se escribió.</summary>
    public string? Recuperar(Guid conversacionId)
    {
        if (_retenido is not { } retenido || retenido.ConversacionId != conversacionId) return null;
        _retenido = null;
        return retenido.Texto;
    }

    public void Olvidar() => _retenido = null;

    /// <summary>Lo de esa conversación ya se envió o se descartó.</summary>
    public void Olvidar(Guid conversacionId)
    {
        if (_retenido?.ConversacionId == conversacionId) _retenido = null;
    }
}
