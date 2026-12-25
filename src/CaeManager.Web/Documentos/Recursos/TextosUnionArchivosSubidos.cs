using System.Globalization;
using System.Resources;
using CaeManager.Application.Common;

namespace CaeManager.Web.Documentos.Recursos;

/// <summary>
/// Textos del aviso previo a unir varios archivos de una subida en un solo PDF, comunes a las pantallas que lo hacen. Se leen
/// con el ayudante estático, sin inyectar el localizador, igual que <c>TextosDrawerGestionDocumento</c>.
/// </summary>
public sealed class TextosUnionArchivosSubidos
{
    private static readonly ResourceManager Recursos = new(typeof(TextosUnionArchivosSubidos));

    public static string Texto(string clave) =>
        Recursos.GetString(clave, CultureInfo.CurrentUICulture) ?? clave;

    /// <summary>
    /// El aviso de que el PDF unido no conserva la firma electrónica de los originales, con los archivos que la llevan y los que
    /// no se han podido comprobar. <c>null</c> si no hay nada que unir o consta que ninguno la lleva.
    /// </summary>
    public static string? AvisoDeFirmas(IReadOnlyList<string> nombres, IReadOnlyList<FirmaEnArchivoSubido> firmas)
    {
        if (nombres.Count < 2)
            return null;

        string? Frase(string claveUna, string claveVarias, FirmaEnArchivoSubido firma)
        {
            var afectados = nombres.Where((_, i) => firmas[i] == firma).Select(nombre => $"«{nombre}»").ToList();
            return afectados.Count == 0 ? null : string.Format(CultureInfo.CurrentCulture,
                Texto(afectados.Count == 1 ? claveUna : claveVarias), string.Join(", ", afectados));
        }

        var frases = new[]
        {
            Frase("FirmasSePierdenUna", "FirmasSePierdenVarias", FirmaEnArchivoSubido.ConFirma),
            Frase("FirmasSinComprobarUna", "FirmasSinComprobarVarias", FirmaEnArchivoSubido.NoSeSabe),
        }.OfType<string>().ToList();
        return frases.Count == 0 ? null : string.Join(" ", frases);
    }
}