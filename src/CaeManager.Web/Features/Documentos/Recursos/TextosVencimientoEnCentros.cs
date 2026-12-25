using System.Globalization;
using System.Resources;
using CaeManager.Application.Documentos;

namespace CaeManager.Web.Features.Documentos.Recursos;

/// <summary>
/// Textos de <c>VencimientoEnCentros</c>: en qué Centros de Trabajo vence antes un documento, y su fecha propia.
/// <c>TextosVencimientoEnCentros.resx</c> es el neutral (español) y <c>TextosVencimientoEnCentros.ca-ES.resx</c> el catalán, con
/// las mismas claves. Se lee sin inyectar el localizador, como <see cref="TextosVigenciaDocumento"/>: el componente se monta en
/// Alertas, Mi trabajo, Inicio y Calendario.
/// </summary>
public sealed class TextosVencimientoEnCentros
{
    private static readonly ResourceManager Recursos = new(typeof(TextosVencimientoEnCentros));

    public static string Texto(string clave) =>
        Recursos.GetString(clave, CultureInfo.CurrentUICulture) ?? clave;

    public static string Formato(string clave, params object[] argumentos) =>
        string.Format(CultureInfo.CurrentCulture, Texto(clave), argumentos);

    /// <summary>El primer Centro que adelanta la fecha y cuántos más: «en Planta Norte y 1 Centro más».</summary>
    public static string Resumen(VencimientoAdelantado adelanto) => adelanto.Centros.Count switch
    {
        1 => Formato("EnUnCentro", adelanto.Centros[0].CentroNombre),
        2 => Formato("EnUnCentroYOtro", adelanto.Centros[0].CentroNombre),
        var total => Formato("EnUnCentroYOtros", adelanto.Centros[0].CentroNombre, total - 1)
    };
}
