using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// <b>La excepción de bootstrap sobre ProductosContratados cubre dos Tenants, y solo dos.</b>
///
/// <para>
/// <c>LineaInboundDemoSeeder</c> escribe con el rol propietario, fuera de RLS, la línea Inbound del Producto Contratado del
/// Tenant TCE de la siembra Inbound (DECISION_LOG 2026-11-16) y la del Tenant TCE de la siembra de volumen (DECISION_LOG
/// 2026-12-05, opción (a): solo en Development, con el marcador de demo y detrás de las dos claves). Este trinquete fija lo que
/// mantiene la excepción acotada sin ejecutar nada: que la única escritura del fichero va a <c>ProductosContratados</c> desde un
/// núcleo privado; que ese núcleo tiene exactamente dos llamadas y cada una pasa la constante del nombre de su Tenant TCE (no
/// un parámetro, que dejaría pedir la línea de cualquier Tenant); que la línea de volumen es inerte sin sus dos claves antes de
/// rechazar el entorno; y que solo el arranque la invoca, con el contexto de bootstrap y después de la siembra que crea su
/// Tenant. El marcador de demo y el comportamiento con la base los prueba
/// <c>LineaInboundVolumenSeederTests</c> en la suite de integración; el entorno y las claves, <c>InboundVolumenGuardasTests</c>.
/// </para>
/// </summary>
public class LineaInboundDemoSoloSobreSusDosTenantsTests
{
    private const string Fichero = "LineaInboundDemoSeeder.cs";
    private const string NombreNucleo = "ContratarLineaDeTenantAsync";
    private const string Nucleo = NombreNucleo + "(";

    [Fact]
    public void El_nucleo_es_privado_y_solo_lo_llaman_las_dos_lineas_cada_una_con_la_constante_de_su_Tenant_TCE()
    {
        var codigo = SinComentarios(Texto(Path.Combine(Seed(), Fichero)));

        codigo.Should().MatchRegex(@"private static async Task " + Regex.Escape(Nucleo),
            "si no fuera privado, otro tipo podría pedir la línea Inbound de cualquier Tenant con el rol propietario");

        var llamadas = Regex.Matches(codigo, @"await\s+" + Regex.Escape(Nucleo) + @"\s*dbContextBootstrap\s*,\s*([^,]+?)\s*,")
            .Select(m => m.Groups[1].Value.Trim())
            .OrderBy(a => a, StringComparer.Ordinal)
            .ToList();

        llamadas.Should().Equal(
            ["InboundDemoSeeder.NombreTenantTce", "InboundVolumenSeeder.NombreTenantTce"],
            "la excepción de bootstrap cubre el Tenant TCE de la siembra Inbound y el de la de volumen: un tercer Tenant, o un " +
            "nombre que no sea su constante, es una ampliación que necesita su propia decisión");
        // Sin el paréntesis: una aparición cuenta aunque no sea una llamada, y un grupo de métodos
        // (Func<...> n = ContratarLineaDeTenantAsync;) o un delegado dejaría pasar cualquier nombre de Tenant.
        Regex.Count(codigo, @"\b" + NombreNucleo + @"\b")
            .Should().Be(3, "la declaración y las dos llamadas, sin ninguna otra aparición del nombre (ni un grupo de métodos)");

        FicherosDeCodigo()
            .Where(f => Path.GetFileName(f) != Fichero && Regex.IsMatch(Texto(f), @"\b" + NombreNucleo + @"\b"))
            .Select(Relativa)
            .Should().BeEmpty("el núcleo no se alcanza desde fuera de su fichero");
    }

    [Fact]
    public void La_unica_escritura_del_fichero_es_una_fila_de_ProductosContratados()
    {
        var codigo = SinComentarios(Texto(Path.Combine(Seed(), Fichero)));

        var conjuntos = ConjuntosAccesibles(codigo);

        conjuntos.Should().Equal(["ProductosContratados", "SaveChangesAsync", "Tenants"],
            "lee el Tenant y escribe su línea Inbound; cualquier otra tabla con el rol propietario queda fuera de la excepción");
        // La extracción de arriba ve «dbContextBootstrap.X» con saltos de línea o espacios alrededor del punto (\s*\.\s*): un alias (var c = dbContextBootstrap;) o un grupo de métodos de su
        // contexto escribiría sin pasar por ella. Solo se admite como parámetro, seguido de un punto o como primer argumento
        // de las dos funciones del propio fichero que lo reenvían; con eso quitado, no puede quedar ninguna aparición.
        var residuo = Regex.Replace(codigo,
            @"\bCaeManagerDbContext\s+dbContextBootstrap\b|\bdbContextBootstrap\s*\.|\bContratarLinea(?:DeTenant)?Async\(\s*dbContextBootstrap\s*,",
            string.Empty);
        residuo.Should().NotContain("dbContextBootstrap",
            "el contexto de bootstrap solo aparece como parámetro, con un punto detrás o reenviado a las funciones del fichero: sin alias");
        Regex.Count(codigo, Regex.Escape("ProductosContratados.Add(")).Should().Be(1, "una sola escritura, en el núcleo");
        Regex.Count(codigo, Regex.Escape("AmbitoTenantExplicito.Establecer(")).Should().Be(1, "un solo ámbito, en el núcleo");
        codigo.Should().NotContain("IgnoreQueryFilters", "no sale del ámbito del Tenant que sella la fila");
    }

