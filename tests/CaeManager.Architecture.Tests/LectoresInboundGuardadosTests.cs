using System.Text.RegularExpressions;
using CaeManager.Architecture.Tests.Soporte;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// <b>Los lectores Inbound entre Tenants rechazan la transacción del llamante antes de tocar la base, en todos sus métodos.</b>
///
/// <para>
/// Las funciones <c>app_inbound_*</c> que dejan traza en <c>AccesosLecturaInbound</c> la insertan en la misma sentencia que da
/// la lectura; dentro de una transacción del llamante, su rollback la borraría. <see cref="LectorPerfilesInboundEnBase"/> y
/// <see cref="LectorDocumentosInboundEnBase"/> lo impiden con <c>ExigirFueraDeTransaccion</c>. El trinquete de texto
/// <c>LectorPerfilesInboundFueraDeTransaccionTests</c> ve que se quite la llamada o una de sus dos condiciones, pero no un
/// <c>return</c> anticipado antes de ella (revisión de la #349). Este lee el fuente de los dos lectores con el modelo
/// semántico de Roslyn, en Debug y en Release, y exige que todo método que toque la base (cualquier expresión de tipo
/// <c>DbContext</c>, <c>DatabaseFacade</c>, <c>DbConnection</c> o <c>DbCommand</c>) tenga como primera sentencia la llamada
/// a la guarda de su propia clase, y que fuera de los métodos nada toque la base. No hace falta seguir las llamadas entre
/// métodos: si cada método que toca la base empieza por la guarda, nada llega a la base antes que ella.
/// </para>
///
/// <para>
/// Además fija que nadie en <c>src</c> instancia las clases concretas fuera de su registro en la inyección de dependencias:
/// por el fuente (nombre de la clase en código o en una cadena, en .cs y .razor) y por el IL de los ensamblados de
/// <c>src</c>. Quien las instanciara por su cuenta se saltaría la lista de consumidores de
/// <see cref="ConsumidoresDelLectorInboundAcotadosTests"/>, que mira las interfaces.
/// </para>
///
/// <para>
/// Límites conocidos: una instancia creada por reflexión con un nombre que se arma en tiempo de ejecución no la ve ni el
/// fuente ni el IL. Que la función de la excepción declarada no deje traza se lee en las migraciones, no aquí.
/// </para>
/// </summary>
public class LectoresInboundGuardadosTests
{
    private const string Guarda = "ExigirFueraDeTransaccion";
    private const string RegistroDi = "CaeManager.Infrastructure/DependencyInjection/InfrastructureServiceCollectionExtensions.cs";

    private static readonly (Type Tipo, string Ruta)[] Lectores =
    [
        (typeof(LectorPerfilesInboundEnBase), "CaeManager.Infrastructure/Inbound/Autorizacion/LectorPerfilesInboundEnBase.cs"),
        (typeof(LectorDocumentosInboundEnBase), "CaeManager.Infrastructure/Inbound/Autorizacion/LectorDocumentosInboundEnBase.cs"),
    ];

    /// <summary>
    /// Métodos que tocan la base sin la guarda, con la única función que pueden nombrar y su motivo. Medido al crearla:
    /// <c>app_inbound_autorizacion_del_contrato</c> (cuerpo vigente en <c>AnadeEstadoConfirmacionAsignaciones</c>) no inserta
    /// en <c>AccesosLecturaInbound</c>: no deja traza que un rollback pueda borrar.
    /// </summary>
    private static readonly Dictionary<string, string> SinGuardaPermitidos = new()
    {
        ["LectorDocumentosInboundEnBase.AutorizacionDelContratoAsync"] = "app_inbound_autorizacion_del_contrato",
    };

