using System.Text.RegularExpressions;
using CaeManager.Architecture.Tests.Soporte;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.Plataforma;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// <b>Las operaciones vigiladas rechazan la transacción del llamante antes de tocar la base y dejar traza.</b>
///
/// <para>
/// Las funciones <c>app_inbound_*</c> que dejan traza en <c>AccesosLecturaInbound</c> la insertan en la misma sentencia que da
/// la lectura. Una transacción del llamante podría borrar la traza al revertirse. Los lectores de Documentos,
/// asignaciones y Trabajadores de Empresas contratistas lo impiden con <c>ExigirFueraDeTransaccion</c>.
/// El análisis usa Roslyn en Debug y Release para
/// comprobar esas guardas y las del cotejo y vínculo por CIF y del registro de lectura en Sesión Privilegiada.
/// Solo el listado documental agrupado con guarda puede usar <c>FromExpression</c>. El cotejo interno exige la
/// transacción del veredicto, bloquea al Trabajador y solo devuelve el resultado de comparar el número.
/// Admite las validaciones iniciales de argumento del cotejo y del registro, y comprueba que la auditoría privada
/// del vínculo por CIF solo se invoca en la operación transaccional inmediata, tras revalidar la Asignación de
/// Cartera y solo para el resultado Vinculado.
/// </para>
///
/// <para>
/// También vigila que las clases concretas de los lectores entre Tenants y del adaptador de veredictos solo se nombren
/// en su registro de dependencias. Comprueba los fuentes (.cs y .razor) y el IL de los ensamblados de
/// <c>src</c>. Instanciarlas directamente se saltaría la lista de consumidores de
/// <see cref="ConsumidoresDelLectorInboundAcotadosTests"/>, que mira las interfaces.
/// </para>
///
/// <para>
/// Límites conocidos: una instancia creada por reflexión con un nombre que se arma en tiempo de ejecución no la ve ni el
/// fuente ni el IL. La ausencia de traza de la función de la excepción se comprueba en las migraciones y en integración.
/// </para>
/// </summary>
public class LectoresInboundGuardadosTests
{
    private const string Guarda = "ExigirFueraDeTransaccion";
    private const string RegistroDi = "CaeManager.Infrastructure/DependencyInjection/InfrastructureServiceCollectionExtensions.cs";
    private const string Cotejar = nameof(CotejoCifInboundEnBase) + "." + nameof(CotejoCifInboundEnBase.CotejarAsync);
    private const string Registrar = nameof(RegistroLecturaSesionPrivilegiada) + "." + nameof(RegistroLecturaSesionPrivilegiada.RegistrarAsync);
    private const string AuditarVinculo = nameof(VinculoContratoPorCifEnBase) + ".AuditarAsync";

    private static readonly (Type Tipo, string Ruta)[] Lectores =
    [
        (typeof(LectorDocumentosInboundEnBase), "CaeManager.Infrastructure/Inbound/Autorizacion/LectorDocumentosInboundEnBase.cs"),
        (typeof(LectorAsignacionesContratoTceEnBase), "CaeManager.Infrastructure/Inbound/Autorizacion/LectorAsignacionesContratoTceEnBase.cs"),
        (typeof(LectorTrabajadoresContratistasEnBase), "CaeManager.Infrastructure/Inbound/Autorizacion/LectorTrabajadoresContratistasEnBase.cs"),
    ];

    private static readonly (Type Tipo, string Ruta)[] AdaptadoresAcotados =
    [
        .. Lectores,
        (typeof(SerializacionFechasDocumentoOriginal), "CaeManager.Infrastructure/Inbound/Persistence/SerializacionFechasDocumentoOriginal.cs"),
    ];

    private static readonly (Type Tipo, string Ruta)[] OperacionesConGuarda =
    [
        .. Lectores,
        (typeof(CotejoCifInboundEnBase), "CaeManager.Infrastructure/Inbound/Autorizacion/CotejoCifInboundEnBase.cs"),
        (typeof(VinculoContratoPorCifEnBase), "CaeManager.Infrastructure/Inbound/Autorizacion/VinculoContratoPorCifEnBase.cs"),
        (typeof(RegistroLecturaSesionPrivilegiada), "CaeManager.Infrastructure/Plataforma/RegistroLecturaSesionPrivilegiada.cs"),
    ];

    /// <summary>
    /// Métodos que tocan la base sin la guarda, con la única función que pueden nombrar y su motivo. La excepción
    /// no cubre lecturas por expresión, cuyo nombre SQL solo aparece en el mapeo de EF. Medido al crearla:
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

    // Los usings implícitos del SDK; la compilación de ejemplo no los añade.
    private const string UsingsImplicitos =
        "global using System; global using System.Collections.Generic; global using System.Linq; " +
        "global using System.Threading; global using System.Threading.Tasks;\n";

    [Fact]
    public void Toda_operacion_vigilada_que_toca_la_base_pasa_primero_por_la_guarda()
    {
        foreach (var (tipo, ruta) in OperacionesConGuarda)
        {
            var analisis = Analizar(File.ReadAllText(RutaEnSrc(ruta)), tipo.Name);

            analisis.Fallos.Should().BeEmpty($"{tipo.Name}: la traza no puede depender del commit de quien llama");
            analisis.Guardados.Should().NotBeEmpty($"control: el análisis ve los métodos guardados de {tipo.Name}");
        }
    }

    [Fact]
    public void La_lectura_de_Sistema_para_el_indice_confirma_su_traza_fuera_de_la_transaccion()
    {
        const string clase = "LectorIndiceInboundEnBase";
        var fuente = File.ReadAllText(RutaEnSrc($"CaeManager.Infrastructure/Inbound/Autorizacion/{clase}.cs"));
        Protegido(fuente).Should().BeTrue();
        Protegido(fuente.Replace("ExigirFueraDeTransaccion();", "", StringComparison.Ordinal)).Should().BeFalse();
        Protegido(fuente.Replace("dbContext.Database.CurrentTransaction is not null || ", "", StringComparison.Ordinal))
            .Should().BeFalse();
        Protegido(fuente.Replace(" || System.Transactions.Transaction.Current is not null", "", StringComparison.Ordinal))
            .Should().BeFalse();

        static bool Protegido(string codigo)
        {
            var metodos = CSharpSyntaxTree.ParseText(codigo).GetRoot().DescendantNodes()
                .OfType<MethodDeclarationSyntax>().ToDictionary(m => m.Identifier.ValueText);
            static string Texto(SyntaxNode nodo) => string.Concat(nodo.DescendantTokens().Select(t => t.Text));
            return metodos["ExigirFueraDeTransaccion"].Body?.Statements is [IfStatementSyntax { Statement: ThrowStatementSyntax } guarda]
                && Texto(guarda.Condition) == "dbContext.Database.CurrentTransactionisnotnull||System.Transactions.Transaction.Currentisnotnull"
                && metodos["LeerAsync"].Body?.Statements is [var primero, var lectura, ..]
                && Texto(primero) == "ExigirFueraDeTransaccion();"
                && Texto(lectura) == "varfilas=awaitdbContext.Tenants.Where(t=>t.Id==dbContext.TenantPropietarioId)"
                    + ".Select(t=>(Guid?)t.Id).DefaultIfEmpty().SelectMany(_=>Documentos(contratoId)).ToListAsync(ct);";
        }
    }

