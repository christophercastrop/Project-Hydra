using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Toda pieza de la web que reacciona sola (un reloj o un aviso en vivo) vuelve a comprobar el acceso antes de releer, con
/// <c>AccesoDeRelecturaAutomatica</c>, o está en la lista de las que no lo necesitan, con su motivo.
///
/// <para>
/// Cada fichero tiene al menos tantas comprobaciones como disparadores, y cada una decide con su resultado si se relee.
/// <b>Lo que no observa:</b> el orden dentro del fichero ni qué comprobación cubre cada relectura; eso lo fijan los tests de
/// cada pantalla. Tampoco ve un disparador que no use ninguna de las formas de <see cref="Disparador"/>.
/// </para>
/// </summary>
public class RelecturasAutomaticasRevalidanElAccesoTests
{
    private static readonly Regex Disparador = new(
        @"new PeriodicTimer\(|new (System\.Threading\.|System\.Timers\.)?Timer\(|\.CreateTimer\(|SuscripcionMensajesDelTenantActual\.Abrir\(|\.CambioRecibido \+=|RepintadoPorCambioDeEstado\.Escuchar\(",
        RegexOptions.CultureInvariant);

    private static readonly Regex Revalida = new(
        @"(if \(!?|&& |return )await (RevalidarAccesoAntesDeReleerAsync\(|[\w.]+<AccesoDeRelecturaAutomatica>\(\)\.RevalidarAsync\()", RegexOptions.CultureInvariant);

    private static readonly Dictionary<string, string> SinRevalidar = new(StringComparer.Ordinal)
    {
        ["Components/DesignSystem/BotonConEspera.razor"] = "cuenta atrás de un botón: no lee datos",
        ["Components/DesignSystem/ProgresoConMensajes.razor"] = "animación: no lee datos",
        ["Components/DesignSystem/ProgresoSimulado.razor"] = "animación: no lee datos",
        ["Components/Layout/AvisoVentanaSoporte.razor"] = "tiempo que le queda a la Sesión Privilegiada: no lee datos",
        ["Components/Layout/CicloRefresco.cs"] = "solo lo usan los dos listados del Tenant TEC, que comprueban la capacidad en cada lectura, no leen el alcance de datos y se retiran ante una denegación; la baja de la cuenta la corta la revalidación del circuito (issue #772)",
        ["Components/RepintadoPorCambioDeEstado.cs"] = "el mecanismo: quien lo abre, RaizInteractiva, revalida antes de cada relectura",
        ["Features/Inbound/Validacion/Components/AvisoDeshacer.razor"] = "segundos que quedan para deshacer: no lee datos",
        ["Features/IncidentesSeguridad/Pages/IncidenteSeguridadPlataforma.razor.cs"] = "repinta el tiempo transcurrido: no lee datos",
        ["Services/RevalidacionCircuitoActivoHandler.cs"] = "es la propia revalidación periódica del circuito",
    };

    [Fact]
    public void Lo_que_reacciona_solo_revalida_el_acceso_o_esta_en_la_lista_con_su_motivo()
    {
        var raiz = RaizDelRepositorio();
        var web = Path.Combine(raiz, "src", "CaeManager.Web");
        var conDisparador = Directory.EnumerateFiles(web, "*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".cs", StringComparison.Ordinal) || f.EndsWith(".razor", StringComparison.Ordinal))
            .Select(f => (Ruta: Path.GetRelativePath(web, f).Replace('\\', '/'), Texto: File.ReadAllText(f)))
            .Where(f => !f.Ruta.StartsWith("obj/", StringComparison.Ordinal) && !f.Ruta.StartsWith("bin/", StringComparison.Ordinal))
            .Where(f => Disparador.IsMatch(f.Texto))
            .ToList();

        conDisparador.Should().Contain(f => f.Ruta.EndsWith("Pages/Bandeja.razor.cs", StringComparison.Ordinal), "el instrumento ve la bandeja");
        conDisparador.Where(f => Revalida.Count(f.Texto) < Disparador.Count(f.Texto)).Select(f => f.Ruta)
            .Should().BeEquivalentTo(SinRevalidar.Keys,
                "lo que llega sin que la persona lo pida no se enseña con un alcance memoizado: llama antes a "
                + "RevalidarAccesoAntesDeReleerAsync, o añade el fichero a la lista con el motivo si no relee datos");
    }

    private static string RaizDelRepositorio()
    {
        var directorio = new DirectoryInfo(AppContext.BaseDirectory);
        while (directorio is not null && !File.Exists(Path.Combine(directorio.FullName, "CaeManager.slnx")))
            directorio = directorio.Parent;
        return directorio?.FullName ?? throw new InvalidOperationException("No se encuentra la raíz del repositorio.");
    }
}
