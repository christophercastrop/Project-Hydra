using System.Text;
using Amazon.KeyManagementService;
using Amazon.KeyManagementService.Model;
using CaeManager.Infrastructure.DataProtection;
using CaeManager.Web.Tests.Email;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CaeManager.Web.Tests.DataProtection;

public class VerificacionKmsHostedServiceTests
{
    [Theory]
    [InlineData(true, false, LogLevel.Error, "Data Protection: KMS está activado pero la clave configurada no responde.",
        "CodigoError=DataProtection.Kms.VerificacionFallida")]
    [InlineData(false, true, LogLevel.Error, "Data Protection: KMS respondió pero el texto descifrado no coincide con el original.",
        "CodigoError=DataProtection.Kms.TestigoDistinto")]
    [InlineData(false, false, LogLevel.Information, "Data Protection: cifrado con AWS KMS operativo (región eu-south-2).",
        "Region=eu-south-2")]
    public async Task La_verificacion_registra_el_resultado_sin_el_identificador_ni_el_material_de_la_clave(
        bool falla, bool testigoDistinto, LogLevel nivel, string textoFijo, string correlacion)
    {
        const string direccionPersonal = "persona@ejemplo.test";
        const string idClave = "arn:aws:kms:eu-south-2:000000000000:key/00000000-0000-0000-0000-000000000001";
        const string testigo = "verificacion-kms-caemanager";
        const string textoDistinto = "texto-descifrado-distinto";
        const string cifrado = "texto-cifrado-de-prueba";
        var registro = new RegistroQueCapturaTodo<VerificacionKmsHostedService>();
        var kms = DataProtectionAwsSinInterbloqueoTests.DobleAws<IAmazonKeyManagementService>.Crear(
            (metodo, _) => metodo.Name switch
            {
                nameof(IAmazonKeyManagementService.EncryptAsync) => falla
                    ? Task.FromException<EncryptResponse>(new IOException($"{direccionPersonal} no pudo usar {idClave}."))
                    : Task.FromResult(new EncryptResponse { CiphertextBlob = new MemoryStream(Encoding.UTF8.GetBytes(cifrado)) }),
                nameof(IAmazonKeyManagementService.DecryptAsync) => Task.FromResult(new DecryptResponse
                {
                    Plaintext = new MemoryStream(Encoding.UTF8.GetBytes(testigoDistinto ? textoDistinto : testigo)),
                }),
                _ => throw new NotSupportedException(metodo.Name),
            });
        var opciones = Options.Create(new DataProtectionKmsOptions { KeyId = idClave, Region = "eu-south-2" });

        await new VerificacionKmsHostedService(kms, opciones, registro).StartAsync(CancellationToken.None);

        registro.DebeEstarLimpioDeDatosPersonales(direccionPersonal, idClave, testigo, textoDistinto, cifrado);
        var entrada = registro.Entradas.Should().ContainSingle(e => e.Nivel == nivel).Which;
        entrada.Contenido.Should().Contain(textoFijo).And.Contain(correlacion);
        if (falla)
            entrada.Contenido.Should().Contain("Diagnostico=IOException");
    }
}
