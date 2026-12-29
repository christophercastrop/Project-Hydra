using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CaeManager.Architecture.Tests;

public partial class ProhibicionSqlCrudoYFiltrosIgnoradosTests
{
    [Fact]
    public void Cada_llamada_a_un_envoltorio_debe_estar_justificada_y_escribir_el_sql_en_la_llamada()
    {
        var fuentes = FuentesEscaneadas().Select(f => (f.Ruta, File.ReadAllText(f.Archivo)));
        var errores = RevisarLlamadores(fuentes, LlamadoresPermitidos());
        string.Join("\n", errores.Order(StringComparer.Ordinal)).Should().BeEmpty(
            "cada llamador necesita revisión y motivo propios, también si cambia el número de llamadas");
    }

    // Análisis estático de referencias C# a métodos. No cubre reflexión, código
    // generado, configuraciones inactivas de #if, propiedades, constructores
    // propios, salidas por out o IEnumerable, SQL transportado por campos u
    // objetos ni mutaciones del CommandText después de devolver el comando.
    // Tampoco detecta la llamada por interfaz si una clase derivada declara
    // la interfaz y hereda el método de una base que no la implementa.
    // En new(sql) implícito se reconoce la declaración tipada, no otros destinos
    // inferidos (por ejemplo, un argumento o el retorno de una función).
    private static List<string> RevisarLlamadores(
        IEnumerable<(string Ruta, string Texto)> fuentes,
        Dictionary<(string Envoltorio, string Llamador), int> previstos)
    {
        var errores = new HashSet<string>();
        var observados = new Dictionary<(string Envoltorio, string Llamador), List<int>>();
        var arboles = new List<SyntaxTree>();
        var vistas = new List<(string Ruta, string Texto)>();
        foreach (var (ruta, texto) in fuentes)
        {
            if (ruta.EndsWith(".razor", StringComparison.OrdinalIgnoreCase))
                vistas.Add((ruta, LimpiadorDeComentarios.Quitar(texto, razor: true)));
            else
                arboles.Add(CSharpSyntaxTree.ParseText(texto, path: ruta));
        }

        // Los tres proyectos se leen de la fuente. Evitar símbolos duplicados de sus DLL.
        arboles.Add(CSharpSyntaxTree.ParseText(
            "global using System; global using System.Linq; global using System.Collections.Generic; " +
            "global using System.Threading; global using System.Threading.Tasks;"));
        var referencias = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(f => Path.GetFileName(f) is not ("CaeManager.Application.dll" or "CaeManager.Infrastructure.dll" or "CaeManager.Web.dll"))
            .Select(f => MetadataReference.CreateFromFile(f));
        var compilacion = CSharpCompilation.Create("Llamadores", arboles, referencias,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        // Índice por nombre solo para acotar el trabajo. El símbolo distingue
        // tipos, sobrecargas, métodos locales y extensiones reducidas.
        var referenciasPorNombre = new Dictionary<string, List<SimpleNameSyntax>>();
        var pendientes = new Queue<IMethodSymbol>();
        var parametros = new Dictionary<IMethodSymbol, HashSet<int>>(SymbolEqualityComparer.Default);
        foreach (var arbol in arboles)
        {
            var raiz = arbol.GetRoot();
            var metodos = new HashSet<SyntaxNode>();
            foreach (var nodo in raiz.DescendantNodes())
            {
                if (nodo is SimpleNameSyntax referencia)
                {
                    if (referencia.Parent is QualifiedNameSyntax or NameColonSyntax) continue;
                    var nombre = referencia.Identifier.ValueText;
                    if (!referenciasPorNombre.TryGetValue(nombre, out var lista))
                        referenciasPorNombre[nombre] = lista = [];
                    lista.Add(referencia);
                    continue;
                }

                // Estas construcciones escapan al patrón por línea. Exigir la forma
                // explícita inventariada incluso cuando la sentencia no recibe parámetros.
                if (nodo is ObjectCreationExpressionSyntax lote && lote.Type.GetLastToken().ValueText == "NpgsqlBatchCommand"
                    || nodo is ImplicitObjectCreationExpressionSyntax { Parent: EqualsValueClauseSyntax { Parent.Parent: VariableDeclarationSyntax declaracion } }
                        && declaracion.Type.GetLastToken().ValueText is "NpgsqlCommand" or "SqlCommand" or "NpgsqlBatchCommand")
                {
                    var linea = nodo.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                    errores.Add($"{arbol.FilePath}:{linea} construcción de comando fuera del inventario de SQL directo");
                    continue;
                }

                if (nodo is InvocationExpressionSyntax llamada)
                {
                    if (!EsUsoDirecto(NombreInvocado(llamada))) continue;
                }
                else if (nodo is not ObjectCreationExpressionSyntax comando
                         || comando.Type.GetLastToken().ValueText is not ("NpgsqlCommand" or "SqlCommand"))
                    continue;

                var metodo = nodo.Ancestors().FirstOrDefault(n => n is MethodDeclarationSyntax or LocalFunctionStatementSyntax);
                if (metodo != null) metodos.Add(metodo);
            }

            // También se miden raíces aún sin admitir. La prueba de líneas sigue rechazándolas.
            if (metodos.Count == 0) continue;
            var modelo = compilacion.GetSemanticModel(arbol);
            foreach (var nodo in metodos)
                if (modelo.GetDeclaredSymbol(nodo) is IMethodSymbol metodo)
                    Registrar(metodo, EntradasSql(nodo, metodo, modelo));
        }

        // Punto fijo. Si un ciclo aporta otra posición de SQL se vuelve a
        // examinar sin duplicar la cuenta. El reenvío también exige literal.
        var contadas = new HashSet<(string Envoltorio, SimpleNameSyntax Referencia)>();
        while (pendientes.TryDequeue(out var destino))
        {
            var clave = Firma(destino);
            var contratos = Contratos(destino).ToArray();
            foreach (var nombre in contratos.Select(m => m.Name).Distinct(StringComparer.Ordinal))
            {
                foreach (var referencia in referenciasPorNombre.GetValueOrDefault(nombre) ?? [])
                {
                    ExpressionSyntax uso = referencia.Parent switch
                    {
                        MemberAccessExpressionSyntax acceso when acceso.Name == referencia => acceso,
                        MemberBindingExpressionSyntax enlace => enlace,
                        _ => referencia
                    };
                    var llamada = uso.Parent is InvocationExpressionSyntax inv && inv.Expression == uso ? inv : null;
                    var modelo = compilacion.GetSemanticModel(uso.SyntaxTree);
                    if (llamada == null && uso.Parent is ArgumentSyntax { Parent.Parent: InvocationExpressionSyntax posibleNameof }
                        && NombreInvocado(posibleNameof) == "nameof"
                        && modelo.GetOperation(posibleNameof) is Microsoft.CodeAnalysis.Operations.INameOfOperation)
                        continue;

                    var info = modelo.GetSymbolInfo(llamada ?? uso);
                    var invocado = info.Symbol as IMethodSymbol ?? info.CandidateSymbols.OfType<IMethodSymbol>()
                        .FirstOrDefault(Coincide);
                    var linea = uso.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                    var ruta = uso.SyntaxTree.FilePath;
                    if (invocado == null)
                    {
                        // La aridad no descarta nada cuando hay parámetros opcionales.
                        if (llamada != null && info.Symbol == null && info.CandidateSymbols.IsEmpty)
                            errores.Add($"{ruta}:{linea} no se pudo resolver la posible llamada a {clave}");
                        continue;
                    }

                    bool Coincide(IMethodSymbol candidato) =>
                        contratos.Contains((candidato.ReducedFrom ?? candidato).OriginalDefinition, SymbolEqualityComparer.Default);

                    if (!Coincide(invocado)) continue;
                    var origen = modelo.GetEnclosingSymbol(uso.SpanStart);
                    while (origen is IMethodSymbol { MethodKind: MethodKind.AnonymousFunction })
                        origen = origen.ContainingSymbol;
                    if (origen is not IMethodSymbol llamador || llamador.DeclaringSyntaxReferences.IsEmpty)
                    {
                        errores.Add($"{ruta}:{linea} llamada a {clave} sin método identificable");
                        continue;
                    }

                    var par = (Envoltorio: clave, Llamador: Firma(llamador));
                    if (!observados.TryGetValue(par, out var lineas)) observados[par] = lineas = [];
                    if (contadas.Add((clave, referencia))) lineas.Add(linea);
                    if (llamada == null)
                    {
                        // Una llamada admitida no puede convertirse en un delegado:
                        // se perdería el control de argumentos y de repeticiones.
                        errores.Add($"{ruta}:{linea} referencia como delegado a {clave} desde {par.Llamador}");
                        continue;
                    }

                    var reenviados = new HashSet<int>();
                    foreach (var posicion in parametros[destino])
                    {
                        var parametro = destino.Parameters[posicion];
                        // La interfaz puede dar otro nombre a la misma posición.
                        var formal = (invocado.ReducedFrom ?? invocado).Parameters[posicion];
                        var expresion = Argumento(llamada, formal, invocado.ReducedFrom != null);
                        if (!SqlComprobable(expresion, parametro, modelo, par))
                            errores.Add($"{ruta}:{linea} {clave} exige SQL literal o interpolado en {parametro.Name}, con huecos constantes para SQL crudo");
                        if (expresion != null)
                            reenviados.UnionWith(ParametrosDeSql(llamador, expresion, modelo,
                                parametro.Type.SpecialType == SpecialType.System_String));
                    }

                    Registrar(llamador, reenviados);
                }
            }
        }

        foreach (var par in previstos.Keys.Union(observados.Keys))
        {
            var lineas = observados.GetValueOrDefault(par) ?? [];
            var previsto = previstos.GetValueOrDefault(par);
            if (lineas.Count != previsto)
                errores.Add($"{par.Envoltorio} ← {par.Llamador} (líneas {string.Join(", ", lineas)}): {lineas.Count} llamadas, {previsto} previstas");
        }

        // El marcado no tiene modelo semántico de C#. Una referencia directa a
        // un envoltorio requiere extraerla al code-behind para revisar su símbolo.
        foreach (var metodo in parametros.Keys)
        {
            var tipo = Regex.Escape(metodo.ContainingType.Name);
            var nombre = Regex.Escape(metodo.Name);
            var patron = new Regex($@"\b{tipo}\s*\.\s*{nombre}\b|@using\s+static\s+[\w.]*\b{tipo}\b");
            foreach (var (ruta, texto) in vistas)
                if (patron.IsMatch(texto))
                    errores.Add($"{ruta} referencia a {Firma(metodo)} en Razor sin llamador comprobable");
        }

        return errores.ToList();

        void Registrar(IMethodSymbol metodo, HashSet<int> sql)
        {
            if (sql.Count == 0 && !DevuelveConsulta(metodo.ReturnType)) return;
            if (parametros.TryGetValue(metodo, out var conocidas))
            {
                if (sql.IsSubsetOf(conocidas)) return;
                conocidas.UnionWith(sql);
            }
            else
                parametros.Add(metodo, sql);
            pendientes.Enqueue(metodo);
        }
    }

    private static HashSet<int> EntradasSql(SyntaxNode nodo, IMethodSymbol metodo, SemanticModel modelo)
    {
        var sql = new HashSet<int>();
        foreach (var uso in nodo.DescendantNodes(n => n == nodo || n is not LocalFunctionStatementSyntax))
        {
            if (uso is InvocationExpressionSyntax llamada && NombreInvocado(llamada) is { } nombre
                && EsUsoDirecto(nombre) && nombre is not ("IgnoreQueryFilters" or "CreateCommand"))
            {
                var argumentos = llamada.ArgumentList.Arguments;
                var simbolo = modelo.GetSymbolInfo(llamada).Symbol as IMethodSymbol;
                var posicion = simbolo?.Parameters.FirstOrDefault(p => p.Name == "sql")?.Ordinal ?? 0;
                var argumento = argumentos.FirstOrDefault(a => a.NameColon?.Name.Identifier.ValueText == "sql")
                                ?? argumentos.ElementAtOrDefault(posicion);
                if (argumento != null)
                    sql.UnionWith(ParametrosDeSql(metodo, argumento.Expression, modelo, nombre.Contains("Raw", StringComparison.Ordinal)));
            }
            else if (uso is ObjectCreationExpressionSyntax comando
                     && comando.Type.GetLastToken().ValueText is "NpgsqlCommand" or "SqlCommand"
                     && comando.ArgumentList?.Arguments.FirstOrDefault() is { } primero)
                sql.UnionWith(ParametrosDeSql(metodo, primero.Expression, modelo, true));
            else if (uso is AssignmentExpressionSyntax asignacion && asignacion.Left.GetLastToken().ValueText == "CommandText")
                sql.UnionWith(ParametrosDeSql(metodo, asignacion.Right, modelo, true));
        }

        return sql;
    }

    // Conservar como clave la implementación que contiene el uso directo.
    // En una implementación explícita el nombre en la interfaz es distinto.
    private static IEnumerable<IMethodSymbol> Contratos(IMethodSymbol metodo)
    {
        for (IMethodSymbol? actual = metodo; actual != null; actual = actual.OverriddenMethod)
            yield return actual.OriginalDefinition;

        if (metodo.IsStatic || metodo.MethodKind == MethodKind.LocalFunction) yield break;
        foreach (var interfaz in metodo.ContainingType.AllInterfaces)
        {
            foreach (var miembro in interfaz.GetMembers().OfType<IMethodSymbol>())
            {
                if (metodo.ContainingType.FindImplementationForInterfaceMember(miembro) is IMethodSymbol implementacion
                    && SymbolEqualityComparer.Default.Equals(implementacion.OriginalDefinition, metodo.OriginalDefinition))
                    yield return miembro.OriginalDefinition;
            }
        }
    }

    private const string Interceptor = "src/CaeManager.Infrastructure/Persistence/Interceptors/TenantRlsConnectionInterceptor.cs";
    private const string AdoptarRol = Interceptor + " TenantRlsConnectionInterceptor.AdoptarRolAsync(NpgsqlConnection,string,CancellationToken)";
    private const string AplicarSesion = Interceptor + " TenantRlsConnectionInterceptor.AplicarAsync(NpgsqlConnection,SesionRls,bool,CancellationToken)";

    private static bool SqlComprobable(ExpressionSyntax? expresion, IParameterSymbol parametro, SemanticModel modelo,
        (string Envoltorio, string Llamador) par)
    {
        if (expresion == null) return false;
        // Única entrada no constante de SET ROLE. La captura debe seguir siendo
        // exactamente la de sesion.Rol, decidido por DecidirTenantYRol.
        if (par == (AdoptarRol, AplicarSesion) && parametro.Name == "rol")
            return expresion is IdentifierNameSyntax id
                && modelo.GetSymbolInfo(id).Symbol is ILocalSymbol local
                && local.DeclaringSyntaxReferences.SingleOrDefault()?.GetSyntax() is SingleVariableDesignationSyntax captura
                && captura.Parent?.Parent is IsPatternExpressionSyntax { Expression: MemberAccessExpressionSyntax acceso }
                && acceso.ToString() == "sesion.Rol"
                && acceso.Expression is IdentifierNameSyntax sesion
                && modelo.GetSymbolInfo(sesion).Symbol is IParameterSymbol { Name: "sesion" };

        if (parametro.Name == "rol" && parametro.ContainingType?.Name == "ElevacionEscrituraPrivilegiada")
            return modelo.GetConstantValue(expresion) is { HasValue: true, Value: string rol }
                && (par.Llamador.EndsWith(".ElevarSiConexionAbiertaAsync(CancellationToken)", StringComparison.Ordinal)
                    ? rol == "cae_app_aprovisionamiento"
                    : rol == "cae_app_soporte");

        if (expresion is InterpolatedStringExpressionSyntax interpolada)
            return parametro.Type.Name == "FormattableString"
                || interpolada.Contents.OfType<InterpolationSyntax>().All(h => modelo.GetConstantValue(h.Expression).HasValue);

        // Se conserva la exigencia de DET para una sentencia completa, incluso si es una copia const.
        return expresion.IsKind(SyntaxKind.StringLiteralExpression);
    }

    private static bool DevuelveConsulta(ITypeSymbol tipo) =>
        tipo is INamedTypeSymbol t && (t.Name is "IQueryable" or "IOrderedQueryable"
            || t.TypeArguments.Any(DevuelveConsulta));

    private static string? NombreInvocado(InvocationExpressionSyntax llamada) => llamada.Expression switch
    {
        SimpleNameSyntax n => n.Identifier.ValueText,
        MemberAccessExpressionSyntax a => a.Name.Identifier.ValueText,
        MemberBindingExpressionSyntax b => b.Name.Identifier.ValueText,
        _ => null
    };

    private static bool EsUsoDirecto(string? nombre) =>
        nombre is "IgnoreQueryFilters" or "CreateCommand" or "SqlQuery" or "SqlQueryRaw"
            or "FromSql" or "FromSqlRaw" or "FromSqlInterpolated"
            or "ExecuteSql" or "ExecuteSqlAsync" or "ExecuteSqlRaw" or "ExecuteSqlRawAsync"
            or "ExecuteSqlInterpolated" or "ExecuteSqlInterpolatedAsync";

    private static ExpressionSyntax? Argumento(InvocationExpressionSyntax llamada, IParameterSymbol parametro, bool reducida)
    {
        var argumentos = llamada.ArgumentList.Arguments;
        var nombrado = argumentos.FirstOrDefault(a => a.NameColon?.Name.Identifier.ValueText == parametro.Name);
        if (nombrado != null) return nombrado.Expression;
        var posicion = parametro.Ordinal - (reducida ? 1 : 0);
        if (posicion < 0) return (llamada.Expression as MemberAccessExpressionSyntax)?.Expression;
        return posicion < argumentos.Count && argumentos[posicion].NameColon == null ? argumentos[posicion].Expression : null;
    }

    // Seguir el texto hasta sus parámetros, incluida la composición en variables
    // locales. EF parametriza los huecos de FormattableString. En CommandText y
    // las API Raw, en cambio, un identificador interpolado forma parte del SQL.
    private static HashSet<int> ParametrosDeSql(
        IMethodSymbol metodo, ExpressionSyntax sql, SemanticModel modelo, bool textoCrudo)
    {
        var resultado = new HashSet<int>();
        if (!metodo.Parameters.Any(EsTexto)) return resultado;

        var visitadas = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        Seguir(sql);
        return resultado;

        static bool EsTexto(IParameterSymbol p) =>
            p.Type.SpecialType == SpecialType.System_String || p.Type.Name == "FormattableString";

        void Seguir(ExpressionSyntax expresion)
        {
            if (expresion is ConditionalExpressionSyntax condicional)
            {
                Seguir(condicional.WhenTrue);
                Seguir(condicional.WhenFalse);
                return;
            }

            // Una interpolación que alimenta la composición de una cadena cruda
            // (p. ej. el nombre de la tabla) sí aporta texto aunque EF reciba
            // al final un FormattableString.
            foreach (var referencia in expresion.DescendantNodesAndSelf(ContieneTextoSql).OfType<IdentifierNameSyntax>())
            {
                var simbolo = modelo.GetSymbolInfo(referencia).Symbol;
                if (simbolo is IParameterSymbol p && EsTexto(p)
                    && SymbolEqualityComparer.Default.Equals(p.ContainingSymbol, metodo))
                    resultado.Add(p.Ordinal);
                if (simbolo is ILocalSymbol local && visitadas.Add(local)
                    && local.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is VariableDeclaratorSyntax variable)
                {
                    if (variable.Initializer != null) Seguir(variable.Initializer.Value);
                    foreach (var asignacion in metodo.DeclaringSyntaxReferences.First().GetSyntax()
                                 .DescendantNodes().OfType<AssignmentExpressionSyntax>())
                        if (SymbolEqualityComparer.Default.Equals(modelo.GetSymbolInfo(asignacion.Left).Symbol, local))
                            Seguir(asignacion.Right);
                }
            }
        }

        bool ContieneTextoSql(SyntaxNode nodo) =>
            textoCrudo || nodo is not InterpolatedStringExpressionSyntax interpolada
            || modelo.GetTypeInfo(interpolada).ConvertedType?.SpecialType == SpecialType.System_String;
    }

    private static string Firma(IMethodSymbol metodo)
    {
        var nodo = metodo.DeclaringSyntaxReferences.First().GetSyntax();
        var ruta = nodo.SyntaxTree.FilePath;
        var tipos = string.Join(".", nodo.Ancestors().OfType<TypeDeclarationSyntax>().Reverse().Select(t => t.Identifier.ValueText));
        var firmas = nodo.AncestorsAndSelf().Reverse().Select(n => n switch
        {
            MethodDeclarationSyntax m => Nombre(m.Identifier, m.TypeParameterList, m.ParameterList),
            LocalFunctionStatementSyntax l => Nombre(l.Identifier, l.TypeParameterList, l.ParameterList),
            ConstructorDeclarationSyntax c => Nombre(c.Identifier, null, c.ParameterList),
            _ => null
        }).Where(f => f != null);
        return $"{ruta} {tipos}.{string.Join(".", firmas)}";

        static string Nombre(SyntaxToken id, TypeParameterListSyntax? tipos, ParameterListSyntax parametros) =>
            $"{id.ValueText}{tipos}({string.Join(",", parametros.Parameters.Select(p => p.Type?.ToString()))})";
    }

    [Fact]
    public void Detecta_un_llamador_anadido_y_una_repeticion_detras_de_otro_envoltorio()
    {
        const string fuente = """
            class Sonda
            {
                static IQueryable<int> IgnoreQueryFilters() => null!;
                static IQueryable<int> Base() => Sonda.IgnoreQueryFilters();
                static IQueryable<int> Puente() => Base();
                static void Aprobado() { Puente(); }
                static void Otro(int dato) { }
                static void Otro() { Otro(1); } // Puente();
            }
            """;
        var previstos = new Dictionary<(string, string), int>
        {
            [("S.cs Sonda.Base()", "S.cs Sonda.Puente()")] = 1,
            [("S.cs Sonda.Puente()", "S.cs Sonda.Aprobado()")] = 1
        };
        RevisarLlamadores([("S.cs", fuente)], previstos).Should().BeEmpty();

        var nuevo = fuente.Replace("Otro(1);", "Otro(1); Puente();", StringComparison.Ordinal);
        RevisarLlamadores([("S.cs", nuevo)], previstos).Should().ContainSingle()
            .Which.Should().Contain("Sonda.Otro()").And.Contain("1 llamadas, 0 previstas");
        var repetido = fuente.Replace("{ Puente(); }", "{ Puente(); Puente(); }", StringComparison.Ordinal);
        RevisarLlamadores([("S.cs", repetido)], previstos).Should().ContainSingle()
            .Which.Should().Contain("2 llamadas, 1 previstas");
        var retirado = fuente.Replace("{ Puente(); }", "{ }", StringComparison.Ordinal);
        RevisarLlamadores([("S.cs", retirado)], previstos).Should().ContainSingle()
            .Which.Should().Contain("0 llamadas, 1 previstas");
    }

    [Fact]
    public void Distingue_el_sql_de_los_valores_parametrizados_y_sigue_un_comando_manual()
    {
        const string fuente = """
            class Sonda
            {
                string CommandText = "";
                Sonda CreateCommand() => this;
                void ExecuteSql(FormattableString consulta) { }
                void Datos(string valor) => ExecuteSql($"SELECT {valor}");
                void Aplicar(FormattableString consulta) => ExecuteSql(consulta);
                void Manual(int dato, string texto)
                {
                    var comando = CreateCommand();
                    var copia = texto;
                    comando.CommandText = copia;
                }
                void Usar()
                {
                    var texto = "SELECT 1";
                    FormattableString consulta = $"SELECT {1}";
                    Datos(texto);
                    Aplicar(consulta);
                    Manual(2, texto);
                }
            }
            """;
        const string usar = "S.cs Sonda.Usar()";
        var errores = RevisarLlamadores([("S.cs", fuente)], new()
        {
            [("S.cs Sonda.Aplicar(FormattableString)", usar)] = 1,
            [("S.cs Sonda.Manual(int,string)", usar)] = 1
        });

        errores.Should().HaveCount(2);
        errores.Should().ContainSingle(e => e.Contains("interpolado en consulta"));
        errores.Should().ContainSingle(e => e.Contains("interpolado en texto"));
    }

    [Fact]
    public void Sigue_el_sql_por_posicion_y_por_nombre_sin_confundir_sobrecargas_ni_datos()
    {
        const string fuente = """
            class Sonda
            {
                static void ExecuteSqlRaw(string sql) { }
                static void Ejecutar(int valor, string texto) => ExecuteSqlRaw(texto);
                static void Ejecutar(int valor) { }
                static void Puente(string consulta) => Ejecutar(texto: consulta, valor: 1);
                static void Usar() { const string s = "SELECT 1"; Puente(s); Ejecutar(1); }
                static void Literal() { Ejecutar(1, "SELECT 1"); Ejecutar(2, $"SELECT {2}"); }
            }
            """;
        const string ejecutar = "S.cs Sonda.Ejecutar(int,string)";
        const string puente = "S.cs Sonda.Puente(string)";
        var errores = RevisarLlamadores([("S.cs", fuente)], new()
        {
            [(ejecutar, puente)] = 1,
            [(puente, "S.cs Sonda.Usar()")] = 1,
            [(ejecutar, "S.cs Sonda.Literal()")] = 2
        });

        errores.Should().HaveCount(2);
        errores.Should().ContainSingle(e => e.Contains("interpolado en texto"));
        errores.Should().ContainSingle(e => e.Contains("interpolado en consulta"));
    }

    [Theory]
    [InlineData("interface I { IQueryable<int> Base(); }", "public", "Base")]
    [InlineData("interface I { IQueryable<int> Base(); }", "", "I.Base")]
    [InlineData("abstract class I { public abstract IQueryable<int> Base(); }", "public override", "Base")]
    public void Detecta_el_envoltorio_aunque_se_llame_por_el_contrato(string contrato, string modificadores, string nombre)
    {
        var fuente = $$"""
            {{contrato}}
            class Sonda : I
            {
                static IQueryable<int> IgnoreQueryFilters() => null!;
                {{modificadores}} IQueryable<int> {{nombre}}() => IgnoreQueryFilters();
                static void Usar(I instancia) { instancia.Base(); }
            }
            """;
        RevisarLlamadores([("S.cs", fuente)], new()).Should().ContainSingle()
            .Which.Should().Contain("Sonda.Base()").And.Contain("Sonda.Usar(I)").And.Contain("1 llamadas, 0 previstas");
    }

    [Theory]
    [InlineData("Func<IQueryable<int>> f = Base;")]
    [InlineData("Recibir(Sonda.ConsultaDeTenant<int>);")]
    public void Detecta_la_captura_de_un_grupo_de_metodos_pero_no_nameof(string captura)
    {
        var fuente = $$"""
            class Sonda
            {
                static IQueryable<int> IgnoreQueryFilters() => null!;
                static IQueryable<int> Base() => IgnoreQueryFilters();
                static IQueryable<T> ConsultaDeTenant<T>() => (IQueryable<T>)(object)IgnoreQueryFilters();
                static void Recibir(Func<IQueryable<int>> f) { }
                static void Usar() { _ = nameof(Base); {{captura}} }
            }
            """;
        var errores = RevisarLlamadores([("S.cs", fuente)], new());
        errores.Should().HaveCount(2);
        errores.Should().ContainSingle(e => e.Contains("referencia como delegado") && e.Contains("Sonda.Usar()"));
        errores.Should().ContainSingle(e => e.Contains("1 llamadas, 0 previstas"));
    }

    [Fact]
    public void Una_llamada_admitida_no_admite_texto_libre_en_un_hueco_de_sql_crudo()
    {
        const string fuente = """
            class Sonda
            {
                const string Tabla = "Documentos";
                static void ExecuteSqlRaw(string sql) { }
                static void Base(string sql) => ExecuteSqlRaw(sql);
                static void ExecuteSql(FormattableString sql) { }
                static void ConParametros(FormattableString sql) => ExecuteSql(sql);
                static void Usar(string entrada)
                {
                    Base($"DELETE FROM {Tabla} WHERE Id = {1}");
                    ConParametros($"DELETE FROM Documentos WHERE Id = {entrada}");
                }
            }
            """;
        var previstos = new Dictionary<(string, string), int>
        {
            [("S.cs Sonda.Base(string)", "S.cs Sonda.Usar(string)")] = 1,
            [("S.cs Sonda.ConParametros(FormattableString)", "S.cs Sonda.Usar(string)")] = 1
        };
        RevisarLlamadores([("S.cs", fuente)], previstos).Should().BeEmpty();

        var libre = fuente.Replace("{Tabla}", "{entrada}", StringComparison.Ordinal);
        RevisarLlamadores([("S.cs", libre)], previstos).Should().ContainSingle()
            .Which.Should().Contain("Sonda.Base(string)").And.Contain("huecos constantes");
    }

    [Theory]
    [InlineData("var c = new NpgsqlBatchCommand(sql);")]
    [InlineData("NpgsqlCommand c = new(sql);")]
    public void Detecta_construcciones_de_comandos_que_no_cubre_el_patron_de_linea(string construccion)
    {
        var fuente = "class Sonda { void Usar(string sql) { " + construccion + " } }";
        RevisarLlamadores([("S.cs", fuente)], new()).Should().ContainSingle()
            .Which.Should().Contain("construcción de comando fuera del inventario");
    }

    [Fact]
    public void Una_llamada_sin_resolver_tambien_avisa_si_omite_un_parametro_opcional()
    {
        const string fuente = """
            class Sonda
            {
                static IQueryable<int> IgnoreQueryFilters() => null!;
                static IQueryable<int> Base(bool opcion = false) => IgnoreQueryFilters();
                static void Usar() { Desconocido.Base(); }
            }
            """;
        RevisarLlamadores([("S.cs", fuente)], new()).Should().ContainSingle()
            .Which.Should().Contain("no se pudo resolver").And.Contain("Sonda.Base(bool)");
    }

    [Fact]
    public void EnElLote_es_privado_y_solo_recibe_las_dos_sentencias_revisadas()
    {
        const string borrar = """DELETE FROM "ArchivosPendientesDeReferencia" WHERE "TenantId" = @tenant AND "Clave" = @clave""";
        const string leer = "SELECT current_user::text";
        var fuente = File.ReadAllText(Path.Combine(RaizDelRepositorio(),
            "src/CaeManager.Infrastructure/Persistence/Interceptors/TomaDeArchivoApuntadoInterceptor.cs"));

        bool SoloLasDosSentencias(string texto)
        {
            var raiz = CSharpSyntaxTree.ParseText(texto).GetRoot();
            var metodos = raiz.DescendantNodes().OfType<MethodDeclarationSyntax>()
                .Where(m => m.Identifier.ValueText == "EnElLote").ToArray();
            if (metodos is not [var metodo] || !metodo.Modifiers.Any(SyntaxKind.PrivateKeyword)) return false;

            var llamadas = raiz.DescendantNodes().OfType<InvocationExpressionSyntax>()
                .Where(i => NombreInvocado(i) == "EnElLote")
                .Select(i => (Metodo: i.Ancestors().OfType<MethodDeclarationSyntax>().FirstOrDefault()?.Identifier.ValueText,
                    Sql: (i.ArgumentList.Arguments.ElementAtOrDefault(1)?.Expression as LiteralExpressionSyntax)?.Token.ValueText))
                .ToArray();
            return llamadas.Length == 2 && llamadas.Contains(("QuitarApunteAsync", borrar))
                && llamadas.Contains(("EsAprovisionamientoAsync", leer));
        }

        SoloLasDosSentencias(fuente).Should().BeTrue();
        SoloLasDosSentencias(fuente.Replace(borrar, "DELETE FROM otra", StringComparison.Ordinal)).Should().BeFalse();
        SoloLasDosSentencias(fuente.Replace(leer, "SELECT 1", StringComparison.Ordinal)).Should().BeFalse();
        SoloLasDosSentencias(fuente.Replace("private static DbCommand EnElLote", "public static DbCommand EnElLote",
            StringComparison.Ordinal)).Should().BeFalse();
    }

    private static Dictionary<(string Envoltorio, string Llamador), int> LlamadoresPermitidos()
    {
        const string bajas = "src/CaeManager.Infrastructure/Inbound/Persistence/UsuarioControlAccesoCentroRepository.cs";
        const string detalle = "src/CaeManager.Application/Incidencias/Queries/ObtenerIncidenciaPorId/ObtenerIncidenciaPorIdQuery.cs";
        const string elevacion = "src/CaeManager.Infrastructure/Plataforma/ElevacionEscrituraPrivilegiada.cs";
        const string centroPropio = "src/CaeManager.Application/Centros/CentroPropio.cs";
        const string medicionMensualCuadroDireccion = "src/CaeManager.Application/Dashboard/Queries/MedicionMensualCuadroDireccion.cs";
        const string alcanceDeIncidencias = "src/CaeManager.Application/Incidencias/AlcanceDeIncidencias.cs";
        const string obtenerIncidenciasQuery = "src/CaeManager.Application/Incidencias/Queries/ObtenerIncidencias/ObtenerIncidenciasQuery.cs";
        const string deteccionPurgaService = "src/CaeManager.Application/Retencion/DeteccionPurgaService.cs";
        const string sustituciones = "src/CaeManager.Application/Documentos/PaqueteDocumental/DocumentosHechosParaOtroCliente.cs";
        const string toma = "src/CaeManager.Infrastructure/Persistence/Interceptors/TomaDeArchivoApuntadoInterceptor.cs";
        const string ejecucionPurgaService = "src/CaeManager.Application/Retencion/EjecucionPurgaService.cs";
        const string escritorEstadoMaterializado = "src/CaeManager.Infrastructure/EstadoMaterializado/EscritorEstadoMaterializado.cs";
        const string exportacionCompletaTenant = "src/CaeManager.Infrastructure/Exportacion/ExportacionCompletaTenant.cs";
        const string generadorExportacionCompletaHostedService = "src/CaeManager.Infrastructure/Exportacion/GeneradorExportacionCompletaHostedService.cs";
        const string exportacionObservacionesSombra = "src/CaeManager.Infrastructure/Inbound/Persistence/ExportacionObservacionesSombra.cs";
        const string bloqueoAccesoEfectivo = "src/CaeManager.Infrastructure/Persistence/BloqueoAccesoEfectivo.cs";
        const string empresaRepository = "src/CaeManager.Infrastructure/Persistence/Repositories/EmpresaRepository.cs";

        return new()
        {
            // Sin Tenant propietario del contexto no hay filas. Solo se piden los Id de baja bajo RLS.
            // La gestión restringe por Tenant entero o Cliente empresarial visible. En portería
            // solo entran Centros asignados a la propia persona.
            [(exportacionCompletaTenant + " ExportacionCompletaTenant.ConsultaDeTenant<T>(CaeManagerDbContext,Guid)",
              bajas + " UsuarioControlAccesoCentroRepository.CentrosDeBajaAsignadosAsync(IReadOnlyCollection<Guid>,CancellationToken)")] = 2,

            // De las claves apuntadas por un Tenant propietario, cuáles usa alguna de sus filas, también en la papelera.
            // Repone el Tenant pedido, bajo su RLS, y solo devuelve claves. El recuento exige antes el ámbito de ese Tenant.
            [(exportacionCompletaTenant + " ExportacionCompletaTenant.ConsultaDeTenant<T>(CaeManagerDbContext,Guid)",
              "src/CaeManager.Infrastructure/FileStorage/ContribucionReferenciasArchivo.cs CampoReferenciaArchivo.De<T>(string)")] = 1,

            // El detalle repone el Tenant propietario en ambas tablas y la baja lógica de Incidencias.
            // Un Centro eliminado requiere acceso al Tenant entero y estar fuera del ámbito Inbound.
            [(alcanceDeIncidencias + " AlcanceDeIncidencias.Tablas(IIncidenciasQueryContext,ICentrosQueryContext,Guid?,bool)",
              detalle + " ObtenerIncidenciaPorIdQueryHandler.Handle(ObtenerIncidenciaPorIdQuery,CancellationToken)")] = 1,

            // Tres DELETE de estado derivado bajo el cerrojo exclusivo del Tenant propietario.
            // Cada uno usa el Tenant de la conexión, RLS y listas parametrizadas.
            [(escritorEstadoMaterializado + " EscritorEstadoMaterializado.ContarAsync(string,NpgsqlParameter[],CancellationToken)",
              escritorEstadoMaterializado + " EscritorEstadoMaterializado.PurgarHuerfanosAsync(IReadOnlyCollection<Guid>,IReadOnlyCollection<Guid>,IReadOnlyCollection<Guid>,CancellationToken)")] = 1,

            // SET ROLE exige un identificador. Solo esta captura de sesion.Rol procede de
            // DecidirTenantYRol, que elige soporte o Aprovisionamiento, sin texto del usuario.
            [(AdoptarRol, AplicarSesion)] = 1,
            // Elevar usa la constante privada cae_app_aprovisionamiento.
            [(elevacion + " ElevacionEscrituraPrivilegiada.EjecutarSiConexionAbiertaAsync(string,CancellationToken)",
              elevacion + " ElevacionEscrituraPrivilegiada.ElevarSiConexionAbiertaAsync(CancellationToken)")] = 1,
            // Devolver restablece la constante privada cae_app_soporte.
            [(elevacion + " ElevacionEscrituraPrivilegiada.EjecutarSiConexionAbiertaAsync(string,CancellationToken)",
              elevacion + " ElevacionEscrituraPrivilegiada.DevolverSiConexionAbiertaAsync(CancellationToken)")] = 1,

            // Tras comprobar el ámbito del Centro, solo pregunta por la Empresa titular y la
            // Empresa contratista de ese Centro, con el Tenant propietario repuesto.
            [(centroPropio + " CentroPropio.EmpresasDelCentro(IEmpresasQueryContext,Centro,bool)",
              centroPropio + " CentroPropio.HayEmpresaDeBajaAsync(IEmpresasQueryContext,Centro,CancellationToken)")] = 1,

            // La restauración comprueba si la Empresa titular del Centro propio está de baja.
            [(centroPropio + " CentroPropio.EmpresasDelCentro(IEmpresasQueryContext,Centro,bool)",
              centroPropio + " CentroPropio.TitularAsync(IEmpresasQueryContext,Centro,CancellationToken)")] = 1,

            // El cuadro de dirección cuenta las altas y bajas del mes, también por tramos de la Asignación de Operación.
            [(medicionMensualCuadroDireccion + " MedicionMensualCuadroDireccion.CentrosDelTenant(Guid)",
              medicionMensualCuadroDireccion + " MedicionMensualCuadroDireccion.MedirMesesAsync(IReadOnlyList<MesAMedir>,CancellationToken,bool)")] = 1,
            [(medicionMensualCuadroDireccion + " MedicionMensualCuadroDireccion.CentrosDelTenant(Guid)",
              medicionMensualCuadroDireccion + " MedicionMensualCuadroDireccion.MedirUnidadesOperadorAsync(IReadOnlyList<TramoDeVigencia>,DateTime,CancellationToken)")] = 1,
            [(medicionMensualCuadroDireccion + " MedicionMensualCuadroDireccion.DocumentosDelTenant(Guid)",
              medicionMensualCuadroDireccion + " MedicionMensualCuadroDireccion.MedirMesesAsync(IReadOnlyList<MesAMedir>,CancellationToken,bool)")] = 1,
            [(medicionMensualCuadroDireccion + " MedicionMensualCuadroDireccion.ObrasDelTenant(Guid)",
              medicionMensualCuadroDireccion + " MedicionMensualCuadroDireccion.MedirMesesAsync(IReadOnlyList<MesAMedir>,CancellationToken,bool)")] = 1,
            [(medicionMensualCuadroDireccion + " MedicionMensualCuadroDireccion.ObrasDelTenant(Guid)",
              medicionMensualCuadroDireccion + " MedicionMensualCuadroDireccion.MedirUnidadesOperadorAsync(IReadOnlyList<TramoDeVigencia>,DateTime,CancellationToken)")] = 1,
            [(medicionMensualCuadroDireccion + " MedicionMensualCuadroDireccion.VidasTrabajadores(Guid)",
              medicionMensualCuadroDireccion + " MedicionMensualCuadroDireccion.MedirMesesAsync(IReadOnlyList<MesAMedir>,CancellationToken,bool)")] = 1,

            // El listado de Incidencias incluye los Centros eliminados cuando corresponde y repone el Tenant propietario.
            [(alcanceDeIncidencias + " AlcanceDeIncidencias.Tablas(IIncidenciasQueryContext,ICentrosQueryContext,Guid?,bool)",
              obtenerIncidenciasQuery + " ObtenerIncidenciasQueryHandler.Handle(ObtenerIncidenciasQuery,CancellationToken)")] = 1,
            [(alcanceDeIncidencias + " AlcanceDeIncidencias.Trabajadores(ITrabajadoresQueryContext,Guid?,bool)",
              obtenerIncidenciasQuery + " ObtenerIncidenciasQueryHandler.Handle(ObtenerIncidenciasQuery,CancellationToken)")] = 1,

            // El diagnóstico y la detección de la purga cuentan también los Documentos de la papelera.
            [(deteccionPurgaService + " DeteccionPurgaService.DocumentosPurgablesAsync(Guid,DateOnly,CancellationToken)",
              deteccionPurgaService + " DeteccionPurgaService.DetectarDocumentosAsync(Guid,DateOnly,CancellationToken)")] = 1,
            [(deteccionPurgaService + " DeteccionPurgaService.DocumentosPurgablesAsync(Guid,DateOnly,CancellationToken)",
              deteccionPurgaService + " DeteccionPurgaService.DiagnosticarAsync(DateOnly,CancellationToken)")] = 1,

            // La propuesta acota la anonimización. Se repone el Tenant propietario también en la papelera.
            [(ejecucionPurgaService + " EjecucionPurgaService.DocumentosConPapelera(Guid)",
              ejecucionPurgaService + " EjecucionPurgaService.AnonimizarDocumentosAsync(Guid,Guid,DateOnly,DateTime,CancellationToken)")] = 1,
            // Antes de borrar busca otros Documentos del Tenant propietario, incluso de baja.
            // Esto no cubre las demás columnas de archivo ni hace atómica la comprobación y el borrado.
            [(ejecucionPurgaService + " EjecucionPurgaService.DocumentosConPapelera(Guid)",
              ejecucionPurgaService + " EjecucionPurgaService.BorrarArchivoAsync(Guid,string,Guid,CancellationToken)")] = 1,

            // Las dos direcciones de la cadena incluyen bajas para que eliminar el generado
            // no haga general su renovación. Solo Id, Tenant propietario explícito y RLS.
            [(sustituciones + " DocumentosHechosParaOtroCliente.Sustituciones(IDocumentosQueryContext,Guid)",
              sustituciones + " DocumentosHechosParaOtroCliente.FiltrarAsync(IPlantillasQueryContext,ICentrosQueryContext,ITrabajadoresQueryContext,IDocumentosQueryContext,Guid,IEnumerable<Guid>,Guid?,CancellationToken)")] = 1,
            [(sustituciones + " DocumentosHechosParaOtroCliente.Sustituciones(IDocumentosQueryContext,Guid)",
              sustituciones + " DocumentosHechosParaOtroCliente.TodosLosAjenosAsync(IPlantillasQueryContext,ICentrosQueryContext,ITrabajadoresQueryContext,IDocumentosQueryContext,Guid,IReadOnlyCollection<Guid>,CancellationToken)")] = 1,

            // En la conexión y transacción del guardado de EF, bajo RLS. El DELETE parametriza
            // Tenant propietario y clave. La otra sentencia solo consulta el rol efectivo.
            [(toma + " TomaDeArchivoApuntadoInterceptor.EnElLote(DbCommand,string)",
              toma + " TomaDeArchivoApuntadoInterceptor.QuitarApunteAsync(DbCommand,Guid,string,CancellationToken)")] = 1,
            [(toma + " TomaDeArchivoApuntadoInterceptor.EnElLote(DbCommand,string)",
              toma + " TomaDeArchivoApuntadoInterceptor.EsAprovisionamientoAsync(DbCommand,CancellationToken)")] = 1,

            // El recuento de las tres escrituras de filas decide si hay que subir la versión del estado materializado.
            [(escritorEstadoMaterializado + " EscritorEstadoMaterializado.ContarAsync(string,NpgsqlParameter[],CancellationToken)",
              escritorEstadoMaterializado + " EscritorEstadoMaterializado.EscribirEntidadesAsync(CalculoEstadoMaterializado,CancellationToken)")] = 1,
            [(escritorEstadoMaterializado + " EscritorEstadoMaterializado.ContarAsync(string,NpgsqlParameter[],CancellationToken)",
              escritorEstadoMaterializado + " EscritorEstadoMaterializado.EscribirParesAsync(CalculoEstadoMaterializado,CancellationToken)")] = 1,
            [(escritorEstadoMaterializado + " EscritorEstadoMaterializado.ContarAsync(string,NpgsqlParameter[],CancellationToken)",
              escritorEstadoMaterializado + " EscritorEstadoMaterializado.EscribirPlataformaAsync(CalculoEstadoMaterializado,CancellationToken)")] = 1,

            // La exportación completa incluye la papelera y aplica el filtro del Tenant propietario en la consulta común.
            [(exportacionCompletaTenant + " ExportacionCompletaTenant.ConsultaDeTenant<T>(CaeManagerDbContext,Guid)",
              exportacionCompletaTenant + " ExportacionCompletaTenant.EscribirDocumentosAsync(CaeManagerDbContext,IFileStorageService,ArchivoExportacion,Guid,CancellationToken)")] = 1,
            [(exportacionCompletaTenant + " ExportacionCompletaTenant.ConsultaDeTenant<T>(CaeManagerDbContext,Guid)",
              exportacionCompletaTenant + " ExportacionCompletaTenant.LeerConjunto<T>(CaeManagerDbContext,Guid)")] = 1,
            [(exportacionCompletaTenant + " ExportacionCompletaTenant.ConsultaDeTenant<T>(CaeManagerDbContext,Guid)",
              exportacionObservacionesSombra + " ExportacionObservacionesSombra.Leer(CaeManagerDbContext,Guid)")] = 1,

            // La exportación bloquea la fila del reclamo incierto o estancado y conserva el filtro global.
            [(generadorExportacionCompletaHostedService + " GeneradorExportacionCompletaHostedService.ConLaFilaBloqueada(CaeManagerDbContext,Guid)",
              generadorExportacionCompletaHostedService + " GeneradorExportacionCompletaHostedService.BloquearSiConservaElReclamoAsync(CaeManagerDbContext,Guid,IReadOnlySet<string>,CancellationToken)")] = 1,
            [(generadorExportacionCompletaHostedService + " GeneradorExportacionCompletaHostedService.ConLaFilaBloqueada(CaeManagerDbContext,Guid)",
              generadorExportacionCompletaHostedService + " GeneradorExportacionCompletaHostedService.FallarComoEstancadasAsync(System.Linq.Expressions.Expression<Func<SolicitudExportacionCompleta, bool>>,CancellationToken)")] = 1,

            // Las cuatro retenciones de filas del acceso efectivo comparten la comprobación de retirada en espera.
            [(bloqueoAccesoEfectivo + " BloqueoAccesoEfectivo.RetenerAsync(string,FormattableString,CancellationToken)",
              bloqueoAccesoEfectivo + " BloqueoAccesoEfectivo.RetenerFilasAsync(Guid,Guid[],Guid,Guid,CancellationToken)")] = 4,

            // La comprobación de duplicados por CIF o razón social incluye las bajas del Tenant propietario.
            [(empresaRepository + " EmpresaRepository.EmpresasDelTenantPropietarioIncluyendoBajas()",
              empresaRepository + " EmpresaRepository.ListarIdentidadesIncluyendoBajasAsync(CancellationToken)")] = 1,
            [(empresaRepository + " EmpresaRepository.EmpresasDelTenantPropietarioIncluyendoBajas()",
              empresaRepository + " EmpresaRepository.ListarPorRazonSocialIncluyendoBajasAsync(string,CancellationToken)")] = 1,
            [(empresaRepository + " EmpresaRepository.EmpresasDelTenantPropietarioIncluyendoBajas()",
              empresaRepository + " EmpresaRepository.ObtenerDuplicadaPorCifAsync(string,Guid?,CancellationToken)")] = 1,
            [(empresaRepository + " EmpresaRepository.EmpresasDelTenantPropietarioIncluyendoBajas()",
              empresaRepository + " EmpresaRepository.ObtenerDuplicadaPorRazonSocialAsync(string,Guid?,CancellationToken)")] = 1,
        };
    }
}
