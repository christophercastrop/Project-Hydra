using CaeManager.Domain.Documentos;

namespace CaeManager.Application.Inbound;

/// <summary>
/// La única regla con la que el Tenant TEC y el Tenant TCE emparejan sus tipos de documento por el nombre: sin espacios exteriores
/// ni distinción de mayúsculas. Los acentos y cualquier otra diferencia cuentan; no se busca por parecido. Se compara en memoria:
/// la intercalación de la base sí distingue mayúsculas. Lo que se enseña es siempre el nombre del catálogo del Tenant TCE (D1).
/// </summary>
internal sealed class NombreTipoDocumento : IEqualityComparer<string>
{
    public static NombreTipoDocumento Comparador { get; } = new();

    public static bool Corresponden(string uno, string otro) => Comparador.Equals(uno, otro);

    /// <summary>
    /// El certificado de aptitud solo se reconoce por su nombre exacto (<see cref="TipoDocumento.EsNombreCertificadoAptitud"/>), en
    /// los dos catálogos: para el Tenant TEC, una variante ni cuenta ni se sube aunque su tipo no esté marcado como de salud.
    /// </summary>
    public static bool AdmiteVariante(string nombre) => !Corresponden(nombre, TipoDocumento.NombreCertificadoAptitud);

    public bool Equals(string? x, string? y) => string.Equals(x?.Trim(), y?.Trim(), StringComparison.OrdinalIgnoreCase);

    public int GetHashCode(string obj) => StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Trim());
}
