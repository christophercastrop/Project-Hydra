using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// <c>DbSet.Find</c>/<c>FindAsync</c> y <c>DbSet.Local</c> leen del rastreador de EF sin pasar por el filtro
/// de Tenant ni por la RLS. En un circuito de Blazor Server el DbContext es Scoped y vive con el circuito:
/// tras retirar la selección de Tenant beneficiario, el rastreador conserva las entidades del Tenant
/// anterior y <c>Find</c> las devuelve (lo demuestra
/// <c>CambioDeTenantEnCalienteDelCircuitoBajoRuntimeTests</c>). Producción no usa <c>Find</c>; los
/// <c>.Local</c> que hay están catalogados con el motivo por el que no exponen datos de otro Tenant. Uno
/// nuevo hace fallar el test hasta que alguien lo justifique aquí. Se recorren los <c>.cs</c> y los <c>.razor</c> de <c>src</c>.
///
/// <para>
/// Fuera de alcance y sin catalogar: <c>ChangeTracker.Entries()</c>. Hoy lo usan los interceptores (auditoría,
/// sellado de Tenant, concurrencia, estado materializado), el descarte tras un conflicto y los escritores que
/// buscan altas pendientes de la propia unidad de trabajo; este trinquete no lo vigila.
/// </para>
/// </summary>
public class LecturasDelRastreadorDeEfEstanCatalogadasTests
{
    /// <summary><c>Find</c>/<c>FindAsync</c>, también en su forma genérica de <c>DbContext</c> (<c>FindAsync&lt;T&gt;(id)</c>).</summary>
    private static readonly Regex Find = new(@"\.Find(?:Async)?\s*(?:<[^>]*>)?\s*\(", RegexOptions.Compiled);

    /// <summary>
    /// Todo <c>.Local</c> como palabra completa, se use como se use (<c>.Local.First</c>, <c>var l = db.X.Local;</c>,
    /// <c>.Local)</c>), salvo <c>TimeZoneInfo.Local</c> y <c>DateTimeKind.Local</c>. Casa también con miembros de otros
    /// tipos llamados <c>Local</c>; esos se catalogan con su motivo.
    /// </summary>
    private static readonly Regex Local = new(@"(?<!\b(?:TimeZoneInfo|DateTimeKind|DateTime))\.Local\b(?!\s*\()", RegexOptions.Compiled);

