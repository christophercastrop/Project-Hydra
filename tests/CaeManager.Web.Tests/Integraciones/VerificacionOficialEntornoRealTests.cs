using System.Security.Cryptography.X509Certificates;
using CaeManager.Infrastructure.Integraciones.VerificacionOficial;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Desenlace = CaeManager.Infrastructure.Integraciones.VerificacionOficial.DesenlaceVerificacionOficial;

namespace CaeManager.Web.Tests.Integraciones;

/// <summary>
/// Una llamada real por organismo, a su entorno de PRUEBAS y con los datos ficticios de su guía. Necesita un certificado
/// digital que se aporta a mano en variables de entorno; sin él se omiten, y entonces nada demuestra que los servicios
/// acepten lo que se les envía (en la TGSS, la firma con SHA-256).
/// </summary>
public class VerificacionOficialEntornoRealTests
{
    /// <summary>
    /// Ruta del fichero <c>archivo_ok.pdf</c>. El manual lo anuncia, pero el PDF publicado solo trae su icono: hay que pedirlo
    /// al buzón de contacto del propio manual. Con un PDF ficticio cualquiera contestó <c>KO</c> el 2026-12-19.
    /// </summary>
    private const string VariableArchivoOk = "VERIFICACION_OFICIAL_TGSS_ARCHIVO_OK";

    [FactSiHayCertificadoDePruebas(VariableArchivoOk)]
    public async Task La_TGSS_de_pruebas_reconoce_el_fichero_archivo_ok_de_su_manual()
    {
        using var certificado = FactSiHayCertificadoDePruebasAttribute.Cargar();
        using var verificador = new VerificadorCeaTgss(certificado, NullLogger<VerificadorCeaTgss>.Instance);
        var pdf = await File.ReadAllBytesAsync(Environment.GetEnvironmentVariable(VariableArchivoOk)!);

        var resultado = await verificador.VerificarAsync(pdf, "Z4MTG-WWAQQ-M4B5X-KOE2O-5YOTG-YQTOL", "29/10/2025", CancellationToken.None);

        resultado.Desenlace.Should().Be(Desenlace.Coincide, "el organismo contestó {0}", resultado.ToString());
    }

    [FactSiHayCertificadoDePruebas]
    public async Task La_AEAT_de_pruebas_devuelve_el_documento_del_CSV_de_su_guia()
    {
        var tipo = Enum.Parse<TipoCertificadoAeat>(
            Environment.GetEnvironmentVariable(FactSiHayCertificadoDePruebasAttribute.VariableTipo) ?? nameof(TipoCertificadoAeat.Personal));
        using var certificado = FactSiHayCertificadoDePruebasAttribute.Cargar();
        using var cotejador = new CotejadorCsvAeat(certificado, tipo, NullLogger<CotejadorCsvAeat>.Instance);

        var resultado = await cotejador.CotejarAsync("8SAXDBA76DD26B9J", CancellationToken.None);

        resultado.Desenlace.Should().Be(Desenlace.Encontrado, "el organismo contestó {0}", resultado.ToString());
    }
}

/// <summary>
/// <see cref="FactAttribute"/> que se salta a sí mismo, declarándolo, si faltan las variables de entorno del certificado (y
/// las que añada la prueba). Mismo patrón que <c>TheorySiHayClaveIaAttribute</c>.
/// </summary>
public sealed class FactSiHayCertificadoDePruebasAttribute : FactAttribute
{
    public const string VariableRuta = "VERIFICACION_OFICIAL_CERT_RUTA";
    public const string VariableClave = "VERIFICACION_OFICIAL_CERT_CLAVE";

    /// <summary>Opcional: <c>Personal</c> (por defecto) o <c>Sello</c>.</summary>
    public const string VariableTipo = "VERIFICACION_OFICIAL_CERT_TIPO";

    public FactSiHayCertificadoDePruebasAttribute(params string[] otrasVariables)
    {
        var faltan = otrasVariables.Prepend(VariableClave).Prepend(VariableRuta)
            .Where(v => string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(v)))
            .ToArray();

        if (faltan.Length > 0)
        {
            Skip = $"Requiere un certificado digital en un .pfx y las variables de entorno {string.Join(", ", faltan)}, no configuradas. " +
                   "Ningún workflow las aporta: se ejecuta a mano. Un verde con este aviso NO es cobertura del servicio real.";
        }
    }

    internal static X509Certificate2 Cargar() => X509CertificateLoader.LoadPkcs12FromFile(
        Environment.GetEnvironmentVariable(VariableRuta)!, Environment.GetEnvironmentVariable(VariableClave));
}