    [Theory]
    [InlineData(typeof(LectorDocumentosInboundEnBase), new[] { "DocumentosAutorizadosAsync", "ArchivoAutorizadoAsync", "AperturaSombraAsync" })]
    [InlineData(typeof(LectorAsignacionesContratoTceEnBase), new[] { "AsignacionesDelContratoAsync" })]
    [InlineData(typeof(LectorTrabajadoresContratistasEnBase), new[] { "TrabajadoresDelContratoAsync" })]
    [InlineData(typeof(CotejoCifInboundEnBase), new[] { nameof(CotejoCifInboundEnBase.CotejarAsync) })]
    [InlineData(typeof(VinculoContratoPorCifEnBase), new[] { nameof(VinculoContratoPorCifEnBase.VincularAsync), "AuditarAsync" })]
    [InlineData(typeof(RegistroLecturaSesionPrivilegiada), new[] { nameof(RegistroLecturaSesionPrivilegiada.RegistrarAsync) })]
    public void Control_el_analisis_ve_cada_metodo_guardado(Type tipo, string[] guardados)
    {
        var analisis = Analizar(Fuente(tipo), tipo.Name);
        analisis.Fallos.Should().BeEmpty();
        analisis.Guardados.Should().BeEquivalentTo(guardados);
    }

    [Theory]
    [InlineData("await dbContext.FromExpression(() => new[] { contratoAccesoId }.AsQueryable()).ToListAsync(cancellationToken)", "FromExpression")]
    [InlineData("Originales([contratoAccesoId])", "Originales")]
    [InlineData("ContratosVigentes([contratoAccesoId])", "ContratosVigentes")]
    [InlineData("await dbContext.FromExpression(Originales([contratoAccesoId])).ToListAsync(cancellationToken)", "FromExpression")]
    public void Control_la_excepcion_sin_guarda_no_admite_lecturas_por_expresion(string lectura, string nombre)
    {
        const string original = "        var fila = await dbContext.Database.SqlQuery<FilaAutorizacion>";
        var fuente = Fuente(typeof(LectorDocumentosInboundEnBase));
        fuente.Should().Contain(original);

        // Se conserva la única función SQL permitida para aislar el fallo de la lectura añadida.
        var mutado = fuente.Replace(original, $"        var adicional = {lectura};\n{original}", StringComparison.Ordinal);
        Analizar(mutado, nameof(LectorDocumentosInboundEnBase)).Fallos.Should().BeEquivalentTo(
            SinTransaccionesFueraDeEfTests.Configuraciones.Select(c =>
                $"{c.Nombre}: LectorDocumentosInboundEnBase.AutorizacionDelContratoAsync usa {nombre} fuera del listado documental guardado"));
    }

    [Theory]
    [InlineData("var filas = await dbContext.Database.SqlQuery<FilaDocumento>", "DocumentosAutorizadosAsync")]
    [InlineData("var fila = await dbContext.Database.SqlQuery<FilaArchivo>", "ArchivoAutorizadoAsync")]
    [InlineData("var fila = await dbContext.Database.SqlQuery<FilaSombra>", "AperturaSombraAsync")]
    public void Control_ni_el_listado_de_un_contrato_ni_el_archivo_admiten_FromExpression_con_guarda(string original, string metodo)
    {
        const string lectura = "var adicional = await dbContext.FromExpression(ContratosVigentes([contratoAccesoId])).ToListAsync(cancellationToken);";
        var fuente = Fuente(typeof(LectorDocumentosInboundEnBase));
        fuente.Should().Contain($"ExigirFueraDeTransaccion();\n        {original}");

        var mutado = fuente.Replace(original, $"{lectura}\n        {original}", StringComparison.Ordinal);
        Analizar(mutado, nameof(LectorDocumentosInboundEnBase)).Fallos.Should().BeEquivalentTo(
            SinTransaccionesFueraDeEfTests.Configuraciones.Select(c =>
                $"{c.Nombre}: LectorDocumentosInboundEnBase.{metodo} usa FromExpression fuera del listado documental guardado"));
    }

    [Theory]
    [InlineData("dbContext != contextoVeredicto || ", "")]
    [InlineData("dbContext.Database.CurrentTransaction is null", "dbContext.Database.CurrentTransaction is not null")]
    [InlineData("is null\n            || System.Transactions.Transaction.Current is not null", "is null")]
    [InlineData("if (!bloqueado)", "if (bloqueado)")]
    [InlineData("tenantOrigen, contratoId, documentoId, trabajadorId)", "tenantOrigen, contratoId, trabajadorId, documentoId)")]
    [InlineData("var numeros =", "var adicional = Originales([contratoId]); var numeros =")]
    [InlineData("var numeros =", "await dbContext.ContratosAcceso.ToListAsync(dentro); var numeros =")]
    [InlineData("numeros.Count == 1 && ", "")]
    public void Control_el_cotejo_exige_su_transaccion_bloqueo_y_lectura_unica(string original, string mutado)
    {
        var fuente = Fuente(typeof(LectorDocumentosInboundEnBase));
        fuente.Should().Contain(original);
        Analizar(fuente.Replace(original, mutado, StringComparison.Ordinal), nameof(LectorDocumentosInboundEnBase))
            .Fallos.Should().BeEquivalentTo(SinTransaccionesFueraDeEfTests.Configuraciones.Select(c =>
                $"{c.Nombre}: {FalloDeCotejo}"));
    }

    [Fact]
    public void Control_el_listado_agrupado_no_puede_bloquear_al_trabajador()
    {
        const string original = "var ids = contratoAccesoIds.Distinct().ToArray();";
        const string consulta = "var adicional = BloqueoDelOriginal(dbContext.ContratosAcceso, Guid.Empty, Guid.Empty, Guid.Empty, Guid.Empty);";
        var fuente = Fuente(typeof(LectorDocumentosInboundEnBase));
        var mutado = fuente.Replace(original, $"{consulta}\n        {original}", StringComparison.Ordinal);
        Analizar(mutado, nameof(LectorDocumentosInboundEnBase)).Fallos.Should().BeEquivalentTo(
            SinTransaccionesFueraDeEfTests.Configuraciones.Select(c =>
                $"{c.Nombre}: LectorDocumentosInboundEnBase.DocumentosAutorizadosAsync usa BloqueoDelOriginal fuera del cotejo"));
    }

