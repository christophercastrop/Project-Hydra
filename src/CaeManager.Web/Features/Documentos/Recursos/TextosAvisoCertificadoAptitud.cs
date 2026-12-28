using System.Globalization;
using System.Resources;

namespace CaeManager.Web.Features.Documentos.Recursos;

/// <summary>
/// Textos de <c>AvisoCertificadoAptitud</c>: <c>TextosAvisoCertificadoAptitud.resx</c> es el neutral (español) y
/// <c>TextosAvisoCertificadoAptitud.ca-ES.resx</c> el catalán, con las mismas claves (<c>LocalizacionRecursosYRegistroTests</c>,
/// Architecture.Tests). Se lee con el ayudante estático, igual que <c>TextosVigenciaDocumento</c>: el aviso se monta dentro de
/// varias pantallas y sus tests.
/// </summary>
public sealed class TextosAvisoCertificadoAptitud
{
    private static readonly ResourceManager Recursos = new(typeof(TextosAvisoCertificadoAptitud));

    public static string Texto(string clave) =>
        Recursos.GetString(clave, CultureInfo.CurrentUICulture) ?? clave;
}
