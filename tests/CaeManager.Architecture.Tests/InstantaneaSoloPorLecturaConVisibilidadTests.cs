using System.Reflection;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Architecture.Tests.Soporte;
using FluentAssertions;
using Xunit;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Ninguna Query de Comunicaciones o de Visitas abre la instantánea de lectura por su cuenta: va por
/// <see cref="LecturaConVisibilidad"/>, que descarta las memorias de permisos y revalida la Sesión Privilegiada en cada
/// intento. Dos consultas seguidas (GD-21 y GD-2b) se dejaron alguno de esos pasos al escribirlos a mano.
///
/// <para>
/// <b>Qué mide.</b> Los métodos de Application cuyo IL llama directamente a un método que abre una instantánea: los de
/// <see cref="IComunicacionesQueryContext"/> desde cualquier sitio (un ayudante en otra carpeta también cuenta), y los de
/// cualquier otro puerto (nombre con <c>EnInstantanea</c>) desde Comunicaciones o Visitas. Una lambda o un <c>async</c>
/// cuentan para la clase que los escribe. Lo que ya existía está en la lista congelada, que solo encoge.
/// </para>
///
/// <para>
/// <b>Lo que no ve.</b> Una consulta que decide la visibilidad y lee después sin ninguna instantánea; un ayudante de otra
/// carpeta que abra la instantánea de otro puerto; y si la lectura que recibe la pieza cumple lo que esta le exige.
/// </para>
/// </summary>
public class InstantaneaSoloPorLecturaConVisibilidadTests
{
    private const string NombreDeLista = "Instantaneas-de-lectura-por-su-cuenta";

    private static readonly Assembly Application = typeof(IComunicacionesQueryContext).Assembly;

    private static readonly string[] Vigiladas = ["CaeManager.Application.Comunicaciones", "CaeManager.Application.Visitas"];

    [Fact]
    public void Nadie_abre_la_instantanea_por_su_cuenta()
    {
        ListaCongelada.Verificar(
            NombreDeLista,
            Medir(Application),
            "NUEVA: la clase abre la instantánea por su cuenta. Inyecta LecturaConVisibilidad y pásale la lectura y el valor sin "
            + "acceso; no la añadas a la lista. OBSOLETA o BAJA: ya no la abre; borra la línea.").Should().BeNull();
    }

    [Fact]
    public void La_medida_ve_los_puertos_que_abren_instantaneas_y_a_la_pieza()
    {
        AbrenInstantanea().Where(EsDeComunicaciones).Select(m => m.Name).Should().BeEquivalentTo(
            [nameof(IComunicacionesQueryContext.EnInstantaneaDeLecturaAsync), nameof(IComunicacionesQueryContext.EnInstantaneaDeLecturaEstrictaAsync)]);
        AbrenInstantanea().Should().Contain(m => !EsDeComunicaciones(m), "Inbound tiene sus propios puertos");
        Llamantes(new GrafoDeLlamadasIl([Application])).Select(l => l.Clase).Should().Contain(typeof(LecturaConVisibilidad));
    }

    /// <summary>Fuera de la pieza, una memoria del rol podría durar más que la instantánea y servir uno ya revocado.</summary>
    [Fact]
    public void Solo_la_pieza_abre_el_marco_que_recuerda_el_rol()
    {
        var abrir = typeof(RolDentroDeLaInstantanea).GetMethod("Abrir", BindingFlags.Static | BindingFlags.NonPublic);

        abrir.Should().NotBeNull();
        abrir!.IsAssembly.Should().BeTrue("fuera de Application nadie debe poder abrirlo");
        new GrafoDeLlamadasIl([Application]).QueReferencian(abrir).Select(ClaseQueLoEscribe).Distinct()
            .Should().Equal(typeof(LecturaConVisibilidad));
    }

    [Fact]
    public void Detecta_una_Query_que_abre_la_instantanea_por_su_cuenta()
    {
        var medido = Medir(Application, typeof(InstantaneaSoloPorLecturaConVisibilidadTests).Assembly);

        var nuevas = ListaCongelada.Desvios(medido, Medir(Application));

        nuevas.Should().HaveCount(3);
        nuevas.Should().ContainSingle(d => d.StartsWith("NUEVA") && d.Contains(
            "Visitas.InstantaneaSintetica.AbreLaEstricta :: IComunicacionesQueryContext.EnInstantaneaDeLecturaEstrictaAsync"));
        nuevas.Should().ContainSingle(d => d.StartsWith("NUEVA") && d.Contains(
            "Comunicaciones.InstantaneaSintetica.AbreLaDeOtroPuerto :: IContratosAccesoQueryContext.EnInstantaneaDeLecturaAsync"));
        nuevas.Should().ContainSingle(d => d.StartsWith("NUEVA") && d.Contains(
            "OtraCarpeta.InstantaneaSintetica.AyudanteQueLaAbre :: IComunicacionesQueryContext.EnInstantaneaDeLecturaAsync"),
            "mover la llamada a un ayudante de otra carpeta no la esconde");
    }

    private static IReadOnlyDictionary<Ubicacion, int> Medir(params Assembly[] ensamblados) =>
        Llamantes(new GrafoDeLlamadasIl(ensamblados))
            .Where(l => l.Clase != typeof(LecturaConVisibilidad))
            .Where(l => EsDeComunicaciones(l.Abre) || EstaVigilada(l.Clase))
            .GroupBy(l => new Ubicacion(Lugar(l.Clase), $"{l.Abre.DeclaringType!.Name}.{l.Abre.Name}"))
            .ToDictionary(g => g.Key, g => g.Count());

    private static IEnumerable<(Type Clase, MethodInfo Abre)> Llamantes(GrafoDeLlamadasIl grafo) =>
        AbrenInstantanea().SelectMany(abre => grafo.QueReferencian(abre).Select(m => (ClaseQueLoEscribe(m), abre)));

    /// <summary>Los puertos, no sus implementaciones: el handler llama a la interfaz.</summary>
    private static IReadOnlyList<MethodInfo> AbrenInstantanea() =>
        ReflexionArquitecturaHelper.TiposDe(Application).Where(t => t.IsInterface)
            .SelectMany(t => t.GetMethods()).Where(m => m.Name.Contains("EnInstantanea", StringComparison.Ordinal)).ToList();

    private static bool EsDeComunicaciones(MethodInfo abre) => abre.DeclaringType == typeof(IComunicacionesQueryContext);

    private static bool EstaVigilada(Type clase) =>
        Vigiladas.Any(v => clase.Namespace == v || clase.Namespace?.StartsWith(v + ".", StringComparison.Ordinal) == true);

    /// <summary>La máquina de estados de un <c>async</c> y la clase de una lambda son tipos anidados de quien los escribe.</summary>
    private static Type ClaseQueLoEscribe(MethodBase metodo)
    {
        var tipo = metodo.DeclaringType!;
        while (tipo.DeclaringType is { } contenedor) tipo = contenedor;
        return tipo;
    }

    private static string Lugar(Type clase) =>
        clase.FullName!.StartsWith("CaeManager.Application.", StringComparison.Ordinal)
            ? clase.FullName["CaeManager.Application.".Length..]
            : clase.FullName;
}
