using System.Net;
using CaeManager.Application.Seguridad.InicioSesion;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Seguridad;
using CaeManager.Web.Tests.Email;
using FluentAssertions;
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
    public void La_base_de_geolocalizacion_bloqueada_registra_el_codigo_sin_ruta_ni_IP()
    {
        var ruta = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}-{Correo}.mmdb");
        try
        {
            using var fichero = new FileStream(ruta, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            fichero.WriteByte(0);
            fichero.Flush();
            Action abrirBase = () => { using var lector = new MaxMind.Db.Reader(ruta); };
            abrirBase.Should().Throw<IOException>().WithMessage($"*{Correo}*");
            var registro = new RegistroQueCapturaTodo<GeolocalizadorIpDbIp>();
            using var geolocalizador = new GeolocalizadorIpDbIp(
                Options.Create(new OpcionesInicioSesionSeguro { RutaBaseGeolocalizacion = ruta }), registro);

            var ubicacion = geolocalizador.Ubicar(IPAddress.Parse(Ip));

            ubicacion.Should().BeNull();
            registro.DebeEstarLimpioDeDatosPersonales(Correo, Ip, ruta);
            registro.Entradas.Should().ContainSingle(entrada => entrada.Nivel == LogLevel.Error).Which.Contenido.Should()
                .Contain("No se pudo abrir la base de geolocalización; el país queda como desconocido.")
                .And.Contain("CodigoError=GeolocalizacionIp.AperturaFallida").And.Contain("Diagnostico=IOException");
        }
        finally
        {
            File.Delete(ruta);
        }
    }

    [Fact]
    public async Task Un_fallo_al_evaluar_el_bloqueo_por_pais_registra_solo_el_Tenant_propietario_y_el_diagnostico()
    {
        var usuarioId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        var peticion = new DefaultHttpContext();
        peticion.Connection.RemoteIpAddress = IPAddress.Parse(Ip);
        using var servicios = new ServiceCollection()
            .AddScoped<CaeManagerDbContext>(_ => throw new IOException($"No se pudo evaluar a {Correo} ({Ip})"))
            .BuildServiceProvider();
        var registro = new RegistroQueCapturaTodo<VigilanciaInicioSesionService>();
        var vigilancia = new VigilanciaInicioSesionService(new HttpContextAccessor { HttpContext = peticion },
            servicios.GetRequiredService<IServiceScopeFactory>(), null!, null!, null!, null!, registro, null!, null!, null!);

        var permite = await vigilancia.PermiteOrigenAsync(usuarioId, tenantId);

        permite.Should().BeTrue();
        registro.DebeEstarLimpioDeDatosPersonales(Correo, Ip, usuarioId.ToString());
        registro.Entradas.Should().ContainSingle(entrada => entrada.Nivel == LogLevel.Error).Which.Contenido.Should()
            .Contain($"No se pudo evaluar el bloqueo por país del Tenant propietario {tenantId}; se permite la entrada.")
            .And.Contain($"TenantId={tenantId}").And.Contain("Diagnostico=IOException");
    }
}