    [Fact]
    public void Control_el_listado_agrupado_no_puede_usar_la_consulta_del_cotejo()
    {
        const string original = "var ids = contratoAccesoIds.Distinct().ToArray();";
        const string consulta = "var adicional = NumeroDelOriginal(dbContext.ContratosAcceso, Guid.Empty, Guid.Empty, Guid.Empty);";
        var fuente = Fuente(typeof(LectorDocumentosInboundEnBase));
        var mutado = fuente.Replace(original, $"{consulta}\n        {original}", StringComparison.Ordinal);
        Analizar(mutado, nameof(LectorDocumentosInboundEnBase)).Fallos.Should().BeEquivalentTo(
            SinTransaccionesFueraDeEfTests.Configuraciones.Select(c =>
                $"{c.Nombre}: LectorDocumentosInboundEnBase.DocumentosAutorizadosAsync usa NumeroDelOriginal fuera del cotejo"));
    }

    [Fact]
    public void Control_el_listado_agrupado_sin_guarda_pierde_la_exencion_de_FromExpression()
    {
        const string original = "ExigirFueraDeTransaccion();\n        cancellationToken.ThrowIfCancellationRequested();";
        var fuente = Fuente(typeof(LectorDocumentosInboundEnBase));
        fuente.Should().Contain(original);

        var mutado = fuente.Replace(original, "cancellationToken.ThrowIfCancellationRequested();", StringComparison.Ordinal);
        const string clave = "LectorDocumentosInboundEnBase.DocumentosAutorizadosAsync";
        Analizar(mutado, nameof(LectorDocumentosInboundEnBase)).Fallos.Should().BeEquivalentTo(
            SinTransaccionesFueraDeEfTests.Configuraciones.SelectMany(c => new[]
            {
                $"{c.Nombre}: {clave} usa FromExpression fuera del listado documental guardado",
                $"{c.Nombre}: {clave} toca la base sin empezar por la guarda de transacción",
            }));
    }

    [Theory]
    [InlineData("OtroLector", "DocumentosAutorizadosAsync")]
    [InlineData(nameof(LectorDocumentosInboundEnBase), "OtroListadoAsync")]
    public void Control_el_listado_agrupado_con_guarda_no_admite_FromExpression_en_otra_clase_o_metodo(string clase, string metodo)
    {
        // Al cambiar el nombre del método, el lector deja de implementar la interfaz.
        var mutado = Fuente(typeof(LectorDocumentosInboundEnBase))
            .Replace(", ILectorDocumentosInbound", "", StringComparison.Ordinal)
            .Replace(nameof(LectorDocumentosInboundEnBase), clase, StringComparison.Ordinal)
            .Replace(nameof(LectorDocumentosInboundEnBase.DocumentosAutorizadosAsync), metodo, StringComparison.Ordinal);

        // Otra clase también pierde la excepción de AutorizacionDelContratoAsync. Exigimos el fallo del listado.
        var fallos = Analizar(mutado, clase).Fallos;
        foreach (var (configuracion, _) in SinTransaccionesFueraDeEfTests.Configuraciones)
            fallos.Should().Contain($"{configuracion}: {clase}.{metodo} usa FromExpression fuera del listado documental guardado");
    }

    /// <summary>
    /// Mata la ceguera: cada mutación del fuente real tiene que dar rojo. La primera es la de la revisión de la #349, un
    /// <c>return</c> anticipado que deja intactas la guarda y sus dos condiciones.
    /// </summary>
    [Theory]
    [MemberData(nameof(Mutaciones))]
    public void Control_cada_mutacion_que_salta_la_guarda_da_rojo(string lector, string original, string mutado, string motivo)
    {
        var tipo = OperacionesConGuarda.Single(l => l.Tipo.Name == lector).Tipo;
        var fuente = Fuente(tipo);
        fuente.Should().Contain(original, $"control: la mutación «{motivo}» parte del fuente real");

        // Rojo por la regla y no porque el mutante no compile en el análisis.
        Analizar(fuente.Replace(original, mutado, StringComparison.Ordinal), lector).Fallos
            .Should().NotBeEmpty(motivo).And.NotContain(f => f.Contains("no compila", StringComparison.Ordinal), motivo);
    }