    /// <summary>Los tipos cuyo uso cuenta como tocar la base (y los que derivan de ellos).</summary>
    private static readonly string[] TiposDeLaBase =
    [
        "Microsoft.EntityFrameworkCore.DbContext",
        "Microsoft.EntityFrameworkCore.Infrastructure.DatabaseFacade",
        "System.Data.Common.DbConnection",
        "System.Data.Common.DbCommand",
        "System.Data.Common.DbDataSource",
        "System.Data.Common.DbBatch",
        "Microsoft.EntityFrameworkCore.DbSet<TEntity>",
    ];

    // Los usings implícitos del SDK que usan los dos lectores; la compilación de ejemplo no los añade.
    private const string UsingsImplicitos =
        "global using System; global using System.Collections.Generic; global using System.Linq; " +
        "global using System.Threading; global using System.Threading.Tasks;\n";

    [Fact]
    public void Todo_metodo_de_los_lectores_que_toca_la_base_empieza_por_la_guarda()
    {
        foreach (var (tipo, ruta) in Lectores)
        {
            var analisis = Analizar(File.ReadAllText(RutaEnSrc(ruta)), tipo.Name);

            analisis.Fallos.Should().BeEmpty($"{tipo.Name}: la traza de la lectura no puede depender del commit de quien llama (DN-c)");
            analisis.Guardados.Should().NotBeEmpty($"control: el análisis ve los métodos guardados de {tipo.Name}");
        }
    }

    [Fact]
    public void Control_el_analisis_ve_los_metodos_guardados_y_la_excepcion_de_cada_lector()
    {
        Analizar(Fuente(typeof(LectorPerfilesInboundEnBase)), nameof(LectorPerfilesInboundEnBase)).Guardados
            .Should().BeEquivalentTo(["PerfilesDelContratoAsync"]);
        Analizar(Fuente(typeof(LectorDocumentosInboundEnBase)), nameof(LectorDocumentosInboundEnBase)).Guardados
            .Should().BeEquivalentTo(["DocumentosAutorizadosAsync", "ArchivoAutorizadoAsync"]);
    }

    /// <summary>
    /// Mata la ceguera: cada mutación del fuente real tiene que dar rojo. La primera es la de la revisión de la #349, un
    /// <c>return</c> anticipado que deja intactas la guarda y sus dos condiciones.
    /// </summary>
    [Theory]
    [MemberData(nameof(Mutaciones))]
    public void Control_cada_mutacion_que_salta_la_guarda_da_rojo(string lector, string original, string mutado, string motivo)
    {
        var tipo = Lectores.Single(l => l.Tipo.Name == lector).Tipo;
        var fuente = Fuente(tipo);
        fuente.Should().Contain(original, $"control: la mutación «{motivo}» parte del fuente real");

        // Rojo por la regla y no porque el mutante no compile en el análisis.
        Analizar(fuente.Replace(original, mutado, StringComparison.Ordinal), lector).Fallos
            .Should().NotBeEmpty(motivo).And.NotContain(f => f.Contains("no compila", StringComparison.Ordinal), motivo);
    }

