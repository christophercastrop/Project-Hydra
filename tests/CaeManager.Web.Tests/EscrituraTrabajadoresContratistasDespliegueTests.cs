using CaeManager.Application.Inbound.TrabajadoresContratistas;
using CaeManager.Web.Features.Inbound.TenantTec.Servicios;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Internal;

namespace CaeManager.Web.Tests;

/// <summary>
/// La escritura de Trabajadores por el Cliente empresarial con el registro de servicios real: cerrada si falta la clave y
/// cerrada en producción aunque la clave diga que sí.
/// </summary>
[Collection(nameof(VariablesDelProceso))]
public class EscrituraTrabajadoresContratistasDespliegueTests
{
    private const string Opcion = "Inbound__TrabajadoresContratistas__EscrituraHabilitada";

    [Theory]
    [InlineData("true", "staging", null, true)]
    [InlineData(null, "staging", null, false)]
    [InlineData("false", "staging", null, false)]
    [InlineData("true", "produccion", null, false)]
    [InlineData("true", null, null, false)]
    [InlineData("true", "staging", "produccion", false)]
    [InlineData("true", "produccion", "staging", false)]
    public void Solo_abre_en_staging_y_con_la_clave_puesta(string? opcion, string? una, string? otra, bool disponible)
    {
        Dictionary<string, string?> variables = new() { [Opcion] = opcion, ["Despliegue__Identificador"] = una, ["Despliegue:Identificador"] = otra };
        var antes = variables.Keys.ToDictionary(k => k, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var (clave, valor) in variables)
                Environment.SetEnvironmentVariable(clave, valor);
            var servicios = new ServiceCollection();
            servicios.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddEnvironmentVariables().Build());
            servicios.AddSingleton<IHostEnvironment>(new HostingEnvironment { EnvironmentName = "Production" });
            servicios.AddInboundTenantTec();
            using var proveedor = servicios.BuildServiceProvider();

            proveedor.GetRequiredService<DisponibilidadEscrituraTrabajadoresContratistas>().Disponible.Should().Be(disponible);
        }
        finally
        {
            foreach (var (clave, valor) in antes)
                Environment.SetEnvironmentVariable(clave, valor);
        }
    }
}
