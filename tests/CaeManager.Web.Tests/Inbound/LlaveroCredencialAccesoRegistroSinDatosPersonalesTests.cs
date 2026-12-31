using System.Security.Cryptography;
using CaeManager.Infrastructure.Inbound;
using CaeManager.Web.Tests.Email;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace CaeManager.Web.Tests.Inbound;

public class LlaveroCredencialAccesoRegistroSinDatosPersonalesTests
{
    private const string CorreoPersonal = "persona@ejemplo.test";

    [Fact]
    public void La_intencion_identifica_cada_rotacion_sin_duplicarse_en_un_reintento()
    {
        var directorio = Directory.CreateTempSubdirectory("llavero-prueba-");
        try
        {
            var registro = new RegistroQueCapturaTodo<LlaveroCredencialAcceso>();
            var llavero = new LlaveroCredencialAcceso(Path.Combine(directorio.FullName, "prueba.json"),
                new EphemeralDataProtectionProvider(), registro);
            var ordinaria = LlaveroCredencialAcceso.NuevoKid();
            var emergencia = LlaveroCredencialAcceso.NuevoKid();
            llavero.Rotar(new DateOnly(2026, 12, 30), ordinaria);
            llavero.RotarDeEmergencia(emergencia, new(ordinaria));
            llavero.RotarDeEmergencia(emergencia, new(ordinaria));

            var intentos = registro.Entradas.Where(e => e.Nivel == LogLevel.Information).Select(e => e.Contenido).ToList();
            intentos.Should().HaveCount(2);
            intentos[0].Should().Contain($"Kid={ordinaria}");
            intentos[1].Should().Contain($"Kid={emergencia}");
        }
        finally
        {
            directorio.Delete(recursive: true);
        }
    }

    [Fact]
    public void Un_llavero_ilegible_deniega_la_verificacion_y_registra_solo_el_diagnostico()
    {
        var directorio = Directory.CreateTempSubdirectory("llavero-prueba-");
        const string nombreFichero = "llavero-de-prueba.json";
        const string integridadSintetica = "AA==";
        var ruta = Path.Combine(directorio.FullName, nombreFichero);
        try
        {
            File.WriteAllText(ruta, """{"Version":1,"Claves":[],"Integridad":"AA=="}""");
            var registro = new RegistroQueCapturaTodo<LlaveroCredencialAcceso>();
            var llavero = new LlaveroCredencialAcceso(ruta, new ProtectorQueFalla(), registro);

            Action verificar = () => llavero.Vigentes(new DateOnly(2026, 12, 7));
            verificar.Should().Throw<InvalidOperationException>().WithInnerException<CryptographicException>();

            registro.DebeEstarLimpioDeDatosPersonales(CorreoPersonal, nombreFichero, integridadSintetica);
            registro.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Error).Which.Contenido.Should()
                .Contain("El llavero de credenciales de acceso no se puede leer: toda verificación se deniega y no se firma hasta repararlo.")
                .And.Contain("Diagnostico=CryptographicException");
        }
        finally
        {
            File.Delete(ruta);
            directorio.Delete();
        }
    }

    private sealed class ProtectorQueFalla : IDataProtectionProvider, IDataProtector
    {
        public IDataProtector CreateProtector(string purpose) => this;
        public byte[] Protect(byte[] plaintext) => throw new NotSupportedException();
        public byte[] Unprotect(byte[] protectedData) => throw new CryptographicException(CorreoPersonal);
    }
}
