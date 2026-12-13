using CaeManager.Infrastructure.Persistence.Migraciones;
using FluentAssertions;
using Npgsql;

namespace CaeManager.Web.Tests;

public class ConexionMigracionesEfTests
{
    [Fact]
    public void Limita_los_cerrojos_sin_pool_y_conserva_el_resto_de_la_conexion()
    {
        const string cadena = "Host=datos;Port=5433;Database=pruebas;Username=migrador;Pooling=true;" +
            "Command Timeout=47;SSL Mode=Require;Application Name=arranque";

        var conexion = new NpgsqlConnectionStringBuilder(ConexionMigracionesEf.PrepararCadena(cadena, null));

        conexion.Options.Should().Be("-c lock_timeout=2s");
        conexion.Pooling.Should().BeFalse();
        conexion.Host.Should().Be("datos");
        conexion.Port.Should().Be(5433);
        conexion.Database.Should().Be("pruebas");
        conexion.Username.Should().Be("migrador");
        conexion.CommandTimeout.Should().Be(47);
        conexion.SslMode.Should().Be(SslMode.Require);
        conexion.ApplicationName.Should().Be("arranque");
    }

    [Theory]
    [InlineData(null, "-c statement_timeout=45s")]
    [InlineData("-c search_path=public -c lock_timeout=9s", "-c search_path=public -c lock_timeout=9s")]
    public void Anade_el_limite_tras_Options_o_en_su_ausencia_tras_PGOPTIONS(string? opciones, string esperadas)
    {
        var origen = new NpgsqlConnectionStringBuilder { Host = "datos", Options = opciones };
        var cadena = ConexionMigracionesEf.PrepararCadena(origen.ConnectionString, "-c statement_timeout=45s");

        new NpgsqlConnectionStringBuilder(cadena).Options.Should().Be($"{esperadas} -c lock_timeout=2s");
    }

    [Fact]
    public void Rechaza_multiplexing_sin_mostrar_la_cadena()
    {
        var preparar = () => ConexionMigracionesEf.PrepararCadena("Host=datos;Multiplexing=true", null);

        preparar.Should().Throw<InvalidOperationException>().WithMessage("*Desactiva Multiplexing*")
            .Which.Message.Should().NotContain("datos");
    }
}
