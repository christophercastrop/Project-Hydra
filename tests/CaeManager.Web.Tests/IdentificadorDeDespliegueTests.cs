using System.Collections;
using CaeManager.Application.Inbound.AccesoFisico.Comprobar;
using CaeManager.Application.Inbound.ConsentimientoLectura;
using CaeManager.Web.Features.Inbound.AccesoFisico;
using CaeManager.Web.Features.Inbound.TenantTec.Servicios;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Internal;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>Cambia variables del proceso: no corre a la vez que ninguna otra prueba.</summary>
[CollectionDefinition(nameof(VariablesDelProceso), DisableParallelization = true)]
public class VariablesDelProceso;

/// <summary>
/// La autorización única con la configuración efectiva: dos variables que equivalen a la misma clave y no dicen lo mismo la
/// dejan cerrada, gane la que gane.
/// </summary>
[Collection(nameof(VariablesDelProceso))]
public class IdentificadorDeDespliegueTests
{
    private const string Opcion = "Inbound__AutorizacionUnica__Habilitada";

    [Theory]
    [InlineData("Production", "staging", null, true)]
    [InlineData("Production", "staging", "staging", true)]
    [InlineData("Production", "produccion", "staging", false)]
    [InlineData("Production", "staging", "produccion", false)]
    [InlineData("Production", "staging", "", false)]
    [InlineData("Production", "produccion", null, false)]
    [InlineData("Production", null, null, false)]
    [InlineData("Development", "produccion", "staging", false)]
    [InlineData("Development", "otro", "staging", false)]
    public void Con_el_entorno_real_del_proceso_solo_abre_si_todas_dicen_staging(string entorno, string? una, string? otra, bool disponible)
    {
        // «__» y «:» son dos nombres distintos para el sistema y la misma clave para la configuración, también en Windows.
        Dictionary<string, string?> variables = new() { [Opcion] = "true", ["Despliegue__Identificador"] = una, ["Despliegue:Identificador"] = otra };
        var antes = variables.Keys.ToDictionary(k => k, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var (clave, valor) in variables)
                Environment.SetEnvironmentVariable(clave, valor);
            var configuracion = new ConfigurationBuilder().AddEnvironmentVariables().Build();
            var servicios = new ServiceCollection();
            servicios.AddSingleton<IConfiguration>(configuracion);
            servicios.AddSingleton<IHostEnvironment>(new HostingEnvironment { EnvironmentName = entorno });
            servicios.AddInboundTenantTec();
            using var proveedor = servicios.BuildServiceProvider();

            proveedor.GetRequiredService<DisponibilidadAutorizacionUnica>().Disponible.Should().Be(disponible);
        }
        finally
        {
            foreach (var (clave, valor) in antes)
                Environment.SetEnvironmentVariable(clave, valor);
        }
    }

    // El rótulo del reconocimiento médico en portería: su propia opción, con el mismo identificador de despliegue.
    [Theory]
    [InlineData("Production", "true", "staging", null, true)]
    [InlineData("Production", "true", "staging", "staging", true)]
    [InlineData("Development", "true", null, null, true)]
    [InlineData("Production", "true", "produccion", null, false)]
    [InlineData("Production", "true", "produccion", "staging", false)]
    [InlineData("Production", "true", "staging", "produccion", false)]
    [InlineData("Production", "true", "staging", "", false)]
    [InlineData("Production", "true", null, null, false)]
    [InlineData("Development", "true", "produccion", null, false)]
    [InlineData("Development", "true", "otro", "staging", false)]
    [InlineData("Production", null, "staging", null, false)]
    [InlineData("Development", "false", null, null, false)]
    public void La_porteria_solo_nombra_el_reconocimiento_medico_donde_esta_encendido(
        string entorno, string? opcion, string? una, string? otra, bool disponible)
    {
        // Con la otra opción encendida: no sirve para esta.
        Dictionary<string, string?> variables = new()
        {
            [Opcion] = "true",
            ["Inbound__PorteriaReconocimientoMedico__Habilitada"] = opcion,
            ["Despliegue__Identificador"] = una,
            ["Despliegue:Identificador"] = otra
        };
        var antes = variables.Keys.ToDictionary(k => k, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var (clave, valor) in variables)
                Environment.SetEnvironmentVariable(clave, valor);
            var servicios = new ServiceCollection();
            servicios.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddEnvironmentVariables().Build());
            servicios.AddSingleton<IHostEnvironment>(new HostingEnvironment { EnvironmentName = entorno });
            servicios.AddInboundPorteria();
            using var proveedor = servicios.BuildServiceProvider();

            proveedor.GetRequiredService<DisponibilidadReconocimientoMedicoEnPorteria>().Disponible.Should().Be(disponible);
        }
        finally
        {
            foreach (var (clave, valor) in antes)
                Environment.SetEnvironmentVariable(clave, valor);
        }
    }

    [Theory]
    [InlineData("DESPLIEGUE__IDENTIFICADOR")]
    [InlineData("ASPNETCORE_Despliegue__Identificador")]
    [InlineData("DOTNET_DESPLIEGUE__IDENTIFICADOR")]
    public void Como_en_Linux_la_que_solo_cambia_en_mayusculas_o_prefijo_tambien_cuenta(string otra)
    {
        // La configuración ya se quedó con «staging»; la otra variable solo se ve en el entorno.
        var configuracion = Con("staging");
        var variables = new Hashtable { ["Despliegue__Identificador"] = "staging", [otra] = "produccion" };
        IdentificadorDeDespliegue.Leer(configuracion, variables).Should().Be("produccion");

        variables[otra] = "staging";
        IdentificadorDeDespliegue.Leer(configuracion, variables).Should().Be("staging");
    }

    [Fact]
    public void Dos_origenes_de_configuracion_que_no_coinciden_tambien_cierran()
    {
        var configuracion = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Despliegue:Identificador"] = "produccion" })
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Despliegue:Identificador"] = "staging" }).Build();
        configuracion["Despliegue:Identificador"].Should().Be("staging", "control: el último origen gana");

        IdentificadorDeDespliegue.Leer(configuracion, new Hashtable()).Should().Be("produccion");
        IdentificadorDeDespliegue.Leer(Con(null), new Hashtable()).Should().BeNull();
    }

    private static IConfiguration Con(string? valor) => new ConfigurationBuilder()
        .AddInMemoryCollection(valor is null ? [] : new Dictionary<string, string?> { ["Despliegue:Identificador"] = valor }).Build();
}