    public static TheoryData<string, string, string, string> Mutaciones() => new()
    {
        {
            nameof(LectorDocumentosInboundEnBase),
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
            nameof(LectorAsignacionesContratoTceEnBase),
            "        ExigirFueraDeTransaccion();\n        var testigo",
            "        var testigo",
            "la lectura de asignaciones del Tenant TCE sin la llamada a la guarda"
        },
        {
            nameof(LectorAsignacionesContratoTceEnBase),
            "        ExigirFueraDeTransaccion();\n        var testigo",
            "        if (contratoAccesoId == Guid.Empty) return [];\n        ExigirFueraDeTransaccion();\n        var testigo",
            "un return anticipado antes de la guarda en la lectura de asignaciones"
        },
        {
            nameof(LectorAsignacionesContratoTceEnBase),
            "        ExigirFueraDeTransaccion();\n",
            "        try { ExigirFueraDeTransaccion(); } catch (InvalidOperationException) { }\n",
            "una guarda cuyo rechazo se traga"
        },
        {
            nameof(LectorAsignacionesContratoTceEnBase),
            "{\n    public async Task<IReadOnlyList<AsignacionContratoTceLeida>>",
            "{\n    private Microsoft.EntityFrameworkCore.Infrastructure.DatabaseFacade Fachada { get; } = dbContext.Database;\n\n" +
            "    public async Task<IReadOnlyList<AsignacionContratoTceLeida>>",
            "la base en una propiedad inicializada fuera de los métodos"
        },
        {
            nameof(LectorAsignacionesContratoTceEnBase),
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
            nameof(LectorAsignacionesContratoTceEnBase),
            "    // La reserva confirma la traza",
            "    public Task<int> OtroAsync(CancellationToken ct) => dbContext.Database.ExecuteSqlAsync($\"SELECT 1\", ct);\n\n" +
            "    // La reserva confirma la traza",
            "un método nuevo, con cuerpo de expresión, que toca la base sin la guarda"
        },
        {
            nameof(LectorDocumentosInboundEnBase),
            "    private void ExigirFueraDeTransaccion()",
            "    [System.Diagnostics.Conditional(\"DEBUG\")]\n    private void ExigirFueraDeTransaccion()",
            "una guarda que el compilador quita en Release"
        },
        {
            nameof(LectorAsignacionesContratoTceEnBase),
            "    private sealed class FilaAsignacion\n",
            "    private sealed class Ejecutor(CaeManagerDbContext db)\n    {\n" +
            "        public Task<int> LeerAsync() => db.Database.ExecuteSqlAsync($\"SELECT 1\");\n    }\n\n" +
            "    private sealed class FilaAsignacion\n",
            "una clase auxiliar anidada que ejecuta SQL por cuenta del lector"
        },
        {
            nameof(LectorAsignacionesContratoTceEnBase),
            "        return filas\n",
            "        Func<Task<int>> diferida = () => dbContext.Database.ExecuteSqlAsync($\"SELECT 1\");\n        return filas\n",
            "SQL en una lambda que podría ejecutarse después de la guarda"
        },
        {
            nameof(CotejoCifInboundEnBase),
            "        ArgumentException.ThrowIfNullOrWhiteSpace(cifNormalizado);",
            "        if (string.IsNullOrWhiteSpace(cifNormalizado)) return RespuestaCotejoCif.SinCoincidencia;",
            "un retorno previo a la guarda del cotejo en lugar de la validación de argumento"
        },
        {
            nameof(VinculoContratoPorCifEnBase),
            "dbContext.Database.CurrentTransaction is not null || System.Transactions.Transaction.Current is not null",
            "dbContext.Database.CurrentTransaction is not null && System.Transactions.Transaction.Current is not null",
            "el vínculo permite una transacción de un solo tipo"
        },
        {
            nameof(VinculoContratoPorCifEnBase),
            "    private async Task AuditarAsync",
            "    public Task AuditarSinGuardaAsync(Guid contratoAccesoId) => AuditarAsync(contratoAccesoId, default);\n\n" +
            "    private async Task AuditarAsync",
            "la fila de auditoría del vínculo se puede escribir por una segunda ruta"
        },
        {
            nameof(RegistroLecturaSesionPrivilegiada),
            "if (dbContext.Database.CurrentTransaction is not null || System.Transactions.Transaction.Current is not null)",
            "if (dbContext.Database.CurrentTransaction is not null)",
            "el registro deja pasar una transacción ambiental"
        },
    };

    [Fact]
    public void Control_la_auditoria_posterior_al_commit_da_rojo()
    {
        const string auditoria = "if (resultado == ResultadoVinculoPorCif.Vinculado)\n" +
                                 "                        await AuditarAsync(contratoAccesoId, ct);";
        const string fin = "cancellationToken: cancellationToken);";
        var fuente = Fuente(typeof(VinculoContratoPorCifEnBase));
        fuente.Should().Contain(auditoria).And.Contain(fin).And.Contain("return await dbContext.Database");
        var mutado = fuente.Replace(auditoria, "", StringComparison.Ordinal)
            .Replace("return await dbContext.Database", "var confirmado = await dbContext.Database", StringComparison.Ordinal)
            .Replace(fin, fin + "\n            if (confirmado == ResultadoVinculoPorCif.Vinculado)\n" +
                          "                await AuditarAsync(contratoAccesoId, cancellationToken);\n" +
                          "            return confirmado;", StringComparison.Ordinal);
        ExigirFalloDeAuditoria(mutado);
    }

    [Theory]
    [InlineData("string valor;", "string valor = string.Empty;")]
    [InlineData("falloDeConsulta = ex;\n                        throw;",
        "falloDeConsulta = ex;\n                        valor = nameof(ResultadoVinculoPorCif.Vinculado);")]
    [InlineData("if (!await revalidarCartera(ct))\n                        throw new CarteraPerdidaEnVinculoException();", "")]
    [InlineData("resultado == ResultadoVinculoPorCif.Vinculado", "resultado != ResultadoVinculoPorCif.Vinculado")]
    public void Control_alterar_la_consulta_la_revalidacion_o_la_condicion_de_auditoria_da_rojo(string original, string mutado)
    {
        var fuente = Fuente(typeof(VinculoContratoPorCifEnBase));
        fuente.Should().Contain(original);
        ExigirFalloDeAuditoria(fuente.Replace(original, mutado, StringComparison.Ordinal));
    }

    private static void ExigirFalloDeAuditoria(string fuente) =>
        Analizar(fuente, nameof(VinculoContratoPorCifEnBase)).Fallos.Should().NotBeEmpty()
            .And.OnlyContain(f => f.EndsWith(FalloDeAuditoria, StringComparison.Ordinal));

    /// <summary>
    /// A-5, ronda 2 del revisor-puente: la excepción de la operación que VincularAsync pasa a ExecuteInTransactionAsync no
    /// cubre otra lambda del mismo método ni la misma forma en otro método guardado. Cada mutante da rojo solo por la regla de
    /// la lambda, también cuando la lambda toca la base por una consulta IQueryable ya construida.
    /// </summary>
    [Theory]
    [MemberData(nameof(MutacionesDeLaExcepcionDelVinculo))]
    public void Control_la_excepcion_del_vinculo_no_cubre_otra_lambda_ni_otro_metodo(string original, string mutado, string metodo)
    {
        var fuente = Fuente(typeof(VinculoContratoPorCifEnBase));
        fuente.Should().Contain(original, "control: la mutación parte del fuente real");

        Analizar(fuente.Replace(original, mutado, StringComparison.Ordinal), nameof(VinculoContratoPorCifEnBase)).Fallos
            .Should().NotBeEmpty().And.OnlyContain(f => f.EndsWith(
                $"{nameof(VinculoContratoPorCifEnBase)}.{metodo} toca la base dentro de una lambda o una función local",
                StringComparison.Ordinal));
    }

    [Fact]
    public void Control_un_auxiliar_que_solo_recibe_IQueryable_no_puede_devolver_una_consulta_diferida()
    {
        const string original = "    private async Task AuditarAsync";
        const string auxiliar =
            "    private static Func<Task<string>> Diferir(IQueryable<string> consulta) => () => consulta.SingleAsync();\n\n";
        var fuente = Fuente(typeof(VinculoContratoPorCifEnBase));
        fuente.Should().Contain(original);

        var fallos = Analizar(fuente.Replace(original, auxiliar + original, StringComparison.Ordinal),
            nameof(VinculoContratoPorCifEnBase)).Fallos;
        fallos.Should().Contain(f => f.EndsWith("VinculoContratoPorCifEnBase.Diferir toca la base dentro de una lambda o una función local",
            StringComparison.Ordinal)).And.NotContain(f => f.Contains("no compila", StringComparison.Ordinal));
    }

