using CaeManager.Architecture.Tests.Soporte;
using FluentAssertions;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Con el Centro dado de baja, quien lo veía por su cartera puede terminar lo abierto (finalizar el contrato, retirar o anular una
/// Participación) y leer el carné para revocarlo. Lo demás sigue exigiendo un Centro visible: editar, renovar, suspender,
/// reanudar, fijar condiciones, Actividades, riesgos y excepciones. Un uso nuevo tiene que revisarse aquí.
/// </summary>
public class SoloLoQueTerminaAdmiteElCentroDeBajaTests
{
    [Fact]
    public void Solo_estos_ficheros_admiten_un_Centro_de_baja_de_la_cartera()
    {
        var src = Path.Combine(FuentesDeSrc.RaizDelRepositorio(), "src");
        var usos = Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Split(Path.DirectorySeparatorChar).Any(p => p is "bin" or "obj"))
            .Where(f => File.ReadAllText(f) is var texto
                && (texto.Contains("paraTerminar:", StringComparison.Ordinal) || texto.Contains("CentroVisibleODeBajaAsync", StringComparison.Ordinal)))
            .Select(Path.GetFileName);

        usos.Should().BeEquivalentTo(
            "ContratoAccesoAutorizacion.cs",
            "CerrarContratoAccesoCommand.cs",
            "RetirarParticipacionContratoAccesoCommand.cs",
            "AnularParticipacionContratoAccesoCommand.cs",
            "ObtenerCredencialesContratoAccesoQuery.cs",
            "CredencialesAccesoCommands.cs");
    }
}
