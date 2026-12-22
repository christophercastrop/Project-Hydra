using CaeManager.Application.Centros;
using CaeManager.Application.Centros.Commands.CrearCanalGestion;
using CaeManager.Application.Centros.Commands.EditarCanalGestion;
using CaeManager.Application.Centros.Queries.ObtenerCanalesGestionDeCentro;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Domain.Centros;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Centros;

/// <summary>Una dirección de plataforma no lleva usuario ni contraseña: ni se guardan así ni salen así en la lectura.</summary>
public class CredencialesEnUrlTests
{
    private const string ConCredenciales = "https://marta:s3creto@plataforma.test/acceso?centro=1";
    private const string Limpia = "https://plataforma.test/acceso?centro=1";

    [Theory]
    [InlineData(ConCredenciales, Limpia)]
    [InlineData("HTTP://marta@plataforma.test", "HTTP://plataforma.test")]
    [InlineData("marta:s3creto@plataforma.test/acceso", "plataforma.test/acceso")]
    [InlineData("https://marta@empresa.test:s3creto@plataforma.test/x", "https://plataforma.test/x")]
    [InlineData("https://marta:cla#ve@plataforma.test/x", "https://plataforma.test/x")]
    [InlineData("//marta:s3creto@plataforma.test", "//plataforma.test")]
    [InlineData("https:\\\\marta:s3creto@plataforma.test", "https:\\\\plataforma.test")]
    public void Quita_la_parte_de_usuario(string url, string esperada)
    {
        CredencialesEnUrl.Quitar(url).Should().Be(esperada);
        CredencialesEnUrl.Contiene(url).Should().BeTrue();
    }

    [Theory]
    [InlineData(Limpia)]
    [InlineData("https://plataforma.test/correo/marta@empresa.test")]
    [InlineData("https://plataforma.test:8443/x?email=marta@empresa.test")]
    [InlineData("plataforma.test")]
    [InlineData(null)]
    public void Sin_parte_de_usuario_no_cambia_nada(string? url)
    {
        CredencialesEnUrl.Quitar(url).Should().Be(url);
        CredencialesEnUrl.Contiene(url).Should().BeFalse();
    }

    [Fact]
    public async Task La_lectura_de_canales_no_devuelve_la_parte_de_usuario()
    {
        var centros = new CentrosQueryContextFalso();
        var centro = new Centro(Guid.NewGuid(), Guid.NewGuid(), "Planta norte");
        centros.ListaCentros.Add(centro);
        centros.ListaCanalesGestionDocumental.Add(
            CanalGestionDocumental.DePlataforma(centro.Id, "Acceso", Guid.NewGuid(), ConCredenciales, null, null));
        var handler = new ObtenerCanalesGestionDeCentroQueryHandler(
            centros, new ProveedoresPlataformaCaeQueryContextFalso(), new AlcanceDatosServiceFalso(tieneAccesoTotal: true));

        var canales = await handler.Handle(new(centro.Id), CancellationToken.None);

        canales.Should().ContainSingle().Which.UrlAcceso.Should().Be(Limpia);
    }

    [Theory]
    [InlineData(ConCredenciales, true)]
    [InlineData(Limpia, false)]
    public void Crear_y_editar_un_canal_rechazan_la_direccion_con_credenciales(string url, bool rechazada)
    {
        var alta = new CrearCanalGestionCommandValidator().Validate(new CrearCanalGestionCommand(
            Guid.NewGuid(), TipoCanalGestion.Plataforma, "Acceso", Guid.NewGuid(), url, null, null, null, null, null));
        var edicion = new EditarCanalGestionCommandValidator().Validate(new EditarCanalGestionCommand(
            Guid.NewGuid(), "Acceso", Guid.NewGuid(), url, null, null, null));

        alta.Errors.Any(e => e.PropertyName == "UrlAcceso").Should().Be(rechazada);
        edicion.Errors.Any(e => e.PropertyName == "UrlAcceso").Should().Be(rechazada);
    }
}
