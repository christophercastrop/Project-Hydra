using System.Globalization;
using System.Text;
using CaeManager.Domain.Common;

namespace CaeManager.Domain.Centros;

/// <summary>Qué dice un <see cref="CentroAlias"/> del Centro.</summary>
public enum ClaseAliasCentro
{
    /// <summary>Otro nombre con el que correos, plataformas o la propia Empresa llaman a este Centro.</summary>
    OtroNombre = 0,

    /// <summary>Un nombre parecido que NO es este Centro. Solo avisa y frena: nunca sirve para encontrarlo.</summary>
    NoConfundir = 1
}

/// <summary>De dónde sacó el nombre la persona que lo apuntó.</summary>
public enum OrigenAliasCentro
{
    Correo = 0,
    Plataforma = 1,
    Excel = 2,
    Empresa = 3,
    Otro = 4
}

/// <summary>
/// Un nombre alternativo de un <see cref="Centro"/>, o un nombre parecido con el que no hay que confundirlo
/// (<see cref="Clase"/>). Lo apunta siempre una persona: queda quién y cuándo. Un alias ayuda a encontrar y a proponer
/// el Centro; nunca crea nada por sí solo.
///
/// El mismo texto puede estar en dos Centros: no se impide, porque pasa de verdad, y entonces no decide por ninguno
/// (<c>ReglaNombresDeCentro</c>). Dentro de un Centro no se repite, comparado por <see cref="TextoNormalizado"/>.
/// </summary>
public class CentroAlias : EntidadConTenant
{
    public const int LongitudMaximaTexto = 200;

    /// <summary>Letras y números que necesita un nombre para decir algo: «A» o «la» aparecen en cualquier correo.</summary>
    public const int MinimoLetrasONumeros = 3;
    public const int MaximoPorCentro = 30;

    public Guid CentroId { get; private set; }
    public string Texto { get; private set; } = string.Empty;
    public string TextoNormalizado { get; private set; } = string.Empty;
    public ClaseAliasCentro Clase { get; private set; }
    public OrigenAliasCentro Origen { get; private set; }
    public Guid ConfirmadoPorUsuarioId { get; private set; }
    public DateTime ConfirmadoEnUtc { get; private set; }

    private CentroAlias()
    {
    }

    public CentroAlias(
        Guid centroId, string texto, ClaseAliasCentro clase, OrigenAliasCentro origen, Guid confirmadoPorUsuarioId, DateTime confirmadoEnUtc)
    {
        if (centroId == Guid.Empty)
            throw new ArgumentException("El nombre alternativo debe pertenecer a un Centro.", nameof(centroId));
        if (confirmadoPorUsuarioId == Guid.Empty)
            throw new ArgumentException("El nombre alternativo debe decir quién lo confirmó.", nameof(confirmadoPorUsuarioId));
        if (!Enum.IsDefined(clase))
            throw new ArgumentOutOfRangeException(nameof(clase));
        if (!Enum.IsDefined(origen))
            throw new ArgumentOutOfRangeException(nameof(origen));

        var recortado = texto?.Trim() ?? string.Empty;
        var normalizado = Normalizar(recortado);
        if (!EsSuficiente(normalizado))
            throw new ArgumentException($"El nombre alternativo necesita al menos {MinimoLetrasONumeros} letras o números.", nameof(texto));
        if (recortado.Length > LongitudMaximaTexto || normalizado.Length > LongitudMaximaTexto)
            throw new ArgumentException($"El nombre alternativo no puede superar {LongitudMaximaTexto} caracteres.", nameof(texto));

        CentroId = centroId;
        Texto = recortado;
        TextoNormalizado = normalizado;
        Clase = clase;
        Origen = origen;
        ConfirmadoPorUsuarioId = confirmadoPorUsuarioId;
        ConfirmadoEnUtc = confirmadoEnUtc;
    }

    /// <summary>Si un texto ya normalizado llega a <see cref="MinimoLetrasONumeros"/>, sin contar los espacios.</summary>
    public static bool EsSuficiente(string normalizado) => normalizado.Count(c => c != ' ') >= MinimoLetrasONumeros;

    /// <summary>
    /// Palabras en mayúsculas, sin acentos ni signos y separadas por un espacio: «Ctra. Nave-2» y «CTRA NAVE 2» son el
    /// mismo nombre. También lo son «Nave 2ª» y «Nave 2a»: el correo que se compara llega con esos signos ya convertidos.
    /// Un texto que no es Unicode válido (medio emoji) devuelve vacío: no es un nombre.
    /// </summary>
    public static string Normalizar(string? texto)
    {
        if (string.IsNullOrWhiteSpace(texto))
            return string.Empty;

        string descompuesto;
        try
        {
            descompuesto = texto.Normalize(NormalizationForm.FormKD);
        }
        catch (ArgumentException)
        {
            return string.Empty;
        }

        var limpio = new StringBuilder(descompuesto.Length);
        var separar = false;
        foreach (var caracter in descompuesto)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(caracter) == UnicodeCategory.NonSpacingMark)
                continue;

            if (!char.IsLetterOrDigit(caracter))
            {
                separar = limpio.Length > 0;
                continue;
            }

            if (separar)
                limpio.Append(' ');
            separar = false;
            limpio.Append(char.ToUpperInvariant(caracter));
        }

        return limpio.ToString();
    }
}
