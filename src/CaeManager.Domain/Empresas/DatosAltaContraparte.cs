namespace CaeManager.Domain.Empresas;

/// <summary>Actividad y prevención obligatorias al dar de alta la Empresa contratista o el Cliente empresarial.</summary>
public static class DatosAltaContraparte
{
    public const string SinSpa = "No tiene SPA";
    public const string ErrorCnae = "Indica una actividad válida de la CNAE (por ejemplo, 43.21).";
    public static readonly string ErrorPrevencion =
        $"Indica la Organización SPA o «{SinSpa}» (hasta {Empresa.LongitudMaximaCampoFicha} caracteres).";

    public static bool ActividadValida(string? codigo) =>
        codigo is not null && CatalogoCnae.Clases.ContainsKey(codigo);

    public static bool PrevencionValida(string? nombre) =>
        !string.IsNullOrWhiteSpace(nombre) && nombre.Length <= Empresa.LongitudMaximaCampoFicha;

    public static string? ErrorDeAlta(string? cnae, string? organizacionSpa)
    {
        if (!ActividadValida(cnae))
            return PrevencionValida(organizacionSpa) ? ErrorCnae : $"{ErrorCnae} {ErrorPrevencion}";
        return PrevencionValida(organizacionSpa) ? null : ErrorPrevencion;
    }
}