    public static TheoryData<string, string, string> MutacionesDeLaExcepcionDelVinculo() => new()
    {
        {
            "                .TagWith(\"Vínculo por CIF bajo bloqueo del contrato\");\n",
            "                .TagWith(\"Vínculo por CIF bajo bloqueo del contrato\");\n" +
            "            Func<Task<string>> diferida = () => consulta.SingleAsync();\n",
            nameof(VinculoContratoPorCifEnBase.VincularAsync)
        },
        {
            "    private async Task AuditarAsync",
            "    public async Task<string> OtraAsync(Guid contratoAccesoId)\n    {\n" +
            "        if (dbContext.Database.CurrentTransaction is not null || System.Transactions.Transaction.Current is not null)\n" +
            "            throw new InvalidOperationException(\"Sin transacción del llamante.\");\n" +
            "        var consulta = dbContext.Database\n" +
            "            .SqlQuery<string>($\"SELECT app_inbound_vincular_contrato_por_cif({contratoAccesoId}, {contratoAccesoId}) AS \\\"Value\\\"\");\n" +
            "        return await dbContext.Database.CreateExecutionStrategy().ExecuteInTransactionAsync(\n" +
            "            async ct => await consulta.SingleAsync(ct), verifySucceeded: _ => Task.FromResult(false), cancellationToken: default);\n" +
            "    }\n\n" +
            "    private async Task AuditarAsync",
            "OtraAsync"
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
    public void Solo_el_lector_documental_usa_FromExpression_en_src()
    {
        var lector = Lectores.Single(l => l.Tipo == typeof(LectorDocumentosInboundEnBase));
        var usos = new List<string>();
        foreach (var archivo in FuentesDeSrc.Archivos().Where(a => !a.EndsWith(".resx", StringComparison.OrdinalIgnoreCase)))
        {
            var texto = File.ReadAllText(archivo);
            var razor = archivo.EndsWith(".razor", StringComparison.OrdinalIgnoreCase);
            if (UsosDeFromExpression(texto, razor).Count > 0)
                usos.Add(FuentesDeSrc.Relativa(archivo));
        }

        usos.Should().Equal([$"src/{lector.Ruta}"], "el análisis de la guarda solo protege el listado de ese lector");
    }

    [Fact]
    public void Control_el_escaneo_ve_la_lectura_nueva_y_las_dos_del_listado_guardado()
    {
        const string otro = UsingsImplicitos +
            "class Otro { object Leer(Microsoft.EntityFrameworkCore.DbContext db, " +
            "System.Linq.Expressions.Expression<Func<IQueryable<Guid>>> consulta) => db.FromExpression<Guid>(consulta); }";
        UsosDeFromExpression(otro, razor: false).Should().Equal([2]);
        var fuente = Fuente(typeof(LectorDocumentosInboundEnBase));
        UsosDeFromExpression(fuente, razor: false).Should().HaveCount(2);
        Analizar(fuente, nameof(LectorDocumentosInboundEnBase)).Fallos.Should().BeEmpty();
    }

    // El escaneo no ve una llamada por reflexión si el nombre se arma en tiempo de ejecución.
    private static List<int> UsosDeFromExpression(string texto, bool razor) =>
        Menciones(texto, "FromExpression", razor, esRegistro: false);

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
        foreach (var fichero in ficheros)
        {
            var relativa = Path.GetRelativePath(src, fichero).Replace('\\', '/');
            var texto = File.ReadAllText(fichero);
            var razor = fichero.EndsWith(".razor", StringComparison.Ordinal);
            foreach (var (tipo, ruta) in AdaptadoresAcotados.Where(l => relativa != l.Ruta))
            {
                foreach (var linea in Menciones(texto, tipo.Name, razor, relativa == RegistroDi))
                {
                    if (linea > 0)
                        infractoras.Add($"{relativa}:{linea} {tipo.Name}");
                    else
                        enElRegistro++;
                }
            }
        }

        infractoras.Should().BeEmpty("solo el registro de dependencias crea los lectores; otro sitio se saltaría a sus consumidores acotados");
        enElRegistro.Should().Be(AdaptadoresAcotados.Length, "control: el registro nombra cada implementación concreta una vez");
    }

    [Fact]
    public void Ningun_ensamblado_de_src_nombra_las_clases_concretas_en_su_IL_fuera_de_su_registro()
    {
        string[] ensamblados =
            ["CaeManager.Domain", "CaeManager.Application", "CaeManager.Infrastructure", "CaeManager.Web", "CaeManager.Migrations.PostgreSQL"];

        foreach (var (tipo, _) in AdaptadoresAcotados)
        {
            ensamblados.Select(ReflexionArquitecturaHelper.CargarAssembly)
                .SelectMany(a => ReflexionArquitecturaHelper.TiposQueNombranTipoEnIl(a, tipo))
                .Select(Exterior)
                .Where(t => t != tipo)
                .Distinct()
                .Should().BeEquivalentTo(
                    [typeof(CaeManager.Infrastructure.DependencyInjection.InfrastructureServiceCollectionExtensions)],
                    $"{tipo.Name}: un new, un ActivatorUtilities o un typeof fuera del registro crearía el lector sin pasar por él");
        }
    }

    private static Type Exterior(Type tipo)
    {
        while (tipo.DeclaringType is { } contenedor)
            tipo = contenedor;
        return tipo;
    }

    [Fact]
    public void Control_el_escaneo_del_fuente_ve_un_new_un_alias_y_un_nombre_en_cadena()
    {
        const string nombre = nameof(LectorAsignacionesContratoTceEnBase);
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

        if (!PrefiltroDeFuentes.PuedeNombrar(texto, nombre))
            return [];

        // Debug, Release y sin símbolos, como SinTransaccionesFueraDeEfTests.Cadenas: un new bajo #if !DEBUG solo existe en
        // Release, y el IL que ven los tests es el de Debug. Cada token cuenta una vez.
        var lineas = new List<int>();
        var vistos = new HashSet<int>();
        var tokens = SinTransaccionesFueraDeEfTests.OpcionesQueCambianElArbol(texto)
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
            // El ensamblado de ejemplo necesita el contrato interno real, también al mutar el nombre del lector.
            if (fuente.Contains("ICotejoIdentidadDocumentoInbound", StringComparison.Ordinal))
            {
                var contrato = RutaEnSrc("CaeManager.Infrastructure/Inbound/Autorizacion/ICotejoIdentidadDocumentoInbound.cs");
                compilacion = compilacion.AddSyntaxTrees(CSharpSyntaxTree.ParseText(File.ReadAllText(contrato), opciones, contrato));
            }

            var modelo = compilacion.GetSemanticModel(arbol);
            var errores = compilacion.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
            if (errores.Count > 0)
            {
                fallos.Add($"{configuracion}: el fuente no compila en el análisis: {errores[0]}");
                continue;
            }

            var declaracion = arbol.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>().Single(c => c.Identifier.ValueText == clase);
            var guarda = declaracion.Members.OfType<MethodDeclarationSyntax>().SingleOrDefault(m => m.Identifier.ValueText == Guarda);
            if (guarda is null && clase != nameof(VinculoContratoPorCifEnBase) && clase != nameof(RegistroLecturaSesionPrivilegiada))
            {
                fallos.Add($"{configuracion}: falta la guarda {Guarda}");
                continue;
            }

            var simboloGuarda = guarda is null ? null : modelo.GetDeclaredSymbol(guarda);
            if (guarda is not null)
            {
                if (guarda.Body?.Statements is not [IfStatementSyntax si] || !RechazaTransacciones(modelo, si, devuelveFalse: false))
                    fallos.Add($"{configuracion}: {Guarda} debe lanzar si hay una transacción de EF o ambiental");
                if (simboloGuarda!.GetAttributes().Length > 0)
                    fallos.Add($"{configuracion}: {Guarda} lleva atributos; uno como [Conditional] la quitaría al compilar");
            }

            // Los únicos tipos del fichero son el lector y sus formas de fila, que no tocan la base: una clase auxiliar (anidada
            // o no) podría ejecutar SQL por cuenta de un método sin guarda.
            foreach (var otro in arbol.GetRoot().DescendantNodes().OfType<BaseTypeDeclarationSyntax>().Where(t => t != declaracion))
            {
                if (otro.Parent != declaracion || !otro.Identifier.ValueText.StartsWith("Fila", StringComparison.Ordinal))
                    fallos.Add($"{configuracion}: el fichero de {clase} declara {otro.Identifier.ValueText}; solo caben formas de fila anidadas Fila*");
                else if (otro is TypeDeclarationSyntax fila && fila.Members.Any(m => TocaLaBase(modelo, m, out _) != false))
                    fallos.Add($"{configuracion}: {otro.Identifier.ValueText} toca la base");
            }

            foreach (var miembro in declaracion.Members)
            {
                if (miembro == guarda || miembro is BaseTypeDeclarationSyntax)
                    continue;

                var tocaLaBase = TocaLaBase(modelo, miembro, out var sinResolver);
                if (tocaLaBase is null)
                {
                    fallos.Add($"{configuracion}: una expresión de {clase} no resuelve: {sinResolver}");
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
                var empiezaPorLaGuarda = EmpiezaPorLaGuarda(modelo, metodo, clave, simboloGuarda);

                if (clase == nameof(LectorDocumentosInboundEnBase) && nombre == "CoincideIdentidadBajoBloqueoAsync")
                {
                    if (!EsCotejoBajoBloqueo(modelo, metodo))
                        fallos.Add($"{configuracion}: {FalloDeCotejo}");
                    continue;
                }

                foreach (var consulta in new[] { "NumeroDelOriginal", "BloqueoDelOriginal" })
                    if (UsaConsultaDelCotejo(modelo, metodo, consulta))
                        fallos.Add($"{configuracion}: {clave} usa {consulta} fuera del cotejo");

                if (!empiezaPorLaGuarda || clase != nameof(LectorDocumentosInboundEnBase)
                    || nombre != nameof(LectorDocumentosInboundEnBase.DocumentosAutorizadosAsync)
                    || modelo.GetDeclaredSymbol(metodo) is not { Arity: 0, Parameters: [{ Type: var ids }, { Type: var cancelacion }] }
                    || ids.ToDisplayString() != "System.Collections.Generic.IReadOnlyCollection<System.Guid>"
                    || cancelacion.ToDisplayString() != "System.Threading.CancellationToken")
                {
                    var lectura = metodo.DescendantNodes().OfType<SimpleNameSyntax>().FirstOrDefault(n =>
                        modelo.GetSymbolInfo(n).Symbol is IMethodSymbol { Name: "FromExpression" }
                            or IMethodSymbol { IsStatic: false, ContainingType.Name: nameof(FuncionesLecturaDocumentalInbound) });
                    if (lectura is not null)
                        fallos.Add($"{configuracion}: {clave} usa {lectura.Identifier.ValueText} fuera del listado documental guardado");
                }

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

                // Una lambda o función local que toque la base (también por una consulta IQueryable ya construida) podría
                // ejecutarse después, fuera de la guarda (devuelta o guardada); el SQL va en el cuerpo del método. Única
                // excepción, A-5 (2026-12-12): la operación que VincularAsync pasa a ExecuteInTransactionAsync de la
                // estrategia de ejecución, que se ejecuta en el acto, después de la guarda, en la transacción propia que
                // revalida la Asignación de Cartera con el contrato bloqueado.
                if (metodo.DescendantNodes().Where(n => n is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax)
                    .Where(f => !(clave == VincularBajoTransaccionPropia && EsOperacionDeTransaccionPropia(f)))
                    .Any(f => f.DescendantNodes().OfType<ExpressionSyntax>().Any(e =>
                        (EsDeLaBase(modelo.GetTypeInfo(e).Type) || EsConsulta(modelo.GetTypeInfo(e).Type))
                        && modelo.GetSymbolInfo(e).Symbol is not ITypeSymbol)))
                    fallos.Add($"{configuracion}: {clave} toca la base dentro de una lambda o una función local");

                if (clave == AuditarVinculo)
                {
                    if (AuditoriaSoloDesdeVinculoGuardado(modelo, declaracion, metodo, simboloGuarda))
                        guardados.Add(nombre);
                    else
                        fallos.Add($"{configuracion}: {FalloDeAuditoria}");
                }
                else if (empiezaPorLaGuarda)
                    guardados.Add(nombre);
                else
                    fallos.Add($"{configuracion}: {clave} toca la base sin empezar por la guarda de transacción");
            }
        }

        return new Analisis(fallos, [.. guardados]);
    }

    private const string FalloDeCotejo = "El cotejo interno exige la transacción del veredicto, el bloqueo del Trabajador y una sola relectura";

    private static bool UsaConsultaDelCotejo(SemanticModel modelo, MethodDeclarationSyntax metodo, string consulta) =>
        metodo.DescendantNodes().OfType<SimpleNameSyntax>().Any(n => n.Identifier.ValueText == consulta
            && modelo.GetSymbolInfo(n).Symbol is IMethodSymbol { ContainingType.Name: nameof(FuncionesLecturaDocumentalInbound) });

    // Comparamos la secuencia completa sin comentarios ni espacios. Comprobar solo la guarda inversa
    // permitiría intercalar un listado o una apertura cuya traza pudiera borrarse al revertir el veredicto.
    private static bool EsCotejoBajoBloqueo(SemanticModel modelo, MethodDeclarationSyntax metodo) =>
        modelo.GetDeclaredSymbol(metodo) is { ExplicitInterfaceImplementations: [var contrato] }
        && contrato.ContainingType.ToDisplayString() == "CaeManager.Infrastructure.Inbound.Autorizacion.ICotejoIdentidadDocumentoInbound"
        && UsaConsultaDelCotejo(modelo, metodo, "BloqueoDelOriginal")
        && UsaConsultaDelCotejo(modelo, metodo, "NumeroDelOriginal")
        && SyntaxFactory.AreEquivalent(metodo.Body, SyntaxFactory.ParseStatement("""
            {
                if (dbContext != contextoVeredicto || dbContext.Database.CurrentTransaction is null
                    || System.Transactions.Transaction.Current is not null)
                    throw new InvalidOperationException("El cotejo de identidad exige la transacción propia del veredicto.");
                var bloqueado = await BloqueoDelOriginal(dbContext.ContratosAcceso, tenantOrigen, contratoId, documentoId, trabajadorId)
                    .SingleOrDefaultAsync(dentro);
                if (!bloqueado)
                    return false;
                var numeros = await NumeroDelOriginal(dbContext.ContratosAcceso, contratoId, documentoId, trabajadorId)
                    .ToListAsync(dentro);
                return numeros.Count == 1 && vista.CoincideCon(numeros[0]);
            }
            """));

    private static bool EmpiezaPorLaGuarda(SemanticModel modelo, MethodDeclarationSyntax metodo, string clave, IMethodSymbol? guarda)
    {
        var sentencias = metodo.Body?.Statements ?? default;
        var primera = sentencias.FirstOrDefault();
        if (clave == Cotejar && primera is ExpressionStatementSyntax { Expression: InvocationExpressionSyntax validacion }
            && modelo.GetSymbolInfo(validacion).Symbol is IMethodSymbol { Name: "ThrowIfNullOrWhiteSpace", ContainingType: var tipo }
            && tipo.ToDisplayString() == "System.ArgumentException"
            && validacion.ArgumentList.Arguments is [{ Expression: IdentifierNameSyntax argumento }]
            && modelo.GetSymbolInfo(argumento).Symbol is IParameterSymbol { Name: "cifNormalizado" })
        {
            primera = sentencias.Skip(1).FirstOrDefault();
        }
        else if (clave == Registrar
                 && primera is IfStatementSyntax { Else: null, Condition: BinaryExpressionSyntax comparacion } sinSesion
                 && comparacion.IsKind(SyntaxKind.EqualsExpression)
                 && modelo.GetSymbolInfo(comparacion.Left).Symbol is IParameterSymbol { Name: "sesionPrivilegiadaId" }
                 && modelo.GetSymbolInfo(comparacion.Right).Symbol is IFieldSymbol { Name: "Empty", ContainingType: var tipoId }
                 && tipoId.ToDisplayString() == "System.Guid"
                 && RegistraErrorYDevuelveFalse(modelo, sinSesion.Statement))
        {
            primera = sentencias.Skip(1).FirstOrDefault();
        }

        if (guarda is null)
            return primera is IfStatementSyntax si && RechazaTransacciones(modelo, si, devuelveFalse: clave == Registrar);

        return primera is ExpressionStatementSyntax
        {
            Expression: InvocationExpressionSyntax { Expression: IdentifierNameSyntax or MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } } llamada,
        } && SymbolEqualityComparer.Default.Equals(modelo.GetSymbolInfo(llamada).Symbol, guarda);
    }