    public static TheoryData<string, string, string, string> Mutaciones() => new()
    {
        {
            nameof(LectorPerfilesInboundEnBase),
            "        ExigirFueraDeTransaccion();\n        var filas",
            "        if (contratoAccesoId == Guid.Empty) return [];\n        ExigirFueraDeTransaccion();\n        var filas",
            "un return anticipado antes de la guarda (revisión de la #349)"
        },
        {
            nameof(LectorDocumentosInboundEnBase),
            "        ExigirFueraDeTransaccion();\n        var fila = await dbContext.Database.SqlQuery<FilaArchivo>",
            "        if (documentoId == Guid.Empty) return null;\n        ExigirFueraDeTransaccion();\n        var fila = await dbContext.Database.SqlQuery<FilaArchivo>",
            "un return anticipado antes de la guarda en el lector de Documentos"
        },
        {
            nameof(LectorDocumentosInboundEnBase),
            "        ExigirFueraDeTransaccion();\n        var filas",
            "        var filas",
            "sin la llamada a la guarda"
        },
        {
            nameof(LectorPerfilesInboundEnBase),
            "        ExigirFueraDeTransaccion();\n",
            "        try { ExigirFueraDeTransaccion(); } catch (InvalidOperationException) { }\n",
            "una guarda cuyo rechazo se traga"
        },
        {
            nameof(LectorPerfilesInboundEnBase),
            "{\n    public async Task<IReadOnlyList<PerfilInboundDto>>",
            "{\n    private Microsoft.EntityFrameworkCore.Infrastructure.DatabaseFacade Fachada { get; } = dbContext.Database;\n\n" +
            "    public async Task<IReadOnlyList<PerfilInboundDto>>",
            "la base en una propiedad inicializada fuera de los métodos"
        },
        {
            nameof(LectorPerfilesInboundEnBase),
            " || System.Transactions.Transaction.Current is not null",
            "",
            "una guarda que no mira la transacción ambiental"
        },
        {
            nameof(LectorDocumentosInboundEnBase),
            "dbContext.Database.CurrentTransaction is not null || ",
            "",
            "una guarda que no mira la transacción de EF"
        },
        {
            nameof(LectorDocumentosInboundEnBase),
            "app_inbound_autorizacion_del_contrato(",
            "app_inbound_documentos_autorizados(",
            "la excepción sin guarda llamando a una función que deja traza"
        },
        {
            nameof(LectorPerfilesInboundEnBase),
            "    // La traza de AccesosLecturaInbound",
            "    public Task<int> OtroAsync(CancellationToken ct) => dbContext.Database.ExecuteSqlAsync($\"SELECT 1\", ct);\n\n" +
            "    // La traza de AccesosLecturaInbound",
            "un método nuevo, con cuerpo de expresión, que toca la base sin la guarda"
        },
        {
            nameof(LectorDocumentosInboundEnBase),
            "    private void ExigirFueraDeTransaccion()",
            "    [System.Diagnostics.Conditional(\"DEBUG\")]\n    private void ExigirFueraDeTransaccion()",
            "una guarda que el compilador quita en Release"
        },
        {
            nameof(LectorPerfilesInboundEnBase),
            "    private sealed class FilaPerfil\n",
            "    private sealed class Ejecutor(CaeManagerDbContext db)\n    {\n" +
            "        public Task<int> LeerAsync() => db.Database.ExecuteSqlAsync($\"SELECT 1\");\n    }\n\n" +
            "    private sealed class FilaPerfil\n",
            "una clase auxiliar anidada que ejecuta SQL por cuenta del lector"
        },
        {
            nameof(LectorPerfilesInboundEnBase),
            "        return filas\n",
            "        Func<Task<int>> diferida = () => dbContext.Database.ExecuteSqlAsync($\"SELECT 1\");\n        return filas\n",
            "SQL en una lambda que podría ejecutarse después de la guarda"
        },
    };