    private static readonly Dictionary<string, (int Usos, string Motivo)> LocalCatalogado = new()
    {
        ["src/CaeManager.Infrastructure/Inbound/Persistence/VeredictoInboundRepository.cs"] =
            (1, "solo desvincula el veredicto ya rastreado por Id después de bloquear su fila y antes de releerlo de la base; no devuelve datos de .Local"),
        ["src/CaeManager.Infrastructure/Inbound/Persistence/EvidenciaInboundRepository.cs"] =
            (1, "solo desvincula la evidencia ya rastreada por Id antes de releerla de la base; no devuelve datos de .Local, la lectura real pasa por el filtro de Tenant"),
        ["src/CaeManager.Infrastructure/Persistence/Repositories/AlertaCriticaRepository.cs"] =
            (1, "deduplica la alerta añadida en la misma unidad de trabajo; el predicado exige el Tenant actual"),
        ["src/CaeManager.Infrastructure/Persistence/Repositories/ClasificacionRelevanciaCaeRepository.cs"] =
            (1, "encuentra la clasificación añadida en la misma unidad de trabajo; el Id de la conversación es de un solo Tenant y solo la llama la ingesta, con un contexto por evento"),
        ["src/CaeManager.Infrastructure/Persistence/Repositories/UltimoResumenNotificacionPlataformaRepository.cs"] =
            (1, "encuentra el resumen añadido en la misma unidad de trabajo; el Id del Cliente empresarial es de un solo Tenant y solo la llama la ingesta, con un contexto por evento"),
        ["src/CaeManager.Infrastructure/Persistence/Repositories/RelacionEmpresarialRepository.cs"] =
            (1, "solo devuelve un booleano (alta pendiente del mismo par de Empresas, cuyos Ids son de un solo Tenant)"),
        ["src/CaeManager.Infrastructure/Persistence/Repositories/AceptacionContractualTenantRepository.cs"] =
            (1, "solo devuelve un booleano: si esta unidad de trabajo ya añadió las aceptaciones de la Solicitud de alta (idempotencia, #2009)"),
        ["src/CaeManager.Infrastructure/Persistence/Seed/PilotoOutboundSeeder.cs"] = (1, "siembra, sin circuito"),
        ["src/CaeManager.Infrastructure/Persistence/Seed/CoberturaPantallasSeeder.cs"] = (2, "siembra, sin circuito"),
        ["src/CaeManager.Infrastructure/Persistence/Seed/ComunicacionesDatosPruebaSeeder.cs"] = (1, "no es DbSet.Local: valor de enumeración de la siembra"),
        ["src/CaeManager.Infrastructure/Persistence/Seed/EscenariosDireccionDemoSeeder.cs"] = (1, "no es DbSet.Local: miembro de EmailsEquipo de la siembra"),
        ["src/CaeManager.Domain/CalendarioLaboral/FestivoOficial.cs"] = (2, "no es DbSet.Local: valor AmbitoFestivo.Local (festivo local)"),
        ["src/CaeManager.Domain/CalendarioLaboral/CatalogoFestivosOficiales.cs"] = (1, "no es DbSet.Local: valor AmbitoFestivo.Local (festivo local)"),
        ["src/CaeManager.Application/Calendario/Queries/ObtenerCapasCalendarioQuery.cs"] = (1, "no es DbSet.Local: valor AmbitoFestivo.Local (festivo local)"),
    };

    [Fact]
    public void Produccion_no_lee_con_Find()
    {
        var conFind = Recuento(Find);

        conFind.Should().BeEmpty(
            "Find sirve la entidad rastreada sin filtro de Tenant ni RLS; en un DbContext de circuito puede ser del "
            + "Tenant anterior. Se consulta con Where/FirstOrDefaultAsync, que sí pasan por los dos");
    }

    [Fact]
    public void Cada_lectura_de_Local_esta_catalogada()
    {
        var medido = Recuento(Local);

        medido.Should().ContainKey("src/CaeManager.Infrastructure/Persistence/Repositories/AlertaCriticaRepository.cs",
            "control positivo: el patrón encuentra los usos que ya existen");
        medido.Should().Equal(LocalCatalogado.ToDictionary(p => p.Key, p => p.Value.Usos),
            "un .Local nuevo lee del rastreador sin filtro de Tenant: se justifica aquí o se cambia por una consulta");
    }

    private static Dictionary<string, int> Recuento(Regex patron)
    {
        var raiz = RaizDelRepositorio();
        return Directory.EnumerateFiles(Path.Combine(raiz, "src"), "*.*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".cs", StringComparison.Ordinal) || f.EndsWith(".razor", StringComparison.Ordinal))
            .Where(f => !f.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(p => p is "bin" or "obj"))
            .Select(f => (Fichero: Path.GetRelativePath(raiz, f).Replace('\\', '/'), Usos: patron.Matches(File.ReadAllText(f)).Count))
            .Where(x => x.Usos > 0)
            .ToDictionary(x => x.Fichero, x => x.Usos);
    }

    private static string RaizDelRepositorio()
    {
        var directorio = new DirectoryInfo(AppContext.BaseDirectory);
        while (directorio is not null && !File.Exists(Path.Combine(directorio.FullName, "CaeManager.slnx")))
            directorio = directorio.Parent;
        return directorio?.FullName ?? throw new InvalidOperationException("No se encontró CaeManager.slnx.");
    }
}
