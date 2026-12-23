namespace CaeManager.Application.Comunicaciones;

/// <summary>
/// El enlace de un aviso a una conversación. Lo escribe quien crea el aviso y lo lee <see cref="AvisosVisibles"/> para
/// comprobar el acceso: con una sola forma, un aviso nuevo no se queda sin comprobar.
/// </summary>
public static class EnlaceAConversacion
{
    private const string Prefijo = "/comunicaciones?conversacion=";

    public static string Para(Guid conversacionId) => $"{Prefijo}{conversacionId}";

    /// <summary>
    /// La conversación enlazada, o <c>null</c> si el enlace no lleva a ninguna. Un enlace que no se puede interpretar da
    /// <see cref="Guid.Empty"/>, que no es ninguna conversación visible: falla cerrado.
    /// </summary>
    public static Guid? ConversacionDe(string? enlace)
    {
        if (enlace is null || !enlace.StartsWith(Prefijo, StringComparison.OrdinalIgnoreCase)) return null;
        return Guid.TryParse(enlace.AsSpan(Prefijo.Length), out var id) ? id : Guid.Empty;
    }
}