    [Fact]
    public void La_linea_de_volumen_es_inerte_sin_sus_dos_claves_antes_de_rechazar_el_entorno_y_de_llegar_al_nucleo()
    {
        var cuerpo = SinComentarios(BloqueDe(Texto(Path.Combine(Seed(), Fichero)), "public static async Task SeedVolumenAsync("));

        var claves = cuerpo.IndexOf(
            "if (!configuration.GetValue<bool>(\"DatosPrueba:Activo\") || !configuration.GetValue<bool>(InboundVolumenSeeder.ClaveConfiguracion))",
            StringComparison.Ordinal);
        var guarda = cuerpo.IndexOf("if (!entorno.IsDevelopment())", StringComparison.Ordinal);
        var nucleo = cuerpo.IndexOf(Nucleo, StringComparison.Ordinal);

        claves.Should().BeGreaterThan(-1, "control positivo: sin cualquiera de las dos claves la línea de volumen no hace nada");
        guarda.Should().BeGreaterThan(claves, "la guarda de Development va después de la inercia");
        nucleo.Should().BeGreaterThan(guarda, "el núcleo solo se alcanza tras negarse fuera de Development");
        cuerpo.Should().Contain("InboundVolumenSeeder.NombreTenantTce", "la línea de volumen es la del Tenant TCE de su siembra");
        cuerpo.Should().NotContain("InboundDemoSeeder.", "no usa las claves ni el Tenant de la siembra Inbound");
    }

    [Fact]
    public void Solo_el_arranque_invoca_la_linea_de_volumen_con_el_contexto_de_bootstrap_y_despues_de_la_siembra_de_volumen()
    {
        const string llamada = "LineaInboundDemoSeeder.SeedVolumenAsync(";

        FicherosDeCodigo()
            .Where(f => Texto(f).Contains(llamada, StringComparison.Ordinal))
            .Select(Relativa)
            .Should().BeEquivalentTo(["src/CaeManager.Web/Program.cs"],
                "ni la vía administrativa (que no distingue staging de producción) ni un hosted service la llaman: la línea de volumen solo es de Development");

        var program = SinComentarios(Texto(Path.Combine(RaizDelRepositorio(), "src", "CaeManager.Web", "Program.cs")));
        Regex.Count(program, Regex.Escape(llamada)).Should().Be(1);

        var linea = program.IndexOf(llamada + "dbContextBootstrap, app.Configuration, app.Environment, logger);", StringComparison.Ordinal);
        var siembra = program.IndexOf("InboundVolumenSeeder.SeedAsync(", StringComparison.Ordinal);

        siembra.Should().BeGreaterThan(-1, "control positivo: el instrumento ve la siembra de volumen");
        linea.Should().BeGreaterThan(siembra,
            "con el contexto de bootstrap y la configuración y el entorno de la aplicación, después de la siembra que crea el Tenant");
    }

    [Fact]
    public void El_instrumento_ve_el_acceso_partido_en_lineas_y_no_confunde_dobles_barras_de_una_cadena_con_un_comentario()
    {
        // H1: «dbContextBootstrap» y «.Tabla» en líneas distintas, o con espacios alrededor del punto, es el mismo acceso.
        ConjuntosAccesibles("dbContextBootstrap\n    .Empresas.Add(x);").Should().Equal(["Empresas"],
            "un salto de línea entre el contexto y el punto no oculta la tabla");
        ConjuntosAccesibles("dbContextBootstrap  .  Empresas.Add(x);").Should().Equal(["Empresas"],
            "los espacios alrededor del punto no ocultan la tabla");

        // H2: «//» dentro de una cadena o de un carácter no es un comentario y no puede cortar el resto de la línea.
        var conCadena = SinComentarios("var u = \"https://x\"; dbContextBootstrap.Tenants // nota");
        conCadena.Should().Contain("https://x", "los literales salen intactos");
        ConjuntosAccesibles(conCadena).Should().Equal(["Tenants"], "el código tras la cadena con «//» sigue a la vista");
        conCadena.Should().NotContain("nota", "control positivo: el comentario real sí se borra");
        ConjuntosAccesibles(SinComentarios("var r = @\"C:\\a // b\"; dbContextBootstrap.Tenants")).Should().Equal(["Tenants"],
            "una cadena verbatim con «//» tampoco corta la línea");
        ConjuntosAccesibles(SinComentarios("var c = '\"'; dbContextBootstrap.Tenants")).Should().Equal(["Tenants"],
            "un carácter comilla no abre una cadena que se coma el resto");

        // Control positivo: lo que sí es comentario desaparece, también un bloque que contiene una cadena.
        ConjuntosAccesibles(SinComentarios("// dbContextBootstrap.Empresas\nvar x = 1;")).Should().BeEmpty();
        ConjuntosAccesibles(SinComentarios("/* \"x\" dbContextBootstrap.Empresas */ var x = 1;")).Should().BeEmpty();
        ConjuntosAccesibles(SinComentarios("var u = \"https://x\"; // c\ndbContextBootstrap.Otra.Add(y);")).Should().Equal(["Otra"],
            "el comentario de fin de línea no se lleva el código de la línea siguiente");
    }

    /// <summary>Los conjuntos y métodos a los que accede el código a través de <c>dbContextBootstrap</c>, ordenados y sin repetir.</summary>
    /// <remarks>Tolera saltos de línea y espacios alrededor del punto: <c>dbContextBootstrap\n    .Tabla</c> es el mismo acceso.</remarks>
    private static List<string> ConjuntosAccesibles(string codigo) =>
        Regex.Matches(codigo, @"dbContextBootstrap\s*\.\s*(\w+)")
            .Select(m => m.Groups[1].Value)
            .Distinct()
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();

    /// <summary>
    /// Quita los comentarios (<c>/* ... */</c> y <c>// ...</c>) sin tocar los literales. Una sola pasada recorre en orden las cadenas
    /// verbatim (<c>@"..."</c>), las de comillas triples, las normales con escapes, los caracteres y los comentarios, y devuelve cada
    /// literal intacto y cada comentario vacío: así un «//» dentro de una cadena (p. ej. «https://...») no se toma por comentario ni
    /// corta el resto de la línea, que de otro modo quedaría oculto a los asertos. No interpreta los huecos de una cadena
    /// interpolada que contengan comillas, pero ningún fichero que examinan estos trinquetes los usa.
    /// </summary>
    private static string SinComentarios(string codigo) =>
        Regex.Replace(codigo, LiteralesYComentarios, m => m.Groups["comentario"].Success ? string.Empty : m.Value);

    private const string LiteralesYComentarios =
        """"@"(?:[^"]|"")*"|"""[\s\S]*?"""|"(?:[^"\\\r\n]|\\.)*"|'(?:[^'\\\r\n]|\\.)+'|(?<comentario>/\*[\s\S]*?\*/|//[^\r\n]*)"""";

    /// <summary>El cuerpo del bloque que empieza en la primera aparición de <paramref name="marca"/>.</summary>
    private static string BloqueDe(string texto, string marca)
    {
        var inicio = texto.IndexOf(marca, StringComparison.Ordinal);
        inicio.Should().BeGreaterThan(-1, $"control positivo: el bloque existe con esa forma ({marca})");

        var apertura = texto.IndexOf('{', inicio);
        var profundidad = 0;
        for (var i = apertura; i < texto.Length; i++)
        {
            if (texto[i] == '{') profundidad++;
            else if (texto[i] == '}' && --profundidad == 0) return texto[(apertura + 1)..i];
        }

        throw new InvalidOperationException($"El bloque de «{marca}» no tiene llaves balanceadas.");
    }

    private static string Seed() => Path.Combine(RaizDelRepositorio(), "src", "CaeManager.Infrastructure", "Persistence", "Seed");

    private static string Texto(string fichero) => File.ReadAllText(fichero);

    private static string Relativa(string fichero) => Path.GetRelativePath(RaizDelRepositorio(), fichero).Replace('\\', '/');

    private static IEnumerable<string> FicherosDeCodigo() =>
        Directory.EnumerateFiles(Path.Combine(RaizDelRepositorio(), "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") &&
                        !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"));

    private static string RaizDelRepositorio()
    {
        var actual = new DirectoryInfo(AppContext.BaseDirectory);

        while (actual is not null && !File.Exists(Path.Combine(actual.FullName, "CaeManager.slnx")))
            actual = actual.Parent;

        return actual?.FullName ?? throw new InvalidOperationException(
            "No se encontró CaeManager.slnx subiendo desde " + AppContext.BaseDirectory +
            " — este test necesita el árbol fuente del repositorio.");
    }
}
