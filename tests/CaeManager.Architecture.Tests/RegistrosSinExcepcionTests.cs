using System.Text.RegularExpressions;
using FluentAssertions;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Una llamada de registro no recibe la excepción: lleva <c>DiagnosticoExcepcion.Describir</c>, que conserva los tipos,
/// el SqlState y la pila de cada causa. Recorre todo <c>src</c>, también el marcado Razor; los
/// <c>RegistrosDeM9*Tests</c> analizan además los argumentos de los ficheros de sus listas.
/// </summary>
public partial class RegistrosSinExcepcionTests
{
    /// <summary>Llamadas que quedan por fichero. La lista solo mengua.</summary>
    private static readonly Dictionary<string, int> Congeladas = new()
    {
        ["src/CaeManager.Application/Inbound/ContratosAcceso/EvidenciasInbound/RegistrarEvidenciaInboundCommand.cs"] = 2,
        ["src/CaeManager.Infrastructure/Persistence/Seed/AccesoFisicoDemoSeeder.cs"] = 1,
        ["src/CaeManager.Infrastructure/Persistence/Seed/CredencialesDemoInboundAdministrativa.cs"] = 1,
        ["src/CaeManager.Infrastructure/Persistence/Seed/InboundDemoSeeder.cs"] = 1,
        ["src/CaeManager.Infrastructure/Persistence/Seed/InboundVolumenSeeder.cs"] = 2,
        ["src/CaeManager.Web/Features/Inbound/TenantTec/Components/AsignacionesSinContratoVisible.razor"] = 2,
        ["src/CaeManager.Web/Features/Inbound/TenantTec/Components/AsignarTrabajadoresDrawer.razor"] = 1,
        ["src/CaeManager.Web/Features/Inbound/TenantTec/Components/AvisoContratoNuevo.razor"] = 1,
        ["src/CaeManager.Web/Features/Inbound/TenantTec/Components/AvisoContratoNuevoAlInicio.razor"] = 1,
        ["src/CaeManager.Web/Features/Inbound/TenantTec/Components/ContratoRecibidoWorkspacePanel.razor.cs"] = 1,
        ["src/CaeManager.Web/Features/Inbound/TenantTec/Components/PrimerAccesoTecGate.razor"] = 3,
        ["src/CaeManager.Web/Features/Inbound/TenantTec/Components/SubirDocumento.razor"] = 1,
        ["src/CaeManager.Web/Features/Inbound/TenantTec/Pages/Credenciales.razor"] = 1,
        ["src/CaeManager.Web/Features/Inbound/TenantTec/Pages/DetalleContratoAccesoTec.razor"] = 5,
        ["src/CaeManager.Web/Features/Inbound/TenantTec/Pages/FirmarInformacionCentro.razor"] = 3,
        ["src/CaeManager.Web/Features/Inbound/TenantTec/Pages/MisContratosAcceso.razor"] = 3,
        ["src/CaeManager.Web/Features/Inbound/TenantTec/Pages/MisIngresos.razor"] = 1,
        ["src/CaeManager.Web/Features/Inbound/TenantTec/Pages/QuienLeeMisDocumentos.razor"] = 3,
        ["src/CaeManager.Web/Features/Inbound/TenantTec/Servicios/RefrescoListado.cs"] = 3,
        ["src/CaeManager.Web/Features/Inbound/Validacion/ServicioValidacionInboundConBackend.cs"] = 5,
    };

    [Fact]
    public void Ninguna_llamada_de_registro_nueva_recibe_la_excepcion()
    {
        var raiz = FuentesDeSrc.RaizDelRepositorio();
        var separador = Path.DirectorySeparatorChar;

        var encontradas = Directory.EnumerateFiles(Path.Combine(raiz, "src"), "*.*", SearchOption.AllDirectories)
            .Where(ruta => ruta.EndsWith(".cs", StringComparison.Ordinal) || ruta.EndsWith(".razor", StringComparison.Ordinal))
            .Where(ruta => !ruta.Contains($"{separador}obj{separador}") && !ruta.Contains($"{separador}bin{separador}"))
            .Select(ruta => (Ruta: Path.GetRelativePath(raiz, ruta).Replace('\\', '/'), Llamadas: Contar(File.ReadAllText(ruta))))
            .Where(fichero => fichero.Llamadas > 0)
            .ToDictionary(fichero => fichero.Ruta, fichero => fichero.Llamadas);

        encontradas.Should().BeEquivalentTo(Congeladas,
            "una llamada nueva usa DiagnosticoExcepcion.Describir; si se ha convertido una de la lista, baja su cuenta");
    }

    [Theory]
    [InlineData("logger.LogError(ex, \"x\");", 1)]
    [InlineData("logger.LogWarning(\n    error, \"x {Id}\", id);", 1)]
    [InlineData("Logger.LogError(exception: fallo, \"x\");", 1)]
    [InlineData("Logger.LogError(ex, $\"x\");", 1)]
    [InlineData("logger.LogError(ex.InnerException, \"x\");", 1)]
    [InlineData("logger.LogError(ex.GetBaseException(), \"x\");", 1)]
    [InlineData("logger.LogError(ex, Plantilla, id);", 1)]
    [InlineData("logger.Log(LogLevel.Error, ex, \"x\");", 1)]
    [InlineData("logger.Log(grave ? LogLevel.Error : LogLevel.Warning,\n    ex, \"x\");", 1)]
    [InlineData("logger.Log(Nivel(codigo), ex, \"x\");", 1)]
    [InlineData("logger.Log(grave ? LogLevel.Error : LogLevel.Warning, \"x {Diagnostico}\", DiagnosticoExcepcion.Describir(ex));", 0)]
    [InlineData("logger.LogWarning(plantilla, id);", 0)]
    [InlineData("logger.LogError(\"x {Diagnostico}\", DiagnosticoExcepcion.Describir(ex));", 0)]
    [InlineData("logger.LogInformation(EventoDatosCompletos, \"x\");", 0)]
    public void El_detector_distingue_la_excepcion_del_diagnostico_y_del_evento(string llamada, int esperadas) =>
        Contar(llamada).Should().Be(esperadas);

    private static int Contar(string fuente) => LlamadaConExcepcion().Matches(fuente).Count;

    // Un EventId de este repositorio se llama Evento*, y una plantilla recibida, plantilla o mensaje. Cualquier otro
    // identificador o miembro en primera posición (o tras el nivel, en Log) es la excepción si le sigue un texto, y
    // también si le sigue un nombre cuando empieza en minúscula.
    [GeneratedRegex("""
        \.Log(?:(?:Trace|Debug|Information|Warning|Error|Critical)\(\s*|\(\s*[^,;]+,\s*)(?:exception:\s*)?(?!Evento[A-Z]|plantilla\b|mensaje\b)(?:[A-Za-z_]\w*(?:\.\w+(?:\(\))?)*\s*,\s*[$@"]|[a-z_]\w*(?:\.\w+(?:\(\))?)*\s*,\s*[A-Za-z_])
        """)]
    private static partial Regex LlamadaConExcepcion();
}
