using System.Globalization;
using System.Resources;

namespace CaeManager.Web.Features.Comunicaciones.Recursos;

/// <summary>
/// Textos de «Reclamar documentación» en la barra de selección de los listados (<c>ReclamarSeleccion</c>).
/// <c>TextosReclamarSeleccion.resx</c> es el neutral (español) y <c>TextosReclamarSeleccion.ca-ES.resx</c> el catalán, con las
/// mismas claves. Acceso estático: el rótulo del botón se registra con el componente (<c>ComunicacionesServicios</c>).
/// </summary>
public sealed class TextosReclamarSeleccion
{
    private static readonly ResourceManager Recursos = new(typeof(TextosReclamarSeleccion));

    public static string Texto(string clave) =>
        Recursos.GetString(clave, CultureInfo.CurrentUICulture) ?? clave;

    public static string Formato(string clave, params object[] argumentos) =>
        string.Format(CultureInfo.CurrentCulture, Texto(clave), argumentos);
}