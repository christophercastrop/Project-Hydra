using System.Globalization;
using CaeManager.Domain.Trabajadores;

namespace CaeManager.Application.Importacion.Maestra;

/// <summary>
/// Valores de la columna «Tipo de contratación» de la plantilla maestra. Un texto que no es ninguno de ellos no se
/// interpreta: suponer «Cuenta ajena» pediría al Trabajador documentos que no son los suyos.
/// </summary>
public static class RotulosTipoContratacion
{
    public const string Campo = "Tipo de contratación";

    public static string De(TipoContratacion tipo) => tipo switch
    {
        TipoContratacion.CuentaAjena => "Cuenta ajena",
        TipoContratacion.Autonomo => "Autónomo",
        TipoContratacion.Voluntario => "Voluntario",
        TipoContratacion.Extranjero => "Extranjero",
        _ => throw new ArgumentOutOfRangeException(nameof(tipo), tipo, "Tipo de contratación desconocido."),
    };

    /// <summary>Los valores admitidos, como se enseñan en la plantilla y en el motivo de una fila omitida.</summary>
    public static string Admitidos => string.Join(", ", Enum.GetValues<TipoContratacion>().Select(De));

    public static TipoContratacion? Leer(string texto)
    {
        if (Es(texto, "Por cuenta ajena")) return TipoContratacion.CuentaAjena;
        foreach (var tipo in Enum.GetValues<TipoContratacion>())
            if (Es(texto, De(tipo)))
                return tipo;
        return null;
    }

    private static bool Es(string texto, string rotulo) =>
        string.Compare(texto.Trim(), rotulo, CultureInfo.InvariantCulture, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) == 0;
}
