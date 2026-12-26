using System.Text.RegularExpressions;
using CaeManager.Architecture.Tests.Soporte;
using FluentAssertions;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Toda pantalla que envía una reclamación confirma los plazos que enseñó (<c>PlazosConfirmados</c>): sin ellos el envío no puede
/// saber si la fecha o el Centro cambiaron desde la revisión. Se compara el número de envíos con el de confirmaciones de cada
/// fichero de Web, así que un envío nuevo sin confirmar da rojo aunque el fichero ya confirme otros.
/// </summary>
public class EnviosDeReclamacionConfirmanSusPlazosTests
{
    private static readonly Regex Envio = new(@"\bnew\s+EnviarReclamacion(?:Empresa|EmpresaEmpleadora)?Command\s*\(", RegexOptions.Compiled);
    private static readonly Regex Confirmacion = new(@"\bPlazosConfirmados\s*=(?!=)", RegexOptions.Compiled);

    [Fact]
    public void Cada_envio_de_una_reclamacion_desde_Web_confirma_los_plazos_que_enseno()
    {
        var web = Path.Combine(FuentesDeSrc.RaizDelRepositorio(), "src", "CaeManager.Web", "Features");
        var medidos = new[] { "*.cs", "*.razor" }
            .SelectMany(extension => Directory.EnumerateFiles(web, extension, SearchOption.AllDirectories))
            .Select(ruta => (Ruta: Path.GetRelativePath(web, ruta), Codigo: File.ReadAllText(ruta)))
            .Select(f => (f.Ruta, Envios: Envio.Count(f.Codigo), Confirmaciones: Confirmacion.Count(f.Codigo)))
            .Where(f => f.Envios > 0)
            .ToList();

        medidos.Should().HaveCountGreaterThan(4, "control del instrumento: hay varias pantallas que envían reclamaciones");
        medidos.Where(f => f.Envios != f.Confirmaciones).Should().BeEmpty(
            "cada envío lleva PlazosConfirmados con lo que se enseñó (lote.PlazosDe(…) o los Plazos de la vista previa)");
    }
}
