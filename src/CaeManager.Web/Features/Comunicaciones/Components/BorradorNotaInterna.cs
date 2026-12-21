namespace CaeManager.Web.Features.Comunicaciones.Components;

/// <summary>
/// La nota interna a medias de una apertura de conversación. La guarda la página y no el redactor: una recarga del hilo que
/// pide la persona (tras enviar, cambiar el estado o la prioridad) desmonta el redactor y lo vuelve a montar. Lo que se relee
/// sin pedirlo (llega un mensaje) o al no salir una respuesta porque otra persona ya contestó se relee en sitio y no lo desmonta.
/// </summary>
public sealed class BorradorNotaInterna
{
    public string Texto { get; set; } = string.Empty;

    /// <summary>Hay un guardado en vuelo: el redactor que se monte mientras tanto no ofrece guardar la misma nota otra vez.</summary>
    public bool Guardando { get; set; }

    public bool TieneTexto => !string.IsNullOrWhiteSpace(Texto);
}