    private static bool RechazaTransacciones(SemanticModel modelo, IfStatementSyntax si, bool devuelveFalse)
    {
        if (si.Else is not null || si.Condition is not BinaryExpressionSyntax o || !o.IsKind(SyntaxKind.LogicalOrExpression))
            return false;

        const string ef = "Microsoft.EntityFrameworkCore.Infrastructure.DatabaseFacade.CurrentTransaction";
        const string ambiental = "System.Transactions.Transaction.Current";
        var izquierda = PropiedadNoNula(modelo, o.Left);
        var derecha = PropiedadNoNula(modelo, o.Right);
        if (!(izquierda == ef && derecha == ambiental || izquierda == ambiental && derecha == ef))
            return false;

        return devuelveFalse ? RegistraErrorYDevuelveFalse(modelo, si.Statement) : si.Statement is ThrowStatementSyntax;
    }

    private static string? PropiedadNoNula(SemanticModel modelo, ExpressionSyntax expresion) =>
        expresion is IsPatternExpressionSyntax { Pattern: UnaryPatternSyntax { Pattern: ConstantPatternSyntax constante } } comprobacion
        && constante.Expression.IsKind(SyntaxKind.NullLiteralExpression)
        && modelo.GetSymbolInfo(comprobacion.Expression).Symbol is IPropertySymbol propiedad
            ? $"{propiedad.ContainingType.ToDisplayString()}.{propiedad.Name}"
            : null;

