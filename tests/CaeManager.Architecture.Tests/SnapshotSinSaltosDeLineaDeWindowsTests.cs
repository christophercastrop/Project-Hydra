using System.Runtime.CompilerServices;
using FluentAssertions;
using Xunit;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Una migración generada en Windows guarda en el snapshot el salto de línea de los literales SQL de la configuración. Con
/// <c>\r\n</c>, el modelo que calcula un Linux ya no coincide con el snapshot y la aplicación cree que falta una migración.
/// Quien configura el literal lo normaliza con <c>ReplaceLineEndings("\n")</c>.
/// </summary>
public class SnapshotSinSaltosDeLineaDeWindowsTests
{
    [Fact]
    public void El_snapshot_del_modelo_no_guarda_saltos_de_linea_de_Windows()
    {
        var snapshot = File.ReadAllText(Path.Combine(Raiz(), "src", "CaeManager.Migrations.PostgreSQL", "Migrations",
            "CaeManagerDbContextModelSnapshot.cs"));

        snapshot.Should().Contain("ExcepcionesRequisito", "control: se lee el snapshot real");
        snapshot.Should().NotContain(@"\r\n");
    }

    private static string Raiz([CallerFilePath] string fichero = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(fichero)!, "..", ".."));
}
