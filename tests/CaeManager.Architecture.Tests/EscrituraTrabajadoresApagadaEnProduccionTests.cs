using CaeManager.Application.Inbound.ConsentimientoLectura;
using CaeManager.Application.Inbound.TrabajadoresContratistas;
using FluentAssertions;
using Xunit;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// El alta y la corrección de Trabajadores por el Tenant TCE están apagadas en producción hasta que el DPD revise el texto de la
/// autorización. Ningún fichero de despliegue lleva la opción, y el de producción se identifica como tal, así que la app sigue
/// cerrada aunque alguien copie la opción a su fichero de entorno.
/// </summary>
public class EscrituraTrabajadoresApagadaEnProduccionTests
{
    private const string Identificador = "Despliegue__Identificador:";

    [Fact]
    public void Ningun_fichero_de_despliegue_enciende_la_escritura()
    {
        var ficheros = Directory.GetFiles(Path.Combine(Raiz(), "deploy"), "*", SearchOption.AllDirectories);
        ficheros.Select(Path.GetFileName).Should().Contain(["docker-compose.staging.yml", "docker-compose.produccion.yml", ".env.example"],
            "control: el barrido ve los Compose y las plantillas");

        ficheros.Where(f => File.ReadAllText(f).Contains("TrabajadoresContratistas", StringComparison.OrdinalIgnoreCase)).Should().BeEmpty();
    }

    [Fact]
    public void Con_el_identificador_del_Compose_de_produccion_la_opcion_no_la_enciende()
    {
        var despliegue = File.ReadAllLines(Path.Combine(Raiz(), "deploy", "local", "docker-compose.produccion.yml"))
            .Select(l => l.Trim()).Where(l => l.StartsWith(Identificador, StringComparison.Ordinal))
            .Should().ContainSingle().Subject[Identificador.Length..].Trim().Trim('"');
        DisponibilidadAutorizacionUnica.ClaveDespliegue.Replace(":", "__").Should().Be(Identificador.TrimEnd(':'));

        new DisponibilidadEscrituraTrabajadoresContratistas("Production", () => "true", () => despliegue).Disponible.Should().BeFalse();
        new DisponibilidadEscrituraTrabajadoresContratistas("Production", () => "true", () => "staging").Disponible.Should().BeTrue(
            "control: lo que la cierra es el identificador de producción");
    }

    private static string Raiz()
    {
        var actual = new DirectoryInfo(AppContext.BaseDirectory);
        while (actual is not null && !File.Exists(Path.Combine(actual.FullName, "CaeManager.slnx")))
            actual = actual.Parent;
        return actual?.FullName ?? throw new InvalidOperationException("No se encontró CaeManager.slnx.");
    }
}
