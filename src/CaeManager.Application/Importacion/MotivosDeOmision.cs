using System.Globalization;
using System.Resources;

namespace CaeManager.Application.Importacion;

/// <summary>
/// Motivos compartidos por el análisis y la confirmación de las plantillas.
/// <see cref="RecorteDeAnalisisAlAmbito"/> usa los de Clientes y Documentos
/// para adaptar la vista previa al ámbito de la carga masiva.
/// </summary>
public static class MotivosDeOmision
{
    private static readonly ResourceManager Textos = new(
        "CaeManager.Application.Importacion.Recursos.Omisiones", typeof(MotivosDeOmision).Assembly);

    public static string CentroDeOtraEmpresa => Textos.GetString(nameof(CentroDeOtraEmpresa))!;
    public static string TrabajadorDeOtraEmpresa => Textos.GetString(nameof(TrabajadorDeOtraEmpresa))!;
    public static string TipoDocumentoArchivado => Textos.GetString(nameof(TipoDocumentoArchivado))!;
    public static string TipoDocumentoDeOtroAmbito => Textos.GetString(nameof(TipoDocumentoDeOtroAmbito))!;
    public static string CriticoNoValido => Textos.GetString(nameof(CriticoNoValido))!;
    public static string ClienteConOtroCif(string razonSocial) =>
        string.Format(CultureInfo.CurrentCulture, Textos.GetString(nameof(ClienteConOtroCif))!, razonSocial);
    public static string EmpresaConOtroCif(string razonSocial) =>
        string.Format(CultureInfo.CurrentCulture, Textos.GetString(nameof(EmpresaConOtroCif))!, razonSocial);
    public static string EmpresaDeFilaClienteSinImportar(string razonSocial) =>
        string.Format(CultureInfo.CurrentCulture, Textos.GetString(nameof(EmpresaDeFilaClienteSinImportar))!, razonSocial);

    /// <summary>No es una omisión: el resto de la fila se aplica. Las Relaciones con estos Clientes no se cierran.</summary>
    public static string RelacionConOperacionViva(IEnumerable<string> clientes) =>
        string.Format(CultureInfo.CurrentCulture, Textos.GetString(nameof(RelacionConOperacionViva))!,
            string.Join(", ", clientes.Order(StringComparer.CurrentCultureIgnoreCase).Select(c => $"«{c}»")));

    public const string HojaDocumentos = "Documentos";
    public const string HojaClientes = "Clientes";

    public const string TrabajadorNoExiste =
        "No existe ningún trabajador con este DNI. Da de alta al trabajador antes de importar sus documentos.";
    public const string TipoDocumentoNoExiste = "No existe este tipo de documento en el catálogo del sistema.";
    public const string PrefijoFechaEmisionFutura = "La fecha de emisión (";
    public const string FilaDuplicadaEnElArchivo = "Fila duplicada dentro del propio archivo.";

    public const string ClienteNoExiste =
        "Este Cliente no existe todavía. Ahora requiere una identificación fiscal (CIF, DNI o NIE), que esta plantilla no recoge — créalo manualmente en Clientes.";
    public const string PrefijoCentroNoExiste = "Este centro no existe todavía";
    public const string CentroNoExiste =
        PrefijoCentroNoExiste + ". Ahora requiere una Empresa asociada, que esta plantilla no recoge — créalo manualmente en Centros.";
}
