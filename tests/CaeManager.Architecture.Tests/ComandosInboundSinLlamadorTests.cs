using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using FluentAssertions;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Comandos de Inbound que existen en Application y que todavía no envía nadie. Conectar uno es un cambio de contrato: se revisa
/// el comando entero en la misma PR y solo entonces sale de la lista.
/// </summary>
public class ComandosInboundSinLlamadorTests
{
    private const string Carpeta = "src/CaeManager.Application/Inbound/ContratosAcceso/EvidenciasInbound/";

    /// <summary>El comando y el fichero que lo define, el único que puede nombrarlo.</summary>
    private static readonly Dictionary<Type, string> SinLlamador = new()
    {
        [typeof(DecidirRevalidacionInboundCommand)] = Carpeta + "DecidirRevalidacionInboundCommand.cs",
    };

    // Identificadores completos, sin comentarios: también cuentan un alias, un nombre cualificado o un parámetro.
    private static bool Nombra(AnalisisDeFichero analisis, Type comando) => analisis.Palabras.ContainsKey(comando.Name);

    [Fact]
    public void La_revision_de_identidad_usa_los_dos_comandos_de_veredicto()
    {
        var revision = FuentesDeSrc.Analisis["src/CaeManager.Web/Features/Inbound/ContratosAcceso/Components/RevisionIdentidadContrato.razor"];
        Nombra(revision, typeof(RechazarEvidenciaInboundCommand)).Should().BeTrue();
        Nombra(revision, typeof(ValidarEvidenciaInboundCommand)).Should().BeTrue();
    }

    [Fact]
    public void Solo_los_nombra_el_fichero_que_los_define()
    {
        foreach (var (comando, fichero) in SinLlamador)
        {
            FuentesDeSrc.Analisis.Where(f => Nombra(f.Value, comando)).Select(f => f.Key).Should().Equal([fichero],
                "{0} no tiene llamador: antes de conectarlo se revisa su contrato y se retira de esta lista en la misma PR", comando.Name);
        }
    }

    [Theory]
    [InlineData("await mediator.Send(new {0}(id));", true)]
    [InlineData("using Orden = Espacio.{0};", true)]
    [InlineData("// Lo hace {0}.", false)]
    [InlineData("/// <see cref=\"{0}\"/>\nclass C;", false)]
    public void Cuenta_el_codigo_y_no_los_comentarios(string codigo, bool nombrado)
    {
        foreach (var comando in SinLlamador.Keys)
            Nombra(FuentesDeSrc.AnalizarCSharp(codigo.Replace("{0}", comando.Name, StringComparison.Ordinal)), comando).Should().Be(nombrado);
    }
}
