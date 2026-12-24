using CaeManager.Domain.Inbound.AccesoFisico;

namespace CaeManager.Web.Features.Inbound;

/// <summary>
/// Los dos tonos de cada color del carné, los mismos en el PDF y en la muestra de la pantalla. <paramref name="Fuerte"/> es el
/// fondo de la franja, con el texto en blanco; <paramref name="Claro"/>, el fondo de las iniciales, con el texto en el fuerte.
/// No son tokens del tema: el papel es igual en claro y en oscuro.
/// </summary>
public sealed record TonosCarne(string Fuerte, string Claro)
{
    public static TonosCarne De(ColorCarne color) => color switch
    {
        ColorCarne.Azul => new("#1C2F7C", "#DDE5FF"),
        ColorCarne.Petroleo => new("#0E4C5A", "#D6ECF0"),
        ColorCarne.Ciruela => new("#5B1F6B", "#F0DFF5"),
        ColorCarne.Pizarra => new("#34435A", "#E2E8F0"),
        ColorCarne.Vino => new("#7A2E5D", "#F6E1EE"),
        ColorCarne.Cafe => new("#4A3A2A", "#EFE6DA"),
        _ => throw new ArgumentOutOfRangeException(nameof(color), color, "Color de carné sin tonos."),
    };
}