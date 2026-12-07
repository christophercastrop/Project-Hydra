using System.Net;
using System.Text;
using CaeManager.Application.Seguridad.InicioSesion;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Seguridad;
using CaeManager.Web.Tests.Email;
using FluentAssertions;
using MaxMind.Db;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CaeManager.Web.Tests.Observabilidad;

public class InicioSesionRegistroSinDatosPersonalesTests
{
    private const string Correo = "persona@ejemplo.test";
    private const string Ip = "203.0.113.7";

    [Fact]
    public void El_fallo_de_apertura_registra_la_ruta_configurada_sin_la_excepcion_ni_su_mensaje()
    {
        var ruta = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.mmdb");
        try
        {
            EscribirBaseGeolocalizacion(ruta, descripcionDuplicada: true);
            Action abrirBase = () => { using var lector = new Reader(ruta); };
            var fallo = abrirBase.Should().Throw<ArgumentException>().Which;
            fallo.Message.Should().Contain(Correo);
            var registro = new RegistroQueCapturaTodo<GeolocalizadorIpDbIp>();
            using var geolocalizador = new GeolocalizadorIpDbIp(
                Options.Create(new OpcionesInicioSesionSeguro { RutaBaseGeolocalizacion = ruta }), registro);

            var ubicacion = geolocalizador.Ubicar(IPAddress.Parse(Ip));

            ubicacion.Should().BeNull();
            registro.DebeEstarLimpioDeDatosPersonales(Correo, Ip, fallo.Message);
            registro.Entradas.Should().ContainSingle(entrada => entrada.Nivel == LogLevel.Error).Which.Contenido.Should()
                .Contain($"Ruta={ruta}").And.Contain("CodigoError=GeolocalizacionIp.AperturaFallida")
                .And.Contain($"Diagnostico={nameof(ArgumentException)}");
        }
        finally
        {
            File.Delete(ruta);
        }
    }

    [Fact]
    public void El_fallo_de_lectura_registra_el_codigo_sin_la_excepcion_ni_su_mensaje()
    {
        var ruta = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.mmdb");
        try
        {
            EscribirBaseGeolocalizacion(ruta);
            var ip = IPAddress.Parse(Ip);
            using var lector = new Reader(ruta);
            Action leer = () => lector.Find<Dictionary<string, object>>(ip);
            var fallo = leer.Should().Throw<InvalidDatabaseException>().Which;
            var registro = new RegistroQueCapturaTodo<GeolocalizadorIpDbIp>();
            using var geolocalizador = new GeolocalizadorIpDbIp(
                Options.Create(new OpcionesInicioSesionSeguro { RutaBaseGeolocalizacion = ruta }), registro);

            var ubicacionCorrecta = geolocalizador.Ubicar(IPAddress.Parse("93.184.216.34"));
            ubicacionCorrecta.Should().Be(new UbicacionIp("ES", null, null, null));
            geolocalizador.Ubicar(ip).Should().BeNull();

            registro.DebeEstarLimpioDeDatosPersonales(Ip, fallo.Message);
            registro.Entradas.Should().ContainSingle(entrada => entrada.Nivel == LogLevel.Warning).Which.Contenido.Should()
                .Contain("CodigoError=GeolocalizacionIp.LecturaFallida")
                .And.Contain($"Diagnostico={nameof(InvalidDatabaseException)}");
        }
        finally
        {
            File.Delete(ruta);
        }
    }

    [Fact]
    public async Task Un_fallo_al_evaluar_el_bloqueo_por_pais_registra_el_UsuarioId_y_el_diagnostico()
    {
        var usuarioId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        var peticion = new DefaultHttpContext();
        peticion.Connection.RemoteIpAddress = IPAddress.Parse(Ip);
        var mensaje = $"No se pudo evaluar a {Correo} ({Ip})";
        using var servicios = new ServiceCollection()
            .AddScoped<CaeManagerDbContext>(_ => throw new IOException(mensaje))
            .BuildServiceProvider();
        var registro = new RegistroQueCapturaTodo<VigilanciaInicioSesionService>();
        var vigilancia = new VigilanciaInicioSesionService(new HttpContextAccessor { HttpContext = peticion },
            servicios.GetRequiredService<IServiceScopeFactory>(), null!, null!, null!, null!, registro, null!, null!, null!);

        var permite = await vigilancia.PermiteOrigenAsync(usuarioId, tenantId);

        permite.Should().BeTrue();
        registro.DebeEstarLimpioDeDatosPersonales(Correo, Ip, mensaje);
        registro.Entradas.Should().ContainSingle(entrada => entrada.Nivel == LogLevel.Error).Which.Contenido.Should()
            .Contain($"UsuarioId={usuarioId}").And.Contain("Diagnostico=IOException");
    }

    private static void EscribirBaseGeolocalizacion(string ruta, bool descripcionDuplicada = false)
    {
        using var fichero = new BinaryWriter(File.Create(ruta));
        // Un nodo IPv4 de 24 bits. La rama izquierda apunta al dato y la derecha queda fuera del fichero.
        fichero.Write(new byte[] { 0, 0, 17, 0, 0, 255 });
        fichero.Write(new byte[16]); // Separador entre el árbol de búsqueda y los datos.
        fichero.Write((byte)0xE1); // Mapa con una entrada.
        EscribirTexto("country");
        fichero.Write((byte)0xE1);
        EscribirTexto("iso_code");
        EscribirTexto("ES");

        fichero.Write(new byte[] { 0xAB, 0xCD, 0xEF });
        fichero.Write("MaxMind.com"u8);
        fichero.Write((byte)(descripcionDuplicada ? 0xE5 : 0xE4));
        EscribirTexto("node_count");
        fichero.Write(new byte[] { 0xC1, 1 }); // UInt32 de un byte.
        EscribirTexto("record_size");
        fichero.Write(new byte[] { 0xA1, 24 }); // UInt16 de un byte.
        EscribirTexto("ip_version");
        fichero.Write(new byte[] { 0xA1, 4 });
        EscribirTexto("database_type");
        EscribirTexto("Prueba");
        if (descripcionDuplicada)
        {
            // Una clave duplicada en la descripción provoca un mensaje que contiene el correo.
            EscribirTexto("description");
            fichero.Write((byte)0xE2);
            EscribirTexto(Correo);
            EscribirTexto("Primera");
            EscribirTexto(Correo);
            EscribirTexto("Segunda");
        }

        void EscribirTexto(string texto)
        {
            var bytes = Encoding.UTF8.GetBytes(texto);
            fichero.Write((byte)(0x40 | bytes.Length)); // Cadena UTF-8 corta.
            fichero.Write(bytes);
        }
    }
}
