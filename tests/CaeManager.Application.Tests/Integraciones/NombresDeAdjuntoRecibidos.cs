using CaeManager.Domain.Comunicaciones;
using Xunit;

namespace CaeManager.Application.Tests.Integraciones;

/// <summary>Nombres y tipos que puede traer un adjunto entrante y lo que debe quedar guardado, iguales para correo y para WhatsApp.</summary>
public static class NombresDeAdjuntoRecibidos
{
    private const int Limite = AdjuntoMensaje.LongitudMaximaNombreArchivo;

    public static TheoryData<string, string> Casos() => new()
    {
        // Límite exacto: no se toca. Con uno más, se pierde un solo carácter y nunca de la extensión.
        { new string('a', Limite - 4) + ".pdf", new string('a', Limite - 4) + ".pdf" },
        { new string('a', Limite - 3) + ".pdf", new string('a', Limite - 4) + ".pdf" },
        { new string('b', 400) + ".PDF", new string('b', Limite - 4) + ".PDF" },
        // Sin extensión.
        { new string('c', 400), new string('c', Limite) },
        // Extensión larguísima: queda sin extensión. La segunda, cortada sin más, acabaría en «.pdf».
        { "informe." + new string('x', 400), "informe_" + new string('x', Limite - 8) },
        { new string('d', Limite - 4) + ".pdf" + new string('x', 100), new string('d', Limite - 4) + "_pdf" },
        // Con un sufijo temporal, que el almacén ignora: la extensión es la de antes del sufijo, no la que deje el corte.
        { new string('e', 250) + ".pdfxxxx.tmp-1", new string('e', 250) + ".pdfxxxx" },
        { "a." + new string('x', 254) + ".pdf.tmp-1", "a." + new string('x', 254) + ".pdf" },
        // Carácter nulo: PostgreSQL rechazaría el mensaje entero.
        { "infor\0me.pdf", "infor_me.pdf" },
        { "informe.p\0df", "informe_p_df" },
    };

    /// <summary>Tipos de contenido que no se pueden guardar tal como llegan.</summary>
    public static TheoryData<string> TiposInvalidos() => new()
    {
        "",
        "   ",
        "image/png\0",
        "image/" + new string('x', AdjuntoMensaje.LongitudMaximaTipoContenido),
        // Pasa del límite solo por los espacios: tampoco cuenta como imagen.
        "image/png" + new string(' ', AdjuntoMensaje.LongitudMaximaTipoContenido),
    };
}
