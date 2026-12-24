using System.Globalization;
using System.Resources;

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
}