    /// <summary>
    /// La excepción sin guarda descansa en que la función no deje traza: la última migración que la define (en su Up y en su
    /// Down) no puede escribir en <c>AccesosLecturaInbound</c>. Si una migración nueva le añade la traza, esto da rojo y el
    /// método tiene que pasar a la guarda.
    /// </summary>
    [Fact]
    public void Las_funciones_de_las_excepciones_no_dejan_traza_en_su_definicion_vigente()
    {
        var migraciones = Directory.EnumerateFiles(RutaEnSrc("CaeManager.Migrations.PostgreSQL/Migrations"), "*.cs")
            .Where(f => !f.EndsWith(".Designer.cs", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .ToList();

        foreach (var funcion in SinGuardaPermitidos.Values)
        {
            var definicion = $"FUNCTION public.{funcion}(";
            var vigente = migraciones.LastOrDefault(f => File.ReadAllText(f).Contains(definicion, StringComparison.Ordinal));
            vigente.Should().NotBeNull($"control: alguna migración define {funcion}");

            var texto = File.ReadAllText(vigente!);
            var cuerpos = new List<string>();
            for (var i = texto.IndexOf(definicion, StringComparison.Ordinal); i >= 0; i = texto.IndexOf(definicion, i + 1, StringComparison.Ordinal))
            {
                var fin = texto.IndexOf("$$;", i, StringComparison.Ordinal);
                fin.Should().BePositive($"control: el cuerpo de {funcion} cierra con $$; en {Path.GetFileName(vigente)}");
                cuerpos.Add(texto[i..fin]);
            }

            cuerpos.Should().NotBeEmpty().And.OnlyContain(c => c.Contains("RETURN QUERY", StringComparison.Ordinal),
                "control: el corte llega al cuerpo de la función");
            cuerpos.Should().NotContain(c => c.Contains("AccesosLecturaInbound", StringComparison.Ordinal) || c.Contains("INSERT", StringComparison.OrdinalIgnoreCase),
                $"{funcion} se llama sin la guarda porque no deja traza ({Path.GetFileName(vigente)})");
        }
    }

    [Fact]
    public void Nadie_en_src_nombra_las_clases_concretas_fuera_de_su_registro()
    {
        var src = RutaEnSrc(string.Empty);
        var separador = Path.DirectorySeparatorChar;
        var ficheros = Directory.EnumerateFiles(src, "*.*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".cs", StringComparison.Ordinal) || f.EndsWith(".razor", StringComparison.Ordinal))
            .Where(f => !f.Contains($"{separador}obj{separador}", StringComparison.Ordinal)
                        && !f.Contains($"{separador}bin{separador}", StringComparison.Ordinal))
            .ToList();
        ficheros.Should().HaveCountGreaterThan(500, "el instrumento tiene que recorrer src entero");

        var infractoras = new List<string>();
        var enElRegistro = 0;
        var enCreadoresDeclarados = new Dictionary<string, int>();
        foreach (var fichero in ficheros)
        {
            var relativa = Path.GetRelativePath(src, fichero).Replace('\\', '/');
            var texto = File.ReadAllText(fichero);
            foreach (var (tipo, ruta) in Lectores.Where(l => relativa != l.Ruta))
            {
                var menciones = Menciones(texto, tipo.Name, razor: fichero.EndsWith(".razor", StringComparison.Ordinal), relativa == RegistroDi);
                if (relativa == CreadorDeclarado.Ruta && tipo == CreadorDeclarado.Tipo)
                {
                    enCreadoresDeclarados[relativa] = menciones.Count;
                    continue;
                }

                foreach (var linea in menciones)
                {
                    if (linea > 0)
                        infractoras.Add($"{relativa}:{linea} {tipo.Name}");
                    else
                        enElRegistro++;
                }
            }
        }

        infractoras.Should().BeEmpty("solo el registro de dependencias crea los lectores; otro sitio se saltaría a sus consumidores acotados");
        enElRegistro.Should().Be(Lectores.Length, "control: el registro nombra cada lector una vez, como implementación de su interfaz");
        enCreadoresDeclarados.Should().Equal(
            new Dictionary<string, int> { [CreadorDeclarado.Ruta] = CreadorDeclarado.Menciones },
            "la relectura bajo cerrojo crea el lector de Documentos una sola vez, y nada más en ese fichero lo nombra");
    }

    /// <summary>
    /// La única excepción al registro: la relectura Inbound bajo el cerrojo de fechas del Documento necesita el lector de
    /// Documentos sobre otra conexión con la misma identidad firmada (un <c>CaeManagerDbContext</c> con las opciones del
    /// scope), para que la traza de la lectura sobreviva al rollback del veredicto; la inyección no puede dárselo porque el
    /// lector del scope va sobre el contexto que tiene abierta la transacción. La guarda <c>ExigirFueraDeTransaccion</c>
    /// sigue mirando ese otro contexto, que no tiene transacción. Quién puede pedir esa relectura lo acota
    /// <c>ConsumidoresDelLectorInboundAcotadosTests.Solo_los_handlers_de_veredicto_piden_la_relectura_Inbound_bajo_cerrojo</c>:
    /// los dos handlers de veredicto, que deciden antes la cartera.
    /// </summary>
    private static readonly (string Ruta, Type Tipo, int Menciones) CreadorDeclarado =
        ("CaeManager.Infrastructure/Inbound/Persistence/SerializacionFechasDocumentoOriginal.cs", typeof(LectorDocumentosInboundEnBase), 1);

    // Un método asíncrono nombra el tipo desde su máquina de estados, un tipo anidado generado por el compilador.
    private static Type Exterior(Type tipo)
    {
        while (tipo.DeclaringType is { } contenedor)
            tipo = contenedor;
        return tipo;
    }

    [Fact]
    public void Ningun_ensamblado_de_src_nombra_las_clases_concretas_en_su_IL_fuera_de_su_registro()
    {
        string[] ensamblados =
            ["CaeManager.Domain", "CaeManager.Application", "CaeManager.Infrastructure", "CaeManager.Web", "CaeManager.Migrations.PostgreSQL"];

        foreach (var (tipo, _) in Lectores)
        {
            Type[] esperados = tipo == CreadorDeclarado.Tipo
                ? [typeof(CaeManager.Infrastructure.DependencyInjection.InfrastructureServiceCollectionExtensions),
                    typeof(CaeManager.Infrastructure.Inbound.Persistence.SerializacionFechasDocumentoOriginal)]
                : [typeof(CaeManager.Infrastructure.DependencyInjection.InfrastructureServiceCollectionExtensions)];
            ensamblados.Select(ReflexionArquitecturaHelper.CargarAssembly)
                .SelectMany(a => ReflexionArquitecturaHelper.TiposQueNombranTipoEnIl(a, tipo))
                .Select(Exterior)
                .Where(t => t != tipo)
                .Distinct()
                .Should().BeEquivalentTo(
                    esperados,
                    $"{tipo.Name}: un new, un ActivatorUtilities o un typeof fuera del registro crearía el lector sin pasar por él");
        }
    }

    [Fact]
    public void Control_el_escaneo_del_fuente_ve_un_new_un_alias_y_un_nombre_en_cadena()
    {
        const string nombre = nameof(LectorPerfilesInboundEnBase);
        Menciones($"class C {{ object F(Db db) => new {nombre}(db); }}", nombre, razor: false, esRegistro: false).Should().Equal([1]);
        Menciones($"using L = X.{nombre};\nclass C {{ }}", nombre, razor: false, esRegistro: false).Should().Equal([1]);
        Menciones($"class C {{ object T => Type.GetType(\"X.{nombre}\"); }}", nombre, razor: false, esRegistro: false).Should().Equal([1]);
        Menciones($"@code {{ object F() => new {nombre}(Db); }}", nombre, razor: true, esRegistro: false).Should().NotBeEmpty();
        Menciones($"class C {{\n#if !DEBUG\n object F(Db db) => new {nombre}(db);\n#endif\n}}", nombre, razor: false, esRegistro: false)
            .Should().Equal([3], "un new que solo existe en Release");
        Menciones($"/// <see cref=\"{nombre}\"/>\n// {nombre}\nclass C {{ }}", nombre, razor: false, esRegistro: false)
            .Should().BeEmpty("un comentario o un cref no crea nada");

        // En el registro solo vale como argumento de tipo de un Add…; un new dentro de una fábrica, no.
        Menciones($"class R {{ void F(S s) {{ s.AddScoped<I, {nombre}>(); }} }}", nombre, razor: false, esRegistro: true).Should().Equal([0]);
        Menciones($"class R {{ void F(S s) {{ s.AddScoped<I>(p => new {nombre}(p.Db())); }} }}", nombre, razor: false, esRegistro: true)
            .Should().Equal([1]);
    }

    /// <summary>
    /// Las líneas (desde 1) donde el fuente nombra la clase en código o en una cadena; en el registro de dependencias, la
    /// mención como argumento de tipo de un <c>Add…</c> sale como 0 (permitida). En un .razor, cualquier mención fuera de
    /// comentarios cuenta, con línea 1.
    /// </summary>
    private static List<int> Menciones(string texto, string nombre, bool razor, bool esRegistro)
    {
        if (razor)
            return LimpiadorDeComentarios.Quitar(texto, razor: true).Contains(nombre, StringComparison.Ordinal) ? [1] : [];

        // Debug, Release y sin símbolos, como SinTransaccionesFueraDeEfTests.Cadenas: un new bajo #if !DEBUG solo existe en
        // Release, y el IL que ven los tests es el de Debug. Cada token cuenta una vez.
        var lineas = new List<int>();
        var vistos = new HashSet<int>();
        var tokens = SinTransaccionesFueraDeEfTests.Configuraciones.Select(c => c.Opciones).Append(CSharpParseOptions.Default)
            .SelectMany(o => CSharpSyntaxTree.ParseText(texto, o).GetRoot().DescendantTokens());
        foreach (var token in tokens)
        {
            if (!vistos.Add(token.SpanStart))
                continue;

            var nombra = token.IsKind(SyntaxKind.IdentifierToken)
                ? token.ValueText == nombre
                : token.Parent is LiteralExpressionSyntax or InterpolatedStringTextSyntax && token.ValueText.Contains(nombre, StringComparison.Ordinal);
            if (!nombra)
                continue;

            var permitida = esRegistro
                            && token.Parent is IdentifierNameSyntax { Parent: TypeArgumentListSyntax { Parent: GenericNameSyntax g } }
                            && g.Identifier.ValueText.StartsWith("Add", StringComparison.Ordinal);
            lineas.Add(permitida ? 0 : token.GetLocation().GetLineSpan().StartLinePosition.Line + 1);
        }

        return lineas;
    }

    private sealed record Analisis(List<string> Fallos, List<string> Guardados);

    /// <summary>
    /// Compila el fuente del lector (en Debug y en Release) contra los ensamblados de la salida de los tests y comprueba,
    /// con el modelo semántico, la guarda y cada método que toca la base. Una expresión que no resuelve no se da por buena.
    /// </summary>
    private static Analisis Analizar(string fuente, string clase)
    {
        var fallos = new List<string>();
        var guardados = new SortedSet<string>(StringComparer.Ordinal);

        foreach (var (configuracion, opciones) in SinTransaccionesFueraDeEfTests.Configuraciones)
        {
            var (compilacion, arbol) = SinTransaccionesFueraDeEfTests.CompilacionDeEjemplo(UsingsImplicitos + fuente, opciones);
            var modelo = compilacion.GetSemanticModel(arbol);
            var errores = compilacion.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
            if (errores.Count > 0)
            {
                fallos.Add($"{configuracion}: el fuente no compila en el análisis: {errores[0]}");
                continue;
            }

            var declaracion = arbol.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>().Single(c => c.Identifier.ValueText == clase);
            var guarda = declaracion.Members.OfType<MethodDeclarationSyntax>().SingleOrDefault(m => m.Identifier.ValueText == Guarda);
            if (guarda is null)
            {
                fallos.Add($"{configuracion}: falta la guarda {Guarda}");
                continue;
            }

            var simboloGuarda = modelo.GetDeclaredSymbol(guarda)!;
            fallos.AddRange(FallosDeLaGuarda(modelo, guarda).Select(f => $"{configuracion}: {f}"));
            // [Conditional] quitaría todas las llamadas a la guarda en la configuración sin el símbolo (la imagen de producción
            // se publica en Release) sin que cambie nada de lo que se ve en el fuente.
            if (simboloGuarda.GetAttributes().Length > 0)
                fallos.Add($"{configuracion}: {Guarda} lleva atributos; uno como [Conditional] la quitaría al compilar");

            // Los únicos tipos del fichero son el lector y sus formas de fila, que no tocan la base: una clase auxiliar (anidada
            // o no) podría ejecutar SQL por cuenta de un método sin guarda.
            foreach (var otro in arbol.GetRoot().DescendantNodes().OfType<BaseTypeDeclarationSyntax>().Where(t => t != declaracion))
            {
                if (otro.Parent != declaracion || !otro.Identifier.ValueText.StartsWith("Fila", StringComparison.Ordinal))
                    fallos.Add($"{configuracion}: el fichero de {clase} declara {otro.Identifier.ValueText}; solo caben formas de fila anidadas Fila*");
                else if (otro is TypeDeclarationSyntax fila && fila.Members.Any(m => TocaLaBase(modelo, m) != false))
                    fallos.Add($"{configuracion}: {otro.Identifier.ValueText} toca la base");
            }

            foreach (var miembro in declaracion.Members)
            {
                if (miembro == guarda || miembro is BaseTypeDeclarationSyntax)
                    continue;

                var tocaLaBase = TocaLaBase(modelo, miembro);
                if (tocaLaBase is null)
                {
                    fallos.Add($"{configuracion}: una expresión de {clase} no resuelve");
                    continue;
                }

                if (miembro is not MethodDeclarationSyntax metodo)
                {
                    if (tocaLaBase.Value)
                        fallos.Add($"{configuracion}: {clase} toca la base fuera de un método (campo, propiedad o constructor)");
                    continue;
                }

                var nombre = metodo.Identifier.ValueText;
                var clave = $"{clase}.{nombre}";
                var empiezaPorLaGuarda = metodo.Body?.Statements.FirstOrDefault() is ExpressionStatementSyntax
                {
                    Expression: InvocationExpressionSyntax { Expression: IdentifierNameSyntax or MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } } llamada,
                } && SymbolEqualityComparer.Default.Equals(modelo.GetSymbolInfo(llamada).Symbol, simboloGuarda);

                if (SinGuardaPermitidos.TryGetValue(clave, out var funcion))
                {
                    if (!tocaLaBase.Value || empiezaPorLaGuarda)
                        fallos.Add($"{configuracion}: {clave} ya no necesita estar en la lista de excepciones; quítalo");
                    var nombradas = FuncionesNombradas(metodo);
                    if (!nombradas.SequenceEqual([funcion]))
                        fallos.Add($"{configuracion}: {clave} solo puede llamar a {funcion}, sin guarda; nombra {string.Join(", ", nombradas)}");
                    continue;
                }

                if (!tocaLaBase.Value)
                    continue;

                // Una lambda o función local que toque la base podría ejecutarse después, fuera de la guarda (devuelta o
                // guardada); el SQL va en el cuerpo del método.
                if (metodo.DescendantNodes().Where(n => n is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax)
                    .Any(f => f.DescendantNodes().OfType<ExpressionSyntax>().Any(e => EsDeLaBase(modelo.GetTypeInfo(e).Type)
                                                                                     && modelo.GetSymbolInfo(e).Symbol is not ITypeSymbol)))
                    fallos.Add($"{configuracion}: {clave} toca la base dentro de una lambda o una función local");

                if (empiezaPorLaGuarda)
                    guardados.Add(nombre);
                else
                    fallos.Add($"{configuracion}: {clave} toca la base y su primera sentencia no es {Guarda}()");
            }
        }

        return new Analisis(fallos, [.. guardados]);
    }

    /// <summary>
    /// La guarda es un único <c>if</c> sin <c>else</c> cuya condición lee <c>Database.CurrentTransaction</c> de EF y
    /// <c>System.Transactions.Transaction.Current</c> y cuya rama lanza.
    /// </summary>
    private static IEnumerable<string> FallosDeLaGuarda(SemanticModel modelo, MethodDeclarationSyntax guarda)
    {
        if (guarda.Body?.Statements is not [IfStatementSyntax { Else: null, Statement: ThrowStatementSyntax } si])
        {
            yield return $"{Guarda} no es un único if que lanza";
            yield break;
        }

        var leidas = si.Condition.DescendantNodesAndSelf()
            .Select(n => modelo.GetSymbolInfo(n).Symbol)
            .OfType<IPropertySymbol>()
            .Select(p => $"{p.ContainingType.ToDisplayString()}.{p.Name}")
            .ToHashSet(StringComparer.Ordinal);
        if (!leidas.Contains("Microsoft.EntityFrameworkCore.Infrastructure.DatabaseFacade.CurrentTransaction"))
            yield return $"{Guarda} no mira la transacción de EF";
        if (!leidas.Contains("System.Transactions.Transaction.Current"))
            yield return $"{Guarda} no mira la transacción ambiental";
    }

    /// <summary>
    /// Si alguna expresión del miembro (también en lambdas y funciones locales) es de un tipo de la base; null si alguna
    /// no resuelve. Los nombres de tipo (la firma, un <c>typeof</c>) no cuentan.
    /// </summary>
    private static bool? TocaLaBase(SemanticModel modelo, MemberDeclarationSyntax miembro)
    {
        var toca = false;
        foreach (var expresion in miembro.DescendantNodes().OfType<ExpressionSyntax>())
        {
            var simbolo = modelo.GetSymbolInfo(expresion);
            if (simbolo.Symbol is ITypeSymbol or INamespaceSymbol)
                continue;
            if (simbolo.Symbol is null && simbolo.CandidateSymbols.Length > 0)
                return null;

            var tipo = modelo.GetTypeInfo(expresion).Type;
            if (tipo is IErrorTypeSymbol)
                return null;
            toca |= EsDeLaBase(tipo);
        }

        return toca;
    }

    private static bool EsDeLaBase(ITypeSymbol? tipo)
    {
        if (tipo is null)
            return false;
        if (tipo.AllInterfaces.Append(tipo).Any(i => InterfacesDeLaBase.Contains(i.OriginalDefinition.ToDisplayString())))
            return true;
        for (var actual = tipo; actual is not null; actual = actual.BaseType)
        {
            if (TiposDeLaBase.Contains(actual.OriginalDefinition.ToDisplayString()))
                return true;
        }

        return false;
    }

    private static readonly string[] InterfacesDeLaBase = ["System.Data.IDbConnection", "System.Data.IDbCommand"];

    private static readonly Regex FuncionSql = new(@"\bapp_\w+", RegexOptions.Compiled);

    private static List<string> FuncionesNombradas(MethodDeclarationSyntax metodo) =>
        metodo.DescendantTokens()
            .Where(t => t.Parent is LiteralExpressionSyntax or InterpolatedStringTextSyntax)
            .SelectMany(t => FuncionSql.Matches(t.ValueText).Select(m => m.Value))
            .Distinct()
            .ToList();

    private static string Fuente(Type lector) =>
        File.ReadAllText(RutaEnSrc(Lectores.Single(l => l.Tipo == lector).Ruta)).ReplaceLineEndings("\n");

    private static string RutaEnSrc(string relativa) =>
        Path.Combine(RaizDelRepositorio(), "src", relativa.Replace('/', Path.DirectorySeparatorChar));

    private static string RaizDelRepositorio()
    {
        var actual = new DirectoryInfo(AppContext.BaseDirectory);

        while (actual is not null && !File.Exists(Path.Combine(actual.FullName, "CaeManager.slnx")))
            actual = actual.Parent;

        actual.Should().NotBeNull("los tests tienen que correr dentro del repositorio");
        return actual!.FullName;
    }
}