    private static bool RegistraErrorYDevuelveFalse(SemanticModel modelo, StatementSyntax sentencia) =>
        sentencia is BlockSyntax
        {
            Statements: [ExpressionStatementSyntax { Expression: InvocationExpressionSyntax llamada }, ReturnStatementSyntax retorno],
        }
        && retorno.Expression.IsKind(SyntaxKind.FalseLiteralExpression)
        && llamada.Expression is MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.ValueText: "logger" } }
        && modelo.GetOperation(llamada) is IInvocationOperation { TargetMethod: { Name: "LogError", ContainingType: var tipo } }
        && tipo.ToDisplayString() == "Microsoft.Extensions.Logging.LoggerExtensions"
        && llamada.ArgumentList.Arguments.All(a => modelo.GetConstantValue(a.Expression) is { HasValue: true, Value: string }
                                                    || modelo.GetSymbolInfo(a.Expression).Symbol is IParameterSymbol);

    private const string FalloDeAuditoria = AuditarVinculo + " solo puede ejecutarse en la transacción propia de VincularAsync " +
        "tras revalidar la Asignación de Cartera y solo para Vinculado";

    private static bool AuditoriaSoloDesdeVinculoGuardado(
        SemanticModel modelo, ClassDeclarationSyntax clase, MethodDeclarationSyntax auditoria, IMethodSymbol? guarda)
    {
        var simbolo = modelo.GetDeclaredSymbol(auditoria)!;
        if (simbolo.DeclaredAccessibility != Accessibility.Private)
            return false;

        var referencias = clase.DescendantNodes().OfType<SimpleNameSyntax>()
            .Where(n => n.Identifier.ValueText == simbolo.Name && SymbolEqualityComparer.Default.Equals(modelo.GetSymbolInfo(n).Symbol, simbolo))
            .ToList();
        if (referencias is not
            [
            {
                Parent: InvocationExpressionSyntax
                {
                    Parent: AwaitExpressionSyntax { Parent: ExpressionStatementSyntax { Parent: IfStatementSyntax condicion } },
                },
            }]
            || condicion.Parent is not BlockSyntax { Parent: SimpleLambdaExpressionSyntax operacion } cuerpo
            || !EsOperacionDeTransaccionPropia(operacion)
            || operacion.FirstAncestorOrSelf<InvocationExpressionSyntax>() is not { } transaccion
            || modelo.GetOperation(transaccion) is not IInvocationOperation llamada
            || llamada.TargetMethod.ContainingType.ToDisplayString() != "Microsoft.EntityFrameworkCore.ExecutionStrategyExtensions"
            || transaccion.Parent is not AwaitExpressionSyntax { Parent: ReturnStatementSyntax retorno }
            || retorno.Parent is not BlockSyntax { Parent: TryStatementSyntax intento }
            || intento.Parent is not BlockSyntax { Parent: MethodDeclarationSyntax vinculacion }
            || vinculacion.Identifier.ValueText != nameof(VinculoContratoPorCifEnBase.VincularAsync))
            return false;

        // Sentencias directas y consecutivas. Encontrar una revalidación en otra rama o en una lambda diferida no basta.
        return EmpiezaPorLaGuarda(modelo, vinculacion, VincularBajoTransaccionPropia, guarda)
            && cuerpo.Statements is [var declaracion, var consulta, var revalidacion, var resultado, var auditoriaCondicional, var salida]
            && Equivale(declaracion, "string valor;")
            && Equivale(consulta, """
                try
                {
                    valor = await consulta.SingleAsync(ct);
                }
                catch (PostgresException ex) when (ex.SqlState is LimiteSuperado or SinPermiso)
                {
                    falloDeConsulta = ex;
                    throw;
                }
                """)
            && Equivale(revalidacion, "if (!await revalidarCartera(ct)) throw new CarteraPerdidaEnVinculoException();")
            && Equivale(resultado, "var resultado = Enum.Parse<ResultadoVinculoPorCif>(valor);")
            && auditoriaCondicional == condicion
            && Equivale(condicion, "if (resultado == ResultadoVinculoPorCif.Vinculado) await AuditarAsync(contratoAccesoId, ct);")
            && Equivale(salida, "return resultado;");

        static bool Equivale(StatementSyntax sentencia, string esperada) =>
            SyntaxFactory.AreEquivalent(sentencia, SyntaxFactory.ParseStatement(esperada));
    }

    /// <summary>
    /// Si alguna expresión del miembro (también en lambdas y funciones locales) es de un tipo de la base; null si alguna
    /// no resuelve. Los nombres de tipo (la firma, un <c>typeof</c>) no cuentan.
    /// </summary>
    private static bool? TocaLaBase(SemanticModel modelo, MemberDeclarationSyntax miembro, out string? sinResolver)
    {
        sinResolver = null;
        var toca = false;
        foreach (var expresion in miembro.DescendantNodes().OfType<ExpressionSyntax>())
        {
            // Roslyn liga la operación nameof completa. El identificador del operador por separado tiene tipo de error.
            if (expresion is IdentifierNameSyntax { Identifier.ValueText: "nameof", Parent: InvocationExpressionSyntax invocacion }
                && modelo.GetOperation(invocacion) is INameOfOperation)
                continue;

            var simbolo = modelo.GetSymbolInfo(expresion);
            if (simbolo.Symbol is ITypeSymbol or INamespaceSymbol)
                continue;
            if (simbolo.Symbol is null && simbolo.CandidateSymbols.Length > 0)
            {
                sinResolver = $"{expresion} ({simbolo.CandidateReason})";
                return null;
            }

            var tipo = modelo.GetTypeInfo(expresion).Type;
            if (tipo is IErrorTypeSymbol)
            {
                sinResolver = expresion.ToString();
                return null;
            }
            toca |= EsDeLaBase(tipo) || EsConsulta(tipo);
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

    private const string VincularBajoTransaccionPropia = nameof(VinculoContratoPorCifEnBase) + "." + nameof(VinculoContratoPorCifEnBase.VincularAsync);

    // Una consulta de LINQ a la base ya construida (IQueryable): ejecutarla en una lambda es tocar la base.
    private static bool EsConsulta(ITypeSymbol? tipo) =>
        tipo is not null && tipo.AllInterfaces.Append(tipo).Any(i =>
            i.Name == "IQueryable" && i.ContainingNamespace?.ToDisplayString() == "System.Linq");

    // La lambda es el primer argumento de CreateExecutionStrategy().ExecuteInTransactionAsync(...), que la ejecuta en el acto.
    private static bool EsOperacionDeTransaccionPropia(SyntaxNode funcion) =>
        funcion is AnonymousFunctionExpressionSyntax
        && funcion.Parent is ArgumentSyntax { NameColon: null } argumento
        && argumento.Parent is ArgumentListSyntax lista && lista.Arguments.IndexOf(argumento) == 0
        && lista.Parent is InvocationExpressionSyntax
        {
            Expression: MemberAccessExpressionSyntax
            {
                Name.Identifier.ValueText: "ExecuteInTransactionAsync",
                Expression: InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "CreateExecutionStrategy" } },
            },
        };

    private static readonly Regex FuncionSql = new(@"\bapp_\w+", RegexOptions.Compiled);

    private static List<string> FuncionesNombradas(MethodDeclarationSyntax metodo) =>
        metodo.DescendantTokens()
            .Where(t => t.Parent is LiteralExpressionSyntax or InterpolatedStringTextSyntax)
            .SelectMany(t => FuncionSql.Matches(t.ValueText).Select(m => m.Value))
            .Distinct()
            .ToList();

    private static string Fuente(Type lector) =>
        File.ReadAllText(RutaEnSrc(OperacionesConGuarda.Single(l => l.Tipo == lector).Ruta)).ReplaceLineEndings("\n");

    internal static string RutaEnSrc(string relativa) =>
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
