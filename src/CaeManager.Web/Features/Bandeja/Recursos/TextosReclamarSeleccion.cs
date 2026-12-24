using System.Globalization;
using System.Resources;

namespace CaeManager.Web.Features.Bandeja.Recursos;

/// <summary>
/// Textos de «Reclamar documentación» en la barra de selección de los listados (<c>ReclamarSeleccion</c>).
/// <c>TextosReclamarSeleccion.resx</c> es el neutral (español) y <c>TextosReclamarSeleccion.ca-ES.resx</c> el catalán, con las
/// mismas claves. Acceso estático, como <see cref="TextosMiTrabajo"/>: las páginas toman el rótulo del botón del componente, sin inyectar otro localizador.
/// </summary>
public sealed class TextosReclamarSeleccion
{
    private static readonly ResourceManager Recursos = new(typeof(TextosReclamarSeleccion));

    public static string Texto(string clave) =>
        Recursos.GetString(clave, CultureInfo.CurrentUICulture) ?? clave;

    public static string Formato(string clave, params object[] argumentos) =>
        string.Format(CultureInfo.CurrentCulture, Texto(clave), argumentos);
}