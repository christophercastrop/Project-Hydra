using System.Text.RegularExpressions;
using CaeManager.Architecture.Tests.Soporte;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit.Abstractions;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Issue #2001: el registro de lecturas en Sesión Privilegiada solo es duradero en autocommit. La
/// guarda contra una transacción abierta está en RegistroLecturaSesionPrivilegiada, que solo ve la
/// transacción de EF (<c>Database.CurrentTransaction</c>) y la ambiente
/// (<c>Transaction.Current</c>). Una transacción abierta por SQL crudo, o con BeginTransaction
/// directamente sobre la conexión sin pasar por EF, no la ve ni el servicio ni la función de
/// PostgreSQL (con el protocolo extendido, statement_timestamp() no coincide con
/// transaction_timestamp() ni en autocommit, así que la función no puede distinguirla).
///
/// Este trinquete cierra esas dos vías en <c>src</c>:
/// <list type="bullet">
/// <item>ninguna cadena (literal, interpolada o cruda) contiene en código SQL una sentencia
/// <c>BEGIN</c> o <c>START TRANSACTION</c>; mira todas las cadenas, no solo las que se pasan en la
/// misma línea a ExecuteSqlRaw, ExecuteSqlInterpolated, SqlQuery o CommandText, para que también
/// cuente una constante que se pasa después; y las mira en Debug y en Release, para que tampoco
/// se escape la que vive bajo <c>#if DEBUG</c> o bajo su <c>#else</c> (y también sin símbolos, como
/// antes);</item>
/// <item>BeginTransaction y BeginTransactionAsync solo resuelven, según el modelo semántico de Roslyn
/// sobre el proyecto compilado en memoria, a <c>DatabaseFacade</c> de EF o a sus extensiones
/// relacionales (que fijan <c>CurrentTransaction</c>), y EnlistTransaction no se llama, salvo la lista
/// cerrada; no se mira el nombre del receptor, que una variable puede imitar;</item>
/// <item>en los <c>.razor</c>, fuera de comentarios, ni esos métodos ni cadenas (también crudas y
/// multilínea, interpoladas con cadenas en sus huecos, y con cualquier terminador de línea de C#)
/// con SQL de transacción; las localiza <see cref="EscanerDeCadenasEnRazor"/> con el léxico de
/// Roslyn y no con una expresión regular (#2113);</item>
/// <item>ninguna concatenación de constantes (<c>"BEG" + "IN;"</c>, <c>A + B</c>, una interpolada
/// con huecos constantes) de <c>src</c> forma una sentencia de transacción, según el valor
/// constante que calcula Roslyn en el proyecto compilado (#2113);</item>
/// <item>ninguna rama de <c>#if</c>, <c>#elif</c> o <c>#else</c> de <c>src</c> queda sin tomarse en
/// Debug ni en Release (las dos configuraciones que compila el análisis semántico): lo que solo
/// existe bajo otro símbolo, bajo <c>#if false</c>, bajo una <c>#else</c> inalcanzable o bajo
/// <c>#if !TRACE</c> no lo ve ese análisis, así que su sola existencia hace fallar el trinquete (#2113).</item>
/// </list>
///
/// Límites conocidos: el trinquete es léxico y constante. No ve una transacción cuyo texto se arma
/// en tiempo de ejecución (<c>string.Concat</c>, <c>string.Join</c>, <c>string.Format</c>, variables
/// locales, una concatenación con un operando que no es constante), ni en un .razor la concatenación
/// de constantes nombradas o con huecos (solo une cadenas literales contiguas). En un .razor, una
/// comilla suelta del marcado en la misma línea que el código puede desalinear la cadena de esa
/// línea (el recorrido sigue en la comilla siguiente al literal, no desde las interiores). La unión
/// con la expresión anterior no lo mitiga: lee igual ese desalineamiento. Es un límite que ya existía.
/// </summary>
public class SinTransaccionesFueraDeEfTests(ITestOutputHelper salida)
{
    /// <summary>
    /// Cadenas que pueden abrir una transacción por SQL crudo, como «ruta relativa a src:línea».
    /// Vacía: medido al crearla, ninguna lo hace.
    /// </summary>
    private static readonly HashSet<string> CadenasPermitidas = [];

    /// <summary>
    /// Ficheros que pueden abrir una transacción sobre la conexión sin EF, con su motivo. Medido al
    /// crearla: solo este uso en src.
    /// </summary>
    private static readonly Dictionary<string, string> ConexionesPermitidas = new()
    {
        ["CaeManager.Infrastructure/Persistence/Migraciones/TransicionLineaBaseCompactada.cs"] =
            "Transición de la línea base al arrancar: su propia NpgsqlConnection con la cadena del " +
            "propietario de las migraciones, sin DbContext ni Sesión Privilegiada, para reescribir " +
            "__EFMigrationsHistory bajo un candado consultivo.",
    };

    private static readonly HashSet<string> MetodosDeTransaccion = ["BeginTransaction", "BeginTransactionAsync", "EnlistTransaction"];

    [Fact]
    public void Ninguna_cadena_de_src_abre_una_transaccion_por_SQL_crudo()
    {
        var cadenasVistas = 0;
        var infractoras = new List<string>();
        foreach (var (relativa, fuente) in FicherosDeSrc())
        {
            foreach (var (linea, texto) in Cadenas(fuente))
            {
                cadenasVistas++;
                var ubicacion = $"{relativa}:{linea}";
                if (AbreTransaccion(texto) && !CadenasPermitidas.Contains(ubicacion))
                    infractoras.Add(ubicacion);
            }
        }

        cadenasVistas.Should().BeGreaterThan(1000, "el instrumento tiene que ver las cadenas de src");
        infractoras.Should().BeEmpty(
            "una transacción abierta por SQL crudo no la ve la guarda del registro de lecturas en Sesión " +
            "Privilegiada; abre la transacción con Database.BeginTransaction de EF");
    }

    [Fact]
    public void Nadie_en_src_abre_una_transaccion_sobre_la_conexion_sin_pasar_por_EF()
    {
        var src = Path.Combine(BuscarRaizDelRepositorio(), "src");
        var ficheros = FicherosDeSrc().ToList();
        var infractoras = new SortedSet<string>(StringComparer.Ordinal);
        var permitidasUsadas = new HashSet<string>();
        var yaAnalizados = new Dictionary<string, List<(string Relativa, int Linea, TipoDeLlamada Tipo, string Simbolo)>>();

        // Cada configuración del SDK por separado: lo que está bajo #if DEBUG solo existe en una y lo
        // que está bajo #else en la otra. El filtro y la compilación parsean con las mismas opciones.
        foreach (var (configuracion, opciones) in Configuraciones)
        {
            var deEf = 0;

            // Solo se compilan los proyectos con algún fichero que nombre uno de los métodos (en
            // sintaxis, no en comentarios); se compila el proyecto entero para que sus propios
            // tipos resuelvan.
            var porProyecto = ficheros
                .Where(f => PrefiltroDeFuentes.PuedeNombrarAlguno(f.Fuente, MetodosDeTransaccion)
                            && NombraMetodoDeTransaccion(CSharpSyntaxTree.ParseText(f.Fuente, opciones)))
                .GroupBy(f => ProyectoDe(Path.Combine(src, f.Relativa)))
                .ToList();
            porProyecto.Should().NotBeEmpty("src abre transacciones de EF, y el instrumento tiene que verlas");

            foreach (var proyecto in porProyecto)
            {
                // Un proyecto sin compilación condicional es el mismo programa en las dos configuraciones: se compila una vez.
                if (!yaAnalizados.TryGetValue(proyecto.Key, out var llamadas) || TieneCompilacionCondicional(proyecto.Key))
                {
                    var (compilacion, arboles) = CompilacionDelProyecto(proyecto.Key, opciones);
                    var relevantes = proyecto.Select(f => Path.GetFullPath(Path.Combine(src, f.Relativa))).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    llamadas = arboles.Where(a => relevantes.Contains(Path.GetFullPath(a.FilePath)))
                        .SelectMany(a => LlamadasDeTransaccion(compilacion, a)
                            .Select(l => (Path.GetRelativePath(src, a.FilePath).Replace('\\', '/'), l.Linea, l.Tipo, l.Simbolo)))
                        .ToList();
                    yaAnalizados[proyecto.Key] = llamadas;
                }

                foreach (var (relativa, linea, tipo, simbolo) in llamadas)
                {
                    if (tipo == TipoDeLlamada.DeEf)
                    {
                        deEf++;
                        continue;
                    }

                    if (tipo == TipoDeLlamada.FueraDeEf && ConexionesPermitidas.ContainsKey(relativa))
                        permitidasUsadas.Add(relativa);
                    else
                        infractoras.Add($"{configuracion} {relativa}:{linea} {tipo} {simbolo}");
                }
            }

            salida.WriteLine($"{configuracion}: proyectos compilados: {porProyecto.Count}; llamadas de EF: {deEf}");
            deEf.Should().BeGreaterThan(5, $"el instrumento tiene que resolver las transacciones de EF de src en {configuracion}");
        }

        salida.WriteLine($"Fuera de EF en la lista cerrada: {permitidasUsadas.Count}; infractoras: {infractoras.Count}");
        infractoras.Should().BeEmpty(
            "una transacción abierta sobre la conexión no fija Database.CurrentTransaction y la guarda del " +
            "registro de lecturas en Sesión Privilegiada no la ve; ábrela con Database.BeginTransaction de EF " +
            "(y una llamada que no resuelve tampoco se da por buena)");
        permitidasUsadas.Should().BeEquivalentTo(ConexionesPermitidas.Keys,
            "una excepción de la lista cerrada que ya no se usa se quita de la lista");
    }

    /// <summary>
    /// En los <c>.razor</c> de <c>src</c>, fuera de comentarios, no aparece BeginTransaction ni
    /// EnlistTransaction, y ninguna cadena entre comillas abre una transacción por SQL. Medido al
    /// crearla: ninguna aparición en los .razor de src.
    /// </summary>
    [Fact]
    public void Ningun_razor_de_src_abre_transacciones()
    {
        var src = Path.Combine(BuscarRaizDelRepositorio(), "src");
        var razor = Directory.EnumerateFiles(src, "*.razor", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                        && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .ToList();
        razor.Should().HaveCountGreaterThan(100, "el instrumento tiene que recorrer los .razor de src");

        var infractoras = new List<string>();
        var cadenasVistas = 0;
        foreach (var fichero in razor)
        {
            var relativa = Path.GetRelativePath(src, fichero).Replace('\\', '/');
            var (nombres, cadenas) = TransaccionesEnRazor(File.ReadAllText(fichero));
            cadenasVistas += cadenas.Total;
            infractoras.AddRange(nombres.Concat(cadenas.Infractoras).Select(linea => $"{relativa}:{linea}"));
        }

        salida.WriteLine($".razor: {razor.Count}; cadenas vistas: {cadenasVistas}; infractoras: {infractoras.Count}");
        cadenasVistas.Should().BeGreaterThan(1000, "el instrumento tiene que ver las cadenas de los .razor");
        infractoras.Should().BeEmpty("un componente no abre transacciones: ni sobre la conexión ni por SQL crudo");
    }

    private static readonly Regex NombreDeTransaccionEnRazor = new(@"\b(BeginTransaction|BeginTransactionAsync|EnlistTransaction)\b", RegexOptions.Compiled);

    /// <summary>
    /// La expresión de antes de reconocer las crudas: solo normales y verbatim. Un .razor no dice
    /// dónde acaba el marcado y empieza el C#, así que unas comillas del marcado pueden casar con
    /// otras y tragarse un bloque <c>@code</c> entero; para que eso nunca oculte lo que ya se
    /// detectaba, sus infractoras se suman siempre a las de <see cref="EscanerDeCadenasEnRazor"/>.
    /// </summary>
    private static readonly Regex CadenaEnRazorAnterior = new(@"@""(?:[^""]|"""")*""|""(?:[^""\\\r\n]|\\.)*""", RegexOptions.Compiled);

    /// <summary>
    /// El número de línea (desde 1) del índice dado, con los terminadores de línea de C#: LF, CRLF,
    /// CR solo, NEL, LS y PS. Contar solo LF dejaba un fichero con CR solo en una única línea.
    /// </summary>
    private static int LineaDe(string texto, int indice)
    {
        var linea = 1;
        for (var i = 0; i < indice; i++)
        {
            var c = texto[i];
            if (c == '\n' || ("\u0085\u2028\u2029".Contains(c)) || (c == '\r' && (i + 1 >= texto.Length || texto[i + 1] != '\n')))
                linea++;
        }

        return linea;
    }

    /// <summary>
    /// Las líneas de un .razor, sin sus comentarios, que nombran un método de transacción, y las de
    /// las cadenas (normales, verbatim, interpoladas o crudas, también multilínea; la línea es la de
    /// su apertura) que abren una transacción por SQL, o cuya concatenación con las contiguas la
    /// abre (<c>"BEG" + "IN;"</c>). Las cadenas las localiza <see cref="EscanerDeCadenasEnRazor"/>;
    /// el valor de cada una lo da Roslyn, que resuelve escapes, huecos (también las cadenas de dentro
    /// de un hueco) y la sangría de las crudas, y además se examina su texto decodificado entre los
    /// delimitadores, por si Roslyn no la reconoce. Las infractoras son la unión con las de
    /// <see cref="InfractorasEnRazorAnteriores"/>: detecta siempre un superconjunto de lo que
    /// detectaba la expresión anterior. El total cuenta las cadenas del recorrido principal.
    /// </summary>
    internal static (List<int> Nombres, (int Total, List<int> Infractoras) Cadenas) TransaccionesEnRazor(string fuente)
    {
        var limpio = LimpiadorDeComentarios.Quitar(fuente, razor: true);

        var nombres = NombreDeTransaccionEnRazor.Matches(limpio).Select(m => LineaDe(limpio, m.Index)).ToList();
        var cadenas = EscanerDeCadenasEnRazor.Escanear(limpio);
        var infractoras = cadenas
            .Where(c => ValoresDeCadenaEnRazor(limpio.Substring(c.Inicio, c.Longitud)).Any(AbreTransaccion))
            .Select(c => LineaDe(limpio, c.Inicio))
            .Concat(ConcatenacionesInfractorasEnRazor(limpio, cadenas))
            .Concat(InfractorasEnRazorAnteriores(limpio))
            .Distinct()
            .Order()
            .ToList();
        return (nombres, (cadenas.Count(c => !c.EsDeInterior), infractoras));
    }

    /// <summary>
    /// Las líneas donde una racha de cadenas unidas solo por <c>+</c> (y blancos o paréntesis) forma,
    /// juntas, una sentencia de transacción. Una racha termina en cualquier otra cosa: un operando que
    /// no es cadena, una coma.
    /// </summary>
    private static IEnumerable<int> ConcatenacionesInfractorasEnRazor(string limpio, IReadOnlyList<EscanerDeCadenasEnRazor.Cadena> cadenas)
    {
        // Todas las cadenas, también las que salen de reescanear el interior de una cruda multilínea:
        // las que se solapan no se unen (el siguiente empieza antes de que acabe el anterior).
        var principales = cadenas.OrderBy(c => c.Inicio).ToList();
        for (var i = 0; i < principales.Count; i++)
        {
            var valor = ValoresDeCadenaEnRazor(limpio.Substring(principales[i].Inicio, principales[i].Longitud)).First();
            var j = i;
            while (j + 1 < principales.Count && UnidasPorMas(limpio, principales[j], principales[j + 1]))
            {
                j++;
                valor += ValoresDeCadenaEnRazor(limpio.Substring(principales[j].Inicio, principales[j].Longitud)).First();
            }

            if (j > i && AbreTransaccion(valor))
                yield return LineaDe(limpio, principales[i].Inicio);
            i = j;
        }
    }

    private static readonly Regex SoloUnMas = new(@"^[\s()]*\+[\s()]*$", RegexOptions.Compiled);

    private static bool UnidasPorMas(string limpio, EscanerDeCadenasEnRazor.Cadena anterior, EscanerDeCadenasEnRazor.Cadena siguiente)
    {
        var finAnterior = anterior.Inicio + anterior.Longitud;
        return siguiente.Inicio > finAnterior && SoloUnMas.IsMatch(limpio.AsSpan(finAnterior, siguiente.Inicio - finAnterior));
    }

    /// <summary>
    /// Lo que detectaba el analizador anterior sobre un .razor ya sin comentarios: cadenas normales
    /// y verbatim de una expresión que no conoce las crudas, decodificadas como entonces.
    /// </summary>
    internal static IEnumerable<int> InfractorasEnRazorAnteriores(string limpio) =>
        CadenaEnRazorAnterior.Matches(limpio)
            .Where(m => AbreTransaccion(m.Value.StartsWith('@')
                ? m.Value[2..^1].Replace("\"\"", "\"")
                : Regex.Unescape(m.Value[1..^1])))
            .Select(m => LineaDe(limpio, m.Index));

    private static readonly CSharpParseOptions OpcionesDeLiteral = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview);

    /// <summary>El valor de una cadena de un .razor según Roslyn, y su texto decodificado entre los delimitadores.</summary>
    private static IEnumerable<string> ValoresDeCadenaEnRazor(string literal)
    {
        var raiz = CSharpSyntaxTree.ParseText($"class C {{ object x = {literal}\n; }}", OpcionesDeLiteral).GetRoot();
        foreach (var (_, _, texto) in CadenasDe(raiz))
            yield return texto;
        yield return TextoDecodificado(literal);
    }

    /// <summary>
    /// El texto de una cadena entre sus delimitadores, sin Roslyn: la cruda, tal cual entre sus
    /// comillas (no tiene escapes); la verbatim, con sus comillas dobles reducidas a una; la normal,
    /// con sus escapes resueltos. Los huecos de una interpolada quedan como texto.
    /// </summary>
    private static string TextoDecodificado(string literal)
    {
        var sinPrefijo = literal.TrimStart('$');
        if (sinPrefijo.StartsWith("\"\"\"", StringComparison.Ordinal))
        {
            var comillas = sinPrefijo.Length - sinPrefijo.TrimStart('"').Length;
            return sinPrefijo[comillas..^comillas];
        }

        if (sinPrefijo.StartsWith('@') || literal.StartsWith('@'))
            return sinPrefijo.TrimStart('@').TrimStart('$')[1..^1].Replace("\"\"", "\"");

        return Regex.Unescape(sinPrefijo[1..^1]);
    }

    private static IEnumerable<(string Relativa, string Fuente)> FicherosDeSrc()
    {
        var src = Path.Combine(BuscarRaizDelRepositorio(), "src");
        var separador = Path.DirectorySeparatorChar;
        var ficheros = Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{separador}obj{separador}", StringComparison.Ordinal)
                        && !f.Contains($"{separador}bin{separador}", StringComparison.Ordinal))
            .ToList();
        ficheros.Should().HaveCountGreaterThan(500, "el instrumento tiene que recorrer src entero");
        return ficheros.Select(f => (Path.GetRelativePath(src, f).Replace('\\', '/'), File.ReadAllText(f)));
    }

    /// <summary>
    /// Las cadenas de un fichero C#, con su línea; los huecos de una interpolada cuentan como un valor.
    /// Se parsea con las opciones de cada configuración (las mismas del análisis semántico), para que
    /// una cadena bajo <c>#if DEBUG</c> o bajo su <c>#else</c> también se examine; cada cadena sale una
    /// sola vez aunque exista en varias. Además se parsea sin símbolos, como antes, para no perder la
    /// rama que solo existe sin ellos (<c>#if !TRACE</c>, <c>#elif !NET</c>).
    /// </summary>
    internal static IEnumerable<(int Linea, string Texto)> Cadenas(string fuente)
    {
        var vistas = new HashSet<int>();
        foreach (var opciones in OpcionesQueCambianElArbol(fuente))
        {
            foreach (var cadena in CadenasDe(CSharpSyntaxTree.ParseText(fuente, opciones).GetRoot()))
            {
                if (vistas.Add(cadena.Inicio))
                    yield return (cadena.Linea, cadena.Texto);
            }
        }
    }

    /// <summary>
    /// Debug, Release y sin símbolos; un fuente sin compilación condicional da el mismo árbol en las tres y se analiza una vez.
    /// </summary>
    internal static IEnumerable<CSharpParseOptions> OpcionesQueCambianElArbol(string fuente) =>
        PrefiltroDeFuentes.TieneCompilacionCondicional(fuente)
            ? Configuraciones.Select(c => c.Opciones).Append(CSharpParseOptions.Default)
            : [Configuraciones[0].Opciones];

    private static IEnumerable<(int Inicio, int Linea, string Texto)> CadenasDe(SyntaxNode raiz)
    {
        foreach (var nodo in raiz.DescendantNodes())
        {
            string? texto = nodo switch
            {
                LiteralExpressionSyntax l when l.IsKind(SyntaxKind.StringLiteralExpression)
                                               || l.IsKind(SyntaxKind.Utf8StringLiteralExpression) => l.Token.ValueText,
                InterpolatedStringExpressionSyntax i => string.Concat(i.Contents.Select(c => c switch
                {
                    InterpolatedStringTextSyntax t => t.TextToken.ValueText,
                    _ => " valor ",
                })),
                _ => null,
            };
            if (texto is not null)
                yield return (nodo.SpanStart, nodo.GetLocation().GetLineSpan().StartLinePosition.Line + 1, texto);
        }
    }

    internal enum TipoDeLlamada { DeEf, FueraDeEf, SinResolver }

    /// <summary>Los tipos de EF cuyo BeginTransaction fija <c>Database.CurrentTransaction</c>.</summary>
    private static readonly HashSet<string> TiposDeTransaccionDeEf =
    [
        "Microsoft.EntityFrameworkCore.Infrastructure.DatabaseFacade",
        "Microsoft.EntityFrameworkCore.RelationalDatabaseFacadeExtensions",
    ];

    private static bool NombraMetodoDeTransaccion(SyntaxTree arbol) =>
        arbol.GetRoot().DescendantNodes().OfType<SimpleNameSyntax>().Any(n => MetodosDeTransaccion.Contains(n.Identifier.ValueText));

    /// <summary>
    /// Cada nombre BeginTransaction, BeginTransactionAsync o EnlistTransaction de un árbol (invocación,
    /// grupo de métodos o llamada estática), clasificado por el SÍMBOLO que resuelve el modelo
    /// semántico y no por el nombre del receptor: es de EF solo si el método pertenece a
    /// <c>DatabaseFacade</c> o a las extensiones relacionales de EF (y no es EnlistTransaction). Un
    /// nombre que no resuelve a un único método cuenta como SinResolver, que tampoco se da por bueno.
    /// </summary>
    internal static IEnumerable<(int Linea, TipoDeLlamada Tipo, string Simbolo)> LlamadasDeTransaccion(
        CSharpCompilation compilacion, SyntaxTree arbol)
    {
        var modelo = compilacion.GetSemanticModel(arbol);
        foreach (var nombre in arbol.GetRoot().DescendantNodes().OfType<SimpleNameSyntax>())
        {
            if (!MetodosDeTransaccion.Contains(nombre.Identifier.ValueText))
                continue;

            var linea = nombre.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
            if (modelo.GetSymbolInfo(nombre).Symbol is not IMethodSymbol metodo)
            {
                var candidatos = string.Join(", ", modelo.GetSymbolInfo(nombre).CandidateSymbols.Select(s => s.ToDisplayString()));
                yield return (linea, TipoDeLlamada.SinResolver, candidatos);
                continue;
            }

            var declarado = metodo.ReducedFrom ?? metodo;
            var tipo = declarado.ContainingType?.ToDisplayString() ?? "";
            yield return (linea,
                TiposDeTransaccionDeEf.Contains(tipo) && declarado.Name != "EnlistTransaction" ? TipoDeLlamada.DeEf : TipoDeLlamada.FueraDeEf,
                declarado.ToDisplayString());
        }
    }

    /// <summary>
    /// Las dos configuraciones: Debug (DEBUG y TRACE) y Release (TRACE, y RELEASE por si algún fuente
    /// lo usa), sobre los símbolos de net10.0. Se analizan las dos para que nada se esconda tras un
    /// <c>#if DEBUG</c> ni tras su <c>#else</c>.
    /// </summary>
    internal static readonly IReadOnlyList<(string Nombre, CSharpParseOptions Opciones)> Configuraciones =
    [
        ("Debug", OpcionesDeAnalisis("DEBUG", "TRACE")),
        ("Release", OpcionesDeAnalisis("RELEASE", "TRACE")),
    ];

    private static CSharpParseOptions OpcionesDeAnalisis(params string[] simbolosDeConfiguracion) => CSharpParseOptions.Default
        .WithLanguageVersion(LanguageVersion.Preview)
        .WithPreprocessorSymbols((string[])
        [
            "NET", "NETCOREAPP", "NET10_0",
            .. Enumerable.Range(5, 6).Select(v => $"NET{v}_0_OR_GREATER"),
            "NETCOREAPP1_0_OR_GREATER", "NETCOREAPP1_1_OR_GREATER", "NETCOREAPP2_0_OR_GREATER",
            "NETCOREAPP2_1_OR_GREATER", "NETCOREAPP2_2_OR_GREATER", "NETCOREAPP3_0_OR_GREATER", "NETCOREAPP3_1_OR_GREATER",
            .. simbolosDeConfiguracion,
        ]);

    /// <summary>
    /// Los usings implícitos de Microsoft.NET.Sdk (ImplicitUsings=enable en Directory.Build.props) más los
    /// <c>&lt;Using Include&gt;</c> del propio .csproj.
    /// </summary>
    private static SyntaxTree UsingsGlobales(string csproj, CSharpParseOptions opciones)
    {
        var espacios = new List<string>
        {
            "System", "System.Collections.Generic", "System.IO", "System.Linq", "System.Net.Http",
            "System.Threading", "System.Threading.Tasks",
        };
        espacios.AddRange(Regex.Matches(File.ReadAllText(csproj), @"<Using\s+Include=""(?<n>[^""]+)""\s*/>")
            .Select(m => m.Groups["n"].Value));
        return CSharpSyntaxTree.ParseText(
            string.Concat(espacios.Distinct().Select(e => $"global using global::{e};\n")), opciones, path: "UsingsGlobales.g.cs");
    }

    /// <summary>
    /// Referencias de metadatos: los ensamblados de la plataforma (TRUSTED_PLATFORM_ASSEMBLIES) y los
    /// de la carpeta de salida de este proyecto de tests, que referencia los proyectos de src y, con
    /// ellos, EF Core y Npgsql. Sin duplicados por nombre y solo ficheros con metadatos .NET.
    /// </summary>
    private static readonly Lazy<IReadOnlyList<(string Nombre, MetadataReference Referencia)>> Referencias = new(() =>
    {
        var plataforma = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        var locales = Directory.EnumerateFiles(AppContext.BaseDirectory, "*.dll");
        return plataforma.Concat(locales)
            .Where(TieneMetadatos)
            .GroupBy(f => Path.GetFileNameWithoutExtension(f), StringComparer.OrdinalIgnoreCase)
            .Select(g => (g.Key, (MetadataReference)MetadataReference.CreateFromFile(g.First())))
            .ToList();
    });

    private static bool TieneMetadatos(string fichero)
    {
        try
        {
            using var lector = new System.Reflection.PortableExecutable.PEReader(File.OpenRead(fichero));
            return lector.HasMetadata;
        }
        catch (BadImageFormatException)
        {
            return false;
        }
    }

    private static string ProyectoDe(string fichero)
    {
        var directorio = new DirectoryInfo(Path.GetDirectoryName(fichero)!);
        while (directorio is not null && directorio.GetFiles("*.csproj").Length == 0)
            directorio = directorio.Parent;
        directorio.Should().NotBeNull($"{fichero} tiene que pertenecer a un proyecto");
        return directorio!.GetFiles("*.csproj").Single().FullName;
    }

    /// <summary>
    /// Compila en memoria todos los .cs de un proyecto de src (sin obj ni bin) con sus usings
    /// globales, contra las referencias de metadatos menos el ensamblado del propio proyecto, para que
    /// sus tipos se resuelvan desde el fuente. Los generadores de código no corren: lo que solo
    /// existe generado no resuelve, y una llamada de transacción que dependa de ello sale como
    /// SinResolver y hace fallar el trinquete, nunca pasar.
    /// </summary>
    private static (CSharpCompilation Compilacion, IReadOnlyList<SyntaxTree> Arboles) CompilacionDelProyecto(
        string csproj, CSharpParseOptions opciones)
    {
        var arboles = FuentesDelProyecto(csproj)
            .Select(f => CSharpSyntaxTree.ParseText(File.ReadAllText(f), opciones, path: f))
            .ToList();
        var ensamblado = Path.GetFileNameWithoutExtension(csproj);
        var compilacion = CSharpCompilation.Create(
            ensamblado + ".AnalisisDeTransacciones",
            [.. arboles, UsingsGlobales(csproj, opciones)],
            Referencias.Value.Where(r => !string.Equals(r.Nombre, ensamblado, StringComparison.OrdinalIgnoreCase)).Select(r => r.Referencia),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable, allowUnsafe: true));
        return (compilacion, arboles);
    }

    private static IEnumerable<string> FuentesDelProyecto(string csproj)
    {
        var separador = Path.DirectorySeparatorChar;
        return Directory.EnumerateFiles(Path.GetDirectoryName(csproj)!, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{separador}obj{separador}", StringComparison.Ordinal)
                        && !f.Contains($"{separador}bin{separador}", StringComparison.Ordinal));
    }

    /// <summary>Si algún fuente del proyecto puede compilar distinto en Debug y en Release.</summary>
    private static bool TieneCompilacionCondicional(string csproj) =>
        FuentesDelProyecto(csproj).Any(f => PrefiltroDeFuentes.TieneCompilacionCondicional(File.ReadAllText(f)));

    /// <summary>Compilación de un fuente suelto contra las mismas referencias, para los casos del detector.</summary>
    internal static (CSharpCompilation Compilacion, SyntaxTree Arbol) CompilacionDeEjemplo(string fuente, CSharpParseOptions? opciones = null)
    {
        var arbol = CSharpSyntaxTree.ParseText(fuente, opciones ?? Configuraciones[0].Opciones, path: "Ejemplo.cs");
        var compilacion = CSharpCompilation.Create(
            "Ejemplo",
            [arbol],
            Referencias.Value.Select(r => r.Referencia),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        return (compilacion, arbol);
    }

    private static readonly Regex InicioDeTransaccion = new(
        @"^(BEGIN(\s+(TRANSACTION|WORK|ISOLATION|READ|NOT|DEFERRABLE)\b.*)?|START\s+TRANSACTION\b.*)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline);

    /// <summary>
    /// Si alguna sentencia del texto es <c>BEGIN</c> o <c>START TRANSACTION</c> en código, según el
    /// escáner léxico compartido: fuera de comentarios, literales, identificadores entre comillas y
    /// cadenas con dólar (los cuerpos <c>AS $$ … $$</c> de plpgsql, donde <c>BEGIN</c> abre un bloque
    /// y no una transacción, son cadenas con dólar).
    /// </summary>
    internal static bool AbreTransaccion(string sql) =>
        EscanerSql.SoloCodigo(sql).Split(';').Any(sentencia => InicioDeTransaccion.IsMatch(sentencia.Trim()));

    [Theory]
    [InlineData("BEGIN;")]
    [InlineData("begin")]
    [InlineData("  Begin ; SELECT app_registrar_actividad_soporte_por_sesion(1, 2, 3, 4)")]
    [InlineData("BEGIN TRANSACTION ISOLATION LEVEL READ COMMITTED;")]
    [InlineData("BEGIN WORK")]
    [InlineData("begin isolation level serializable")]
    [InlineData("START TRANSACTION;")]
    [InlineData("start transaction read only")]
    [InlineData("SET x.y = '1'; BEGIN; SELECT 1;")]
    [InlineData("SELECT 1; -- comentario\nBEGIN;")]
    [InlineData("SELECT 1; -- comentario\rBEGIN;")]
    [InlineData("DO $$ BEGIN PERFORM 1; END $$; BEGIN;")]
    [InlineData("SELECT '$$'; BEGIN;")]
    [InlineData("SELECT \"a$$b\"; BEGIN;")]
    [InlineData("SELECT 1 /* $$ */; BEGIN;")]
    public void El_detector_ve_una_transaccion_abierta_por_SQL(string sql) =>
        AbreTransaccion(sql).Should().BeTrue();

    [Theory]
    [InlineData("DO $$ BEGIN PERFORM 1; END $$;")]
    [InlineData("CREATE FUNCTION f() RETURNS int AS $f$ DECLARE x int; BEGIN RETURN 1; END $f$ LANGUAGE plpgsql;")]
    [InlineData("CREATE FUNCTION f() RETURNS int LANGUAGE plpgsql AS $$\nDECLARE\n  v int;\nBEGIN\n  RETURN 1;\nEND;\n$$;")]
    [InlineData("SELECT $x$ BEGIN; $x$;")]
    [InlineData("SELECT $á$; BEGIN; $á$;")]
    [InlineData("SELECT $año_1$; BEGIN; $año_1$;")]
    [InlineData("SELECT 'BEGIN;'")]
    [InlineData("SELECT E'\\'; BEGIN; '")]
    [InlineData("SELECT \"BEGIN\"")]
    [InlineData("SELECT 1; \"BEGIN\";")]
    [InlineData("-- BEGIN;\nSELECT 1")]
    [InlineData("/* BEGIN; /* START TRANSACTION; */ */ SELECT 1")]
    [InlineData("-----BEGIN CERTIFICATE-----")]
    [InlineData("Begin import")]
    [InlineData("SELECT set_config('app.contexto', @contexto, false);")]
    [InlineData("COMMIT;")]
    public void El_detector_no_confunde_bloques_plpgsql_comentarios_literales_ni_identificadores(string sql) =>
        AbreTransaccion(sql).Should().BeFalse();

    [Fact]
    public void El_detector_ve_las_cadenas_de_cualquier_forma_en_el_codigo()
    {
        const string fuente = """"
            class C
            {
                const string Inicio = "begin";
                void F(DbContext db, DbCommand cmd, int x)
                {
                    db.Database.ExecuteSqlRaw("BEGIN;");
                    db.Database.ExecuteSqlInterpolated($"START TRANSACTION; SELECT {x}");
                    cmd.CommandText = $$"""
                        BEGIN ISOLATION LEVEL SERIALIZABLE;
                        """;
                    db.Database.SqlQuery<string>($"SELECT f({x})");
                }
            }
            """";

        var cadenas = Cadenas(fuente).ToList();
        cadenas.Where(c => AbreTransaccion(c.Texto)).Select(c => c.Linea).Should().Equal(3, 6, 7, 8);
        cadenas.Should().Contain(c => c.Linea == 11 && !AbreTransaccion(c.Texto), "una consulta sin BEGIN no cuenta");
    }

    [Fact]
    public void El_detector_distingue_la_transaccion_de_EF_de_la_abierta_sobre_la_conexion()
    {
        const string fuente = """
            using System;
            using System.Data;
            using System.Data.Common;
            using System.Threading.Tasks;
            using System.Transactions;
            using Microsoft.EntityFrameworkCore;
            using Npgsql;
            using IsolationLevel = System.Data.IsolationLevel;

            class C
            {
                async Task F(DbContext dbContext, NpgsqlConnection npgsql, IDbConnection idb, Transaction t)
                {
                    await using var a = await dbContext.Database.BeginTransactionAsync();
                    using var b = dbContext.Database.BeginTransaction(IsolationLevel.ReadCommitted);
                    using var c = RelationalDatabaseFacadeExtensions.BeginTransaction(dbContext.Database, IsolationLevel.Serializable);
                    var fachada = dbContext.Database; using var d = fachada.BeginTransaction();
                    var Database = dbContext.Database.GetDbConnection(); await using var e = await Database.BeginTransactionAsync();
                    using var f = dbContext.Database.GetDbConnection().BeginTransaction();
                    await using var g = await npgsql.BeginTransactionAsync();
                    using var h = idb.BeginTransaction();
                    using var i = npgsql?.BeginTransaction();
                    npgsql.EnlistTransaction(t);
                    dbContext.Database.EnlistTransaction(t);
                    Func<IsolationLevel, NpgsqlTransaction> j = npgsql.BeginTransaction;
                    Falso.Database.BeginTransaction();
                    desconocido.BeginTransaction();
                }
            }

            static class Falso
            {
                public static class Database
                {
                    public static void BeginTransaction() { }
                }
            }
            """;

        var (compilacion, arbol) = CompilacionDeEjemplo(fuente);
        var llamadas = LlamadasDeTransaccion(compilacion, arbol).ToList();

        llamadas.Where(l => l.Tipo == TipoDeLlamada.DeEf).Select(l => l.Linea).Should().Equal(
            [14, 15, 16, 17], "la fachada Database de EF, también por variable o con la extensión llamada como estática");
        llamadas.Where(l => l.Tipo == TipoDeLlamada.FueraDeEf).Select(l => l.Linea).Should().Equal(
            [18, 19, 20, 21, 22, 23, 24, 25, 26],
            "una variable llamada Database que es la conexión, la conexión de EF, Npgsql, IDbConnection, el acceso " +
            "condicional, EnlistTransaction (también el de EF), el grupo de métodos y un tipo propio llamado Database");
        llamadas.Where(l => l.Tipo == TipoDeLlamada.SinResolver).Select(l => l.Linea).Should().Equal(
            [27], "lo que no resuelve no se da por bueno");
    }

    /// <summary>
    /// Una transacción sobre la conexión escondida tras <c>#if DEBUG</c> (o tras su <c>#else</c>) en un
    /// fichero que no nombra esos métodos en ningún otro sitio: el filtro la ve en la configuración
    /// donde existe y la compilación de esa configuración la clasifica como fuera de EF.
    /// </summary>
    [Fact]
    public void El_detector_ve_una_transaccion_escondida_tras_if_DEBUG_o_su_else()
    {
        const string fuente = """
            using System.Data.Common;
            class C
            {
                void F(DbConnection conexion)
                {
                    #if DEBUG
                    conexion.BeginTransaction();
                    #else
                    conexion.BeginTransaction(System.Data.IsolationLevel.Serializable);
                    #endif
                }
            }
            """;

        var vistas = new List<(string Configuracion, int Linea, TipoDeLlamada Tipo)>();
        foreach (var (configuracion, opciones) in Configuraciones)
        {
            var (compilacion, arbol) = CompilacionDeEjemplo(fuente, opciones);
            NombraMetodoDeTransaccion(arbol).Should().BeTrue($"el filtro de {configuracion} tiene que ver el fichero");
            vistas.AddRange(LlamadasDeTransaccion(compilacion, arbol).Select(l => (configuracion, l.Linea, l.Tipo)));
        }

        vistas.Should().Equal(("Debug", 7, TipoDeLlamada.FueraDeEf), ("Release", 9, TipoDeLlamada.FueraDeEf));

        // Sin el símbolo DEBUG (lo que hacía el filtro antes), la rama de Debug no existe para el análisis.
        var sinSimbolos = CSharpSyntaxTree.ParseText(fuente.Replace("#else", "#endif\n#if NUNCA"));
        NombraMetodoDeTransaccion(sinSimbolos).Should().BeFalse("el caso es sensible a los símbolos de preprocesador");
    }

    private const string RazorConMetodosYSql = """
            @page "/x"
            @* await Db.Database.GetDbConnection().BeginTransactionAsync(); "BEGIN;" *@
            <p title="Begin import">Begin</p>
            @code {
                // conexion.BeginTransaction(); "START TRANSACTION"
                /* conexion.EnlistTransaction(t); */
                private async Task F()
                {
                    await conexion.BeginTransactionAsync();
                    await Db.Database.ExecuteSqlRawAsync("BEGIN; SELECT 1");
                    await Db.Database.ExecuteSqlRawAsync(@"START TRANSACTION");
                    await Db.Database.ExecuteSqlRawAsync("SELECT 'BEGIN;'");
                }
            }
            """;

    [Fact]
    public void El_detector_de_razor_ve_metodos_y_SQL_de_transaccion_fuera_de_comentarios()
    {
        var (nombres, cadenas) = TransaccionesEnRazor(RazorConMetodosYSql);

        nombres.Should().Equal([9], "solo la llamada fuera de comentarios");
        cadenas.Infractoras.Should().Equal([10, 11], "las cadenas que abren transacción, normal y verbatim; no la de un literal SQL ni el marcado");
    }

    private const string RazorConCrudas = """"
            @page "/x"
            @code {
                private async Task F(int x)
                {
                    await Db.Database.ExecuteSqlRawAsync("""
                        BEGIN;
                        """);
                    await Db.Database.ExecuteSqlRawAsync($$"""
                        START TRANSACTION; SELECT {{x}}
                        """);
                    await Db.Database.ExecuteSqlRawAsync("""BEGIN ISOLATION LEVEL SERIALIZABLE""");
                    await Db.Database.ExecuteSqlRawAsync("""
                        SELECT "BEGIN;" FROM t;
                        DO $$ BEGIN PERFORM 1; END $$;
                        """);
                    await Db.Database.ExecuteSqlRawAsync(@"SELECT 1");
                }
            }
            """";

    /// <summary>
    /// Issue #2024: las cadenas crudas de C# 11 dentro de un .razor, también multilínea e
    /// interpoladas. La expresión anterior leía <c>"""</c> como una cadena vacía seguida de otra que
    /// no cerraba en la línea, así que no veía las líneas 5 y 8. Sí daba por cadena el
    /// <c>"BEGIN;"</c> de la línea 13, que es texto de la cruda abierta en la línea 12: ese falso
    /// positivo se conserva a propósito, porque las infractoras de la expresión anterior se suman
    /// siempre (ver <see cref="El_detector_de_razor_detecta_un_superconjunto_del_anterior"/>).
    /// </summary>
    [Fact]
    public void El_detector_de_razor_ve_las_cadenas_crudas_multilinea()
    {
        var (_, cadenas) = TransaccionesEnRazor(RazorConCrudas);

        cadenas.Infractoras.Should().Equal([5, 8, 11, 13],
            "las crudas que abren transacción, multilínea, interpolada y de una línea, y lo que ya veía la " +
            "expresión anterior; no la cruda cuyo BEGIN es un bloque plpgsql");
        cadenas.Total.Should().Be(6, "cada cruda es una sola cadena, más la del @page y la verbatim");
    }

    /// <summary>
    /// Unas comillas triples del marcado no abren una cruda que se trague el <c>@code</c> que hay
    /// entre ellas: la expresión anterior veía el <c>"BEGIN;"</c> de la línea 3 y la nueva también;
    /// y como tras <c>"""</c> viene <c>&lt;/p&gt;</c>, no es una apertura de cruda, así que la
    /// cruda multilínea de la línea 4 tampoco queda desemparejada.
    /// </summary>
    private const string RazorConComillasTriplesEnElMarcado = """"
            <p>"""</p>
            @code {
                void F() { Db.Database.ExecuteSqlRaw("BEGIN;"); }
                void G() { Db.Database.ExecuteSqlRaw("""
                    START TRANSACTION;
                    """); }
            }
            <p>"""</p>
            """";

    /// <summary>
    /// Lo mismo cuando las comillas del marcado sí cumplen la gramática de una cruda multilínea
    /// (nada tras las de apertura, las de cierre al empezar la línea): solo la unión con la
    /// expresión anterior lo cierra.
    /// </summary>
    private const string RazorConComillasTriplesQueParecenUnaCruda = """"
            <p>"""
            </p>
            @code {
                void F() { Db.Database.ExecuteSqlRaw("BEGIN;"); }
            }
            """</p>
            """";

    [Fact]
    public void Las_comillas_triples_del_marcado_no_ocultan_un_BEGIN_del_codigo()
    {
        TransaccionesEnRazor(RazorConComillasTriplesEnElMarcado).Cadenas.Infractoras.Should().Equal([3, 4]);
        TransaccionesEnRazor(RazorConComillasTriplesQueParecenUnaCruda).Cadenas.Infractoras.Should().Equal([4]);
    }

    /// <summary>
    /// El valor de una verbatim es <c>SELECT "x; BEGIN; y"</c>: el BEGIN es parte de un identificador
    /// entre comillas, no una sentencia. Examinar el texto sin reducir sus comillas dobles lo daba
    /// por transacción. (La forma <c>@$"…"</c> no va aquí: la expresión anterior ya la leía como dos
    /// cadenas normales y la unión conserva ese falso positivo.)
    /// </summary>
    [Fact]
    public void El_detector_de_razor_decodifica_las_comillas_dobles_de_una_verbatim()
    {
        const string fuente = """"
            @code {
                void F() { Db.Database.ExecuteSqlRaw(@"SELECT ""x; BEGIN; y"""); }
                void G() { Db.Database.ExecuteSqlRaw($@"SELECT ""x; BEGIN; y"""); }
            }
            """";

        var (_, cadenas) = TransaccionesEnRazor(fuente);

        cadenas.Total.Should().Be(2);
        cadenas.Infractoras.Should().BeEmpty("el BEGIN está dentro de un identificador entre comillas");
    }

    /// <summary>
    /// Cada caso con las líneas que detectaba el analizador de origin/main antes de esta PR, fijadas
    /// a mano: si alguien cambia la expresión anterior o su decodificación, la referencia no se mueve
    /// con el código.
    /// </summary>
    public static TheoryData<string, int[]> FuentesRazorDeLosCasos() => new()
    {
        { RazorConMetodosYSql, [10, 11] },
        { RazorConCrudas, [11, 13] },
        { RazorConComillasTriplesEnElMarcado, [3] },
        { RazorConComillasTriplesQueParecenUnaCruda, [4] },
    };

    /// <summary>
    /// La propiedad general: en cada caso, toda línea que detectaba el analizador anterior la detecta
    /// también el nuevo.
    /// </summary>
    [Theory]
    [MemberData(nameof(FuentesRazorDeLosCasos))]
    public void El_detector_de_razor_detecta_un_superconjunto_del_anterior(string fuente, int[] anteriores)
    {
        InfractorasEnRazorAnteriores(LimpiadorDeComentarios.Quitar(fuente, razor: true)).Should().Equal(
            anteriores, "la expresión anterior y su decodificación son la referencia y no cambian");
        TransaccionesEnRazor(fuente).Cadenas.Infractoras.Should().Contain(anteriores);
    }

    /// <summary>
    /// Issue #2025: una cadena bajo <c>#if DEBUG</c> solo existe con el símbolo DEBUG; la de su
    /// <c>#else</c>, solo sin él. Parseando sin símbolos (lo que hacía <see cref="Cadenas"/> antes) la
    /// de la línea 6 no se examinaba.
    /// </summary>
    [Fact]
    public void El_detector_ve_las_cadenas_escondidas_tras_if_DEBUG_o_su_else()
    {
        const string fuente = """
            class C
            {
                void F(System.Data.Common.DbCommand cmd)
                {
            #if DEBUG
                    cmd.CommandText = "BEGIN;";
                    cmd.CommandText = "SELECT 'BEGIN;'";
            #else
                    cmd.CommandText = "START TRANSACTION";
            #endif
                    cmd.CommandText = "SELECT 1";
                }
            }
            """;

        var cadenas = Cadenas(fuente).ToList();

        cadenas.Where(c => AbreTransaccion(c.Texto)).Select(c => c.Linea).Should().BeEquivalentTo(
            new[] { 6, 9 }, "la de #if DEBUG y la de su #else; no el literal SQL que contiene BEGIN");
        cadenas.Select(c => c.Linea).Should().BeEquivalentTo(
            new[] { 6, 7, 9, 11 }, "cada cadena una sola vez, aunque exista en las dos configuraciones");

        CadenasDe(CSharpSyntaxTree.ParseText(fuente).GetRoot()).Select(c => c.Linea).Should().NotContain(
            6, "el caso es sensible a los símbolos de preprocesador");
    }

    /// <summary>
    /// Una rama que solo existe sin símbolos (<c>#if !TRACE</c>, o un <c>#elif !NET</c>) no existe ni
    /// en Debug ni en Release, pero el análisis anterior, que parseaba sin símbolos, sí la veía; se
    /// sigue examinando para no perder nada de lo que ya se detectaba.
    /// </summary>
    [Fact]
    public void El_detector_ve_las_cadenas_que_solo_existen_sin_simbolos()
    {
        const string fuente = """
            class C
            {
                void F(System.Data.Common.DbCommand cmd)
                {
            #if DEBUG
                    cmd.CommandText = "SELECT 1";
            #elif !NET
                    cmd.CommandText = "BEGIN;";
            #endif
            #if !TRACE
                    cmd.CommandText = "START TRANSACTION";
            #endif
                }
            }
            """;

        Cadenas(fuente).Where(c => AbreTransaccion(c.Texto)).Select(c => c.Linea).Should().Equal(8, 11);
    }

    // ── Issue #2113: huecos del trinquete de .razor ─────────────────────────────────────────────
    // Cada caso demuestra con InfractorasEnRazorAnteriores (la referencia fija de origin/main antes
    // de las crudas, que no cambia) que el analizador antiguo no lo veía, y que el actual sí.

    private static string RazorConCodigo(string argumento) =>
        "@code {\n    void F() { Db.Database.ExecuteSqlRaw(" + argumento + "); }\n}";

    /// <summary>Hueco 1: una cadena dentro del hueco de una interpolada desalineaba las comillas.</summary>
    public static TheoryData<string> LiteralesConUnaCadenaEnUnHueco() => new()
    {
        "$\"{Ejecutar(\"BEGIN;\")}\"",
        "$@\"{Ejecutar(\"BEGIN;\")}\"",
        "$\"{(x ? \"BEGIN;\" : \"y\")}\"",
        "$\"a{Ejecutar($\"{x}\", \"START TRANSACTION\")}b\"",
        "$$\"\"\"{{Ejecutar(\"BEGIN;\")}}\"\"\"",
    };

    [Theory]
    [MemberData(nameof(LiteralesConUnaCadenaEnUnHueco))]
    public void El_detector_de_razor_ve_una_cadena_dentro_de_un_hueco_de_una_interpolada(string literal)
    {
        var fuente = RazorConCodigo(literal);

        InfractorasEnRazorAnteriores(LimpiadorDeComentarios.Quitar(fuente, razor: true)).Should().BeEmpty(
            "el analizador anterior emparejaba las comillas del hueco con las de la interpolada");
        TransaccionesEnRazor(fuente).Cadenas.Infractoras.Should().Equal([2]);
    }

    [Fact]
    public void Una_cadena_inocua_dentro_de_un_hueco_de_una_interpolada_no_es_infractora()
    {
        var (_, cadenas) = TransaccionesEnRazor(RazorConCodigo("$\"{Ejecutar(\"SELECT 1\")} y {x}\""));

        cadenas.Infractoras.Should().BeEmpty();
        cadenas.Total.Should().Be(1, "la interpolada, con la cadena de su hueco dentro, es una sola cadena del recorrido");
    }

    /// <summary>Hueco 2: la comilla de <c>'"'</c> abría una cadena que se tragaba la apertura de la cruda siguiente.</summary>
    [Theory]
    [InlineData("'\"'")]
    [InlineData("'\\\"'")]
    public void Un_literal_de_caracter_con_comilla_no_oculta_una_cruda_en_razor(string caracter)
    {
        var fuente = "@code {\n    void F() { var q = " + caracter + "; Db.Database.ExecuteSqlRaw(\"\"\"\n        BEGIN;\n        \"\"\"); }\n}";

        InfractorasEnRazorAnteriores(LimpiadorDeComentarios.Quitar(fuente, razor: true)).Should().BeEmpty(
            "la comilla del literal de carácter abría una cadena que casaba con la primera comilla de la cruda");
        TransaccionesEnRazor(fuente).Cadenas.Infractoras.Should().Equal([2]);
    }

    [Fact]
    public void Un_apostrofo_del_marcado_no_se_confunde_con_un_literal_de_caracter()
    {
        const string fuente = "<p>It's a 'x' and '\\n' plan</p>\n@code {\n    void F() { Db.Database.ExecuteSqlRaw(\"BEGIN;\"); }\n}";

        TransaccionesEnRazor(fuente).Cadenas.Infractoras.Should().Equal([3]);
    }

    /// <summary>
    /// Hueco del comentario de la #2113 (ronda 2 de la #2114): unas comillas triples del marcado con
    /// forma de apertura multilínea, y un BEGIN en una cruda real posterior cuya apertura queda a mitad
    /// de línea, dentro del token que abren las del marcado. Sin sangría en la cruda real, para que la
    /// del marcado sea léxicamente válida hasta el cierre real.
    /// </summary>
    [Fact]
    public void Comillas_triples_del_marcado_no_ocultan_una_cruda_real_posterior()
    {
        const string fuente = "<p>\"\"\"\n@code {\n    void F() { Db.Database.ExecuteSqlRaw(\"\"\"\nBEGIN;\n\"\"\"); }\n}";

        InfractorasEnRazorAnteriores(LimpiadorDeComentarios.Quitar(fuente, razor: true)).Should().BeEmpty();
        TransaccionesEnRazor(fuente).Cadenas.Infractoras.Should().Equal([3]);
    }

    /// <summary>
    /// Unas comillas triples del marcado con forma de apertura multilínea forman un token válido hasta
    /// unas de cierre posteriores y se tragan el <c>@code</c> que hay entre ellas, con una interpolada
    /// con una cadena en su hueco dentro: solo el reescaneo del interior de la cruda multilínea la ve.
    /// </summary>
    [Fact]
    public void Comillas_triples_del_marcado_no_se_tragan_una_interpolada_con_BEGIN_en_un_hueco()
    {
        const string fuente = "<p>\"\"\"\n</p>\n@code {\n    void F() { Db.Database.ExecuteSqlRaw($\"{Ejecutar(\"BEGIN;\")}\"); }\n}\n\"\"\"</p>";

        InfractorasEnRazorAnteriores(LimpiadorDeComentarios.Quitar(fuente, razor: true)).Should().BeEmpty();
        var (_, cadenas) = TransaccionesEnRazor(fuente);

        cadenas.Infractoras.Should().Equal([4]);
        cadenas.Total.Should().Be(1, "solo la cruda del marcado es cadena del recorrido principal; lo que sale de su interior no suma al total");
    }

    /// <summary>
    /// Hueco del comentario de la #2113 (Codex, ronda 2 de la #2114): C# admite CR solo como
    /// terminador de línea; una cruda multilínea con CR solo no la leía la expresión (que pedía LF).
    /// </summary>
    [Fact]
    public void Una_cruda_multilinea_con_saltos_CR_solo_se_examina_y_se_numera()
    {
        const string fuente = "@code {\r    void F() { Db.Database.ExecuteSqlRaw(\"\"\"\r        BEGIN;\r        \"\"\"); }\r}";

        InfractorasEnRazorAnteriores(LimpiadorDeComentarios.Quitar(fuente, razor: true)).Should().BeEmpty();
        TransaccionesEnRazor(fuente).Cadenas.Infractoras.Should().Equal([2], "la línea se cuenta con CR solo, no solo con LF");
    }

    /// <summary>
    /// Un comentario <c>//</c> termina en CR solo igual que en LF; sin eso, en un fichero con CR el
    /// comentario se tragaba el resto del .razor, BEGIN incluido.
    /// </summary>
    [Fact]
    public void Un_comentario_de_linea_en_razor_con_CR_solo_no_se_traga_el_resto_del_fichero()
    {
        const string fuente = "@code {\r    // nota\r    void F() { Db.Database.ExecuteSqlRaw(\"BEGIN;\"); }\r}";

        var (_, cadenas) = TransaccionesEnRazor(fuente);

        cadenas.Infractoras.Should().Equal([3]);
    }

    /// <summary>
    /// La concatenación también se une entre las cadenas que salen de reescanear el interior de unas
    /// comillas triples del marcado que se tragan el <c>@code</c>.
    /// </summary>
    [Fact]
    public void El_detector_de_razor_une_una_concatenacion_dentro_de_unas_comillas_triples_del_marcado()
    {
        const string fuente = "<p>\"\"\"\n</p>\n@code {\n    void F() { Db.Database.ExecuteSqlRaw(\"BEG\" + \"IN;\"); }\n}\n\"\"\"</p>";

        InfractorasEnRazorAnteriores(LimpiadorDeComentarios.Quitar(fuente, razor: true)).Should().BeEmpty();
        TransaccionesEnRazor(fuente).Cadenas.Infractoras.Should().Equal([4]);
    }

    /// <summary>
    /// Una comilla suelta del marcado dentro de un bloque Razor que se lee como código, en un fichero
    /// con CR solo: la cadena normal sin cerrar acaba con la línea (CR), no se traga el resto del
    /// fichero; si lo hiciera, el comentario de después no se quitaría y su texto contaría como cadena.
    /// </summary>
    [Fact]
    public void Una_cadena_normal_sin_cerrar_en_razor_con_CR_solo_acaba_con_la_linea()
    {
        const string fuente = "@if (x) {\r<p>5\" dolares</p>\r}\r@code {\r    // \"BEGIN;\"\r    void F() { }\r}";

        TransaccionesEnRazor(fuente).Cadenas.Infractoras.Should().BeEmpty("el comentario con BEGIN se quita");
    }

    /// <summary>NEL, LS y PS también terminan línea en C#: el comentario <c>//</c> acaba y la línea se numera.</summary>
    [Theory]
    [InlineData(0x0085)]
    [InlineData(0x2028)]
    [InlineData(0x2029)]
    public void Los_terminadores_de_linea_NEL_LS_y_PS_terminan_comentarios_y_numeran_lineas(int terminador)
    {
        var t = ((char)terminador).ToString();
        var fuente = "@code {" + t + "    // nota" + t + "    void F() { Db.Database.ExecuteSqlRaw(\"BEGIN;\"); }" + t + "}";

        TransaccionesEnRazor(fuente).Cadenas.Infractoras.Should().Equal([3]);
    }

    /// <summary>Hueco 4 en .razor: <c>"BEG" + "IN;"</c> son dos cadenas inocuas; juntas, una transacción.</summary>
    [Theory]
    [InlineData("\"BEG\" + \"IN;\"")]
    [InlineData("(\"BEG\") + (\"IN;\")")]
    [InlineData("x + \"BEG\" +\n        \"IN;\"")]
    [InlineData("\"SELECT 1; \" + \"BEG\" + @\"IN\" + $\";\"")]
    public void El_detector_de_razor_ve_una_transaccion_partida_en_una_concatenacion(string argumento)
    {
        var fuente = RazorConCodigo(argumento);

        InfractorasEnRazorAnteriores(LimpiadorDeComentarios.Quitar(fuente, razor: true)).Should().BeEmpty(
            "ningún trozo suelto abre una transacción");
        TransaccionesEnRazor(fuente).Cadenas.Infractoras.Should().Equal([2]);
    }

    [Theory]
    [InlineData("\"BEG\" + x + \"IN;\"")]
    [InlineData("\"SELECT 'a' \" + \"FROM t\"")]
    [InlineData("\"BEG\", \"IN;\"")]
    public void El_detector_de_razor_no_une_cadenas_que_no_estan_concatenadas(string argumento)
    {
        TransaccionesEnRazor(RazorConCodigo(argumento)).Cadenas.Infractoras.Should().BeEmpty();
    }

    // ── Issue #2113, huecos 3 y 4 en .cs ────────────────────────────────────────────────────────

    /// <summary>
    /// Las concatenaciones de constantes de un árbol cuyo valor, ya unido, no es ninguna de las
    /// cadenas sueltas que ve <see cref="Cadenas"/>: <c>"BEG" + "IN;"</c>, <c>A + B</c> con A y B
    /// constantes, <c>x + "BEG" + "IN;"</c> (la racha de sumandos constantes contiguos) y la
    /// interpolada con huecos constantes. El valor lo calcula el modelo semántico de Roslyn
    /// (<c>GetConstantValue</c>), también el de una constante declarada en otro fichero del proyecto.
    /// Una concatenación con un operando que no es constante no tiene valor conocido: solo cuentan sus
    /// rachas de dos o más sumandos constantes contiguos.
    /// </summary>
    internal static IEnumerable<(int Linea, string Valor)> ConstantesCompuestas(CSharpCompilation compilacion, SyntaxTree arbol)
    {
        SemanticModel? modelo = null;
        foreach (var nodo in arbol.GetRoot().DescendantNodes())
        {
            if (nodo is InterpolatedStringExpressionSyntax interpolada)
            {
                // Solo es constante si lo son todos sus huecos: con uno que no puede serlo no se pregunta al modelo.
                var huecos = interpolada.Contents.OfType<InterpolationSyntax>().ToList();
                if (huecos.Count == 0 || !huecos.All(h => PuedeSerConstante(h.Expression)))
                    continue;
                modelo ??= compilacion.GetSemanticModel(arbol);
                if (modelo.GetConstantValue(interpolada).Value is string valorInterpolado)
                    yield return (LineaDeNodo(interpolada), valorInterpolado);
                continue;
            }

            if (nodo is not BinaryExpressionSyntax suma || !suma.IsKind(SyntaxKind.AddExpression)
                || (suma.Parent is BinaryExpressionSyntax padre && padre.IsKind(SyntaxKind.AddExpression) && padre.Left == suma))
                continue; // solo el nodo más externo de una cadena de sumas

            var sumandos = Sumandos(suma);
            if (!HayDosContiguosPosiblementeConstantes(sumandos))
                continue;

            modelo ??= compilacion.GetSemanticModel(arbol);
            if (modelo.GetTypeInfo(suma).Type?.SpecialType != SpecialType.System_String)
                continue;

            var racha = new List<string>();
            var lineaDeLaRacha = 0;
            foreach (var sumando in sumandos.Append(null))
            {
                var constante = sumando is null ? default : modelo.GetConstantValue(sumando);
                if (constante is { HasValue: true, Value: not null })
                {
                    if (racha.Count == 0)
                        lineaDeLaRacha = LineaDeNodo(sumando!);
                    racha.Add(Convert.ToString(constante.Value, System.Globalization.CultureInfo.InvariantCulture)!);
                    continue;
                }

                if (racha.Count >= 2)
                    yield return (lineaDeLaRacha, string.Concat(racha));
                racha.Clear();
            }
        }
    }

    private static int LineaDeNodo(SyntaxNode nodo) => nodo.GetLocation().GetLineSpan().StartLinePosition.Line + 1;

    private static List<ExpressionSyntax> Sumandos(BinaryExpressionSyntax cadena)
    {
        var sumandos = new List<ExpressionSyntax>();
        ExpressionSyntax actual = cadena;
        while (actual is BinaryExpressionSyntax suma && suma.IsKind(SyntaxKind.AddExpression))
        {
            sumandos.Add(suma.Right);
            actual = suma.Left;
        }

        sumandos.Add(actual);
        sumandos.Reverse();
        return sumandos;
    }

    /// <summary>
    /// Filtro sintáctico barato antes de pedir el modelo semántico: solo una racha de dos sumandos
    /// contiguos que puedan ser constantes (literales, nombres, accesos a miembro, paréntesis,
    /// <c>nameof</c>, interpoladas…) merece la consulta; una llamada o un acceso a elemento no es constante.
    /// </summary>
    private static bool HayDosContiguosPosiblementeConstantes(List<ExpressionSyntax> sumandos)
    {
        for (var i = 1; i < sumandos.Count; i++)
        {
            if (PuedeSerConstante(sumandos[i - 1]) && PuedeSerConstante(sumandos[i]))
                return true;
        }

        return false;
    }

    private static bool PuedeSerConstante(ExpressionSyntax e) => e switch
    {
        LiteralExpressionSyntax or InterpolatedStringExpressionSyntax or IdentifierNameSyntax or ParenthesizedExpressionSyntax
            or BinaryExpressionSyntax or CastExpressionSyntax or ConditionalExpressionSyntax or PrefixUnaryExpressionSyntax
            or PostfixUnaryExpressionSyntax or DefaultExpressionSyntax or SizeOfExpressionSyntax or CheckedExpressionSyntax => true,
        MemberAccessExpressionSyntax m => m.IsKind(SyntaxKind.SimpleMemberAccessExpression),
        InvocationExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.ValueText: "nameof" } } => true,
        _ => false,
    };

    private const string FuenteConCadenasPartidas = """
        class C
        {
            const string Inicio = "BEG";
            const string Fin = "IN;";
            const string Junta = Inicio + Fin;
            const string Interpolada = $"{Inicio}{Fin}";
            void F(string x)
            {
                var a = "BEG" + "IN;";
                var b = x + "START " + "TRANSACTION";
                var c = Inicio + Fin;
                var d = "BEG" + x + "IN;";
                var e = "SELECT " + "1";
            }
        }
        """;

    /// <summary>Hueco 4 en .cs: ninguna cadena suelta abre una transacción, juntas sí; sin ellas <see cref="Cadenas"/> no lo ve.</summary>
    [Fact]
    public void El_detector_ve_una_transaccion_partida_en_una_concatenacion_constante()
    {
        Cadenas(FuenteConCadenasPartidas).Where(c => AbreTransaccion(c.Texto)).Should().BeEmpty(
            "ninguna cadena suelta lo es: así se veía antes, y el caso es sensible a la concatenación");

        var (compilacion, arbol) = CompilacionDeEjemplo(FuenteConCadenasPartidas);
        var compuestas = ConstantesCompuestas(compilacion, arbol).ToList();

        compuestas.Where(c => AbreTransaccion(c.Valor)).Select(c => c.Linea).Order().Should().Equal(
            [5, 6, 9, 10, 11], "la constante, la interpolada constante, el literal, la racha tras un operando no constante y las constantes de dos nombres");
        compuestas.Should().NotContain(c => c.Linea == 12, "los operandos no contiguos no forman un valor conocido");
        compuestas.Should().Contain(c => c.Linea == 13 && !AbreTransaccion(c.Valor), "una concatenación inocua se ve y no es infractora");
    }

    [Fact]
    public void Las_concatenaciones_constantes_de_src_no_abren_transacciones()
    {
        var src = Path.Combine(BuscarRaizDelRepositorio(), "src");
        var proyectos = Directory.EnumerateFiles(src, "*.csproj", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .ToList();
        proyectos.Should().HaveCountGreaterThan(3, "el instrumento tiene que compilar los proyectos de src");

        var vistas = 0;
        var infractoras = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var (configuracion, opciones) in Configuraciones)
        {
            // Un proyecto sin compilación condicional es el mismo programa en las dos configuraciones: se compila una vez.
            foreach (var proyecto in proyectos.Where(p => opciones == Configuraciones[0].Opciones || TieneCompilacionCondicional(p)))
            {
                var (compilacion, arboles) = CompilacionDelProyecto(proyecto, opciones);
                foreach (var arbol in arboles)
                {
                    var relativa = Path.GetRelativePath(src, arbol.FilePath).Replace('\\', '/');
                    foreach (var (linea, valor) in ConstantesCompuestas(compilacion, arbol))
                    {
                        vistas++;
                        if (AbreTransaccion(valor))
                            infractoras.Add($"{configuracion} {relativa}:{linea}");
                    }
                }
            }
        }

        salida.WriteLine($"Concatenaciones constantes vistas: {vistas}; infractoras: {infractoras.Count}");
        vistas.Should().BeGreaterThan(50, "el instrumento tiene que ver las concatenaciones constantes de src");
        infractoras.Should().BeEmpty(
            "una transacción partida en trozos constantes la abre igual por SQL crudo y no la ve la guarda del registro " +
            "de lecturas en Sesión Privilegiada");
    }

    /// <summary>
    /// Las ramas condicionales (<c>#if</c>, <c>#elif</c>, <c>#else</c>) de un fuente que no se toman ni
    /// en Debug ni en Release, las dos configuraciones que compila el análisis semántico: su contenido
    /// es invisible a ese análisis y, salvo la rama que solo existe sin símbolos, también a
    /// <see cref="Cadenas"/>. Cubre cualquier símbolo ajeno (<c>#if STAGING</c>), <c>#if false</c>,
    /// <c>#if A &amp;&amp; B</c> inalcanzable, una versión de .NET que no se define, la <c>#else</c> de
    /// una condición que siempre se cumple y <c>#if !TRACE</c>.
    /// </summary>
    internal static IEnumerable<(int Linea, string Directiva)> RamasCondicionalesSinExaminar(string fuente)
    {
        var ramas = new Dictionary<int, (int Linea, string Directiva, bool Tomada)>();
        // Solo Debug y Release: son las únicas configuraciones que compila el análisis semántico (las
        // llamadas de transacción y las constantes compuestas); la rama que solo existe sin símbolos
        // (#if !TRACE) la ve Cadenas pero no el análisis semántico, así que también falla.
        foreach (var opciones in Configuraciones.Select(c => c.Opciones))
        {
            var raiz = CSharpSyntaxTree.ParseText(fuente, opciones).GetRoot();
            foreach (var directiva in raiz.DescendantTrivia().Where(t => t.IsDirective).Select(t => t.GetStructure()).OfType<BranchingDirectiveTriviaSyntax>())
            {
                var tomada = ramas.TryGetValue(directiva.SpanStart, out var previa) && previa.Tomada;
                ramas[directiva.SpanStart] = (LineaDeNodo(directiva), directiva.ToString().Trim(), tomada || directiva.BranchTaken);
            }
        }

        return ramas.Values.Where(r => !r.Tomada).OrderBy(r => r.Linea).Select(r => (r.Linea, r.Directiva));
    }

    private const string FuenteConRamasInvisibles = """
        class C
        {
            void F(System.Data.Common.DbCommand cmd)
            {
        #if STAGING
                cmd.CommandText = "BEGIN;";
        #endif
        #if false
                cmd.CommandText = "START TRANSACTION";
        #endif
        #if DEBUG && RELEASE
                cmd.CommandText = "BEGIN";
        #endif
        #if NET9_0
                cmd.CommandText = "begin";
        #endif
        #if !STAGING
                cmd.CommandText = "SELECT 1";
        #else
                cmd.CommandText = "BEGIN TRANSACTION";
        #endif
        #if !TRACE
                cmd.CommandText = "SELECT 9";
        #endif
            }
        }
        """;

    private const string FuenteConRamasVisibles = """
        class C
        {
            void F(System.Data.Common.DbCommand cmd)
            {
        #region Cosas
        #if DEBUG
                cmd.CommandText = "SELECT 1";
        #else
                cmd.CommandText = "SELECT 2";
        #endif
        #if TRACE
                cmd.CommandText = "SELECT 3";
        #endif
        #if NET10_0_OR_GREATER && !RELEASE
                cmd.CommandText = "SELECT 5";
        #elif RELEASE
                cmd.CommandText = "SELECT 6";
        #endif
        #if true
                cmd.CommandText = "SELECT 7";
        #endif
        #endregion
            }
        }
        """;

    /// <summary>Hueco 3: una cadena tras un símbolo ajeno o bajo <c>#if false</c> era invisible; ahora lo es la rama, y falla.</summary>
    [Fact]
    public void El_detector_ve_las_ramas_condicionales_que_el_trinquete_no_examina()
    {
        Cadenas(FuenteConRamasInvisibles).Where(c => AbreTransaccion(c.Texto)).Should().BeEmpty(
            "ninguna de las cadenas con transacción está en una rama que Debug, Release o sin símbolos tomen: así era antes");

        RamasCondicionalesSinExaminar(FuenteConRamasInvisibles).Should().Equal(
            [(5, "#if STAGING"), (8, "#if false"), (11, "#if DEBUG && RELEASE"), (14, "#if NET9_0"), (19, "#else"), (22, "#if !TRACE")],
            "las ramas que ni Debug ni Release toman, incluidas la #else de una condición que siempre se cumple y la que solo existe sin símbolos");
    }

    [Fact]
    public void El_detector_no_marca_las_ramas_que_alguna_configuracion_examina()
    {
        RamasCondicionalesSinExaminar(FuenteConRamasVisibles).Should().BeEmpty();
    }

    [Fact]
    public void Ninguna_rama_condicional_de_src_queda_sin_examinar()
    {
        var infractoras = new List<string>();
        var conAlmohadilla = 0;
        foreach (var (relativa, fuente) in FicherosDeSrc())
        {
            if (!PrefiltroDeFuentes.TieneCompilacionCondicional(fuente))
                continue;
            conAlmohadilla++;
            infractoras.AddRange(RamasCondicionalesSinExaminar(fuente).Select(r => $"{relativa}:{r.Linea} {r.Directiva}"));
        }

        salida.WriteLine($".cs con compilación condicional: {conAlmohadilla}; ramas sin examinar: {infractoras.Count}");
        infractoras.Should().BeEmpty(
            "el análisis semántico compila Debug y Release: el código bajo un #if con otro símbolo, bajo #if false, " +
            "bajo #if !TRACE o bajo una #else que nunca se toma no lo ve nadie; quita la condición o amplía las configuraciones");
    }

    private static string BuscarRaizDelRepositorio()
    {
        var actual = new DirectoryInfo(AppContext.BaseDirectory);
        while (actual is not null && !File.Exists(Path.Combine(actual.FullName, "CaeManager.slnx")))
            actual = actual.Parent;
        actual.Should().NotBeNull("los tests tienen que correr dentro del repositorio");
        return actual!.FullName;
    }
}
