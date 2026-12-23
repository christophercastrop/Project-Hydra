using CaeManager.Domain.Comunicaciones;
using Xunit;

namespace CaeManager.Application.Tests.Integraciones;

/// <summary>Nombres que puede traer un adjunto entrante y el que debe quedar guardado, iguales para correo y para WhatsApp.</summary>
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
    };
}
