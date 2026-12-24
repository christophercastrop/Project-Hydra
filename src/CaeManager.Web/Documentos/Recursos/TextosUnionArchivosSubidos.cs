using System.Globalization;
using System.Resources;
using CaeManager.Application.Common;

namespace CaeManager.Web.Documentos.Recursos;

/// <summary>
/// Textos para avisar de que el PDF que se guarda en una subida no conserva la firma digital de los originales, comunes a las
/// pantallas que suben archivos. Se leen con el ayudante estático, sin inyectar el localizador, igual que <c>TextosDrawerGestionDocumento</c>.
/// </summary>
public sealed class TextosUnionArchivosSubidos
{
    private static readonly ResourceManager Recursos = new(typeof(TextosUnionArchivosSubidos));

    public static string Texto(string clave) =>
        Recursos.GetString(clave, CultureInfo.CurrentUICulture) ?? clave;

    /// <summary>
    /// El aviso, con los archivos que llevan firma digital y los que no se han podido comprobar. <c>null</c> si consta que
    /// ninguno la lleva o si es un único PDF firmado, que se guarda tal como llegó.
    /// </summary>
    public static string? AvisoDeFirmas(IReadOnlyList<string> nombres, IReadOnlyList<FirmaEnArchivoSubido> firmas)
    {
        if (nombres.Count == 1)
        {
            return firmas[0] == FirmaEnArchivoSubido.NoSeSabe
                ? string.Format(CultureInfo.CurrentCulture, Texto("FirmaSinComprobar"), $"«{nombres[0]}»")
                : null;
        }

        string? Frase(string clave, FirmaEnArchivoSubido firma)
        {
            var afectados = nombres.Where((_, i) => firmas[i] == firma).Select(nombre => $"«{nombre}»").ToList();
            return afectados.Count == 0 ? null : string.Format(CultureInfo.CurrentCulture, Texto(clave), string.Join(", ", afectados));
        }

        var frases = new[]
        {
            Frase("FirmasSePierden", FirmaEnArchivoSubido.ConFirma),
            Frase("FirmasSinComprobar", FirmaEnArchivoSubido.NoSeSabe),
        }.OfType<string>().ToList();
        return frases.Count == 0 ? null : string.Join(" ", frases);
    }
}