using CaeManager.Architecture.Tests.Soporte;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// LlamadasAAmbitoTenantExplicitoCongeladasTests vigila quién puede abrir el ámbito. Aquí buscamos al que
/// debería abrirlo y no lo hace. EstablecerSistema identifica al actor de auditoría y no fija el Tenant propietario.
/// </summary>
public class TenantEnServiciosDeFondoTests
{
    private static readonly string[] Bases = ["BackgroundService", "IHostedService", "IHostedLifecycleService"];

    private static readonly HashSet<string> Conjuntos = typeof(CaeManagerDbContext).GetProperties()
        .Where(p => p.PropertyType.IsGenericType && p.PropertyType.GetGenericTypeDefinition() == typeof(DbSet<>))
        .Select(p => p.Name).ToHashSet(StringComparer.Ordinal);

    [Fact]
    public void Los_servicios_que_operan_por_Tenant_abren_un_ambito_explicito()
    {
        var fuentes = FuentesDeSrc.Archivos().Where(r => r.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            .Select(File.ReadAllText)
            .Where(s => PrefiltroDeFuentes.PuedeNombrarAlguno(s, Bases) || PrefiltroDeFuentes.PuedeNombrar(s, "AmbitoTenantExplicito"));
        var resultado = Inspeccionar(fuentes);

        resultado.Keys.Should().Contain(["RetencionHostedService", "DespachadorBandejaSalidaHostedService"]);
        resultado.Keys.Should().NotContain("VerificacionKmsHostedService");
        resultado.Where(p => !p.Value).Select(p => p.Key).Should().BeEmpty(
            "cada servicio que trabaja por Tenant debe conservar AmbitoTenantExplicito.Establecer durante el trabajo");
    }

    [Fact]
    public void Una_escritura_debe_quedar_dentro_del_ambito_en_todos_los_puntos_de_llamada()
    {
        var resultado = Inspeccionar(["""
            class Tarde(IUnitOfWork unidad) : BackgroundService
            {
                async Task ExecuteAsync()
                {
                    await unidad.SaveChangesAsync();
                    using var a = AmbitoTenantExplicito.Establecer(tenantId);
                    Trabajo();
                }
            }
            class Cerrado(IUnitOfWork unidad) : BackgroundService
            {
                async Task ExecuteAsync()
                {
                    foreach (var tenantId in ids)
                    {
                        using (AmbitoTenantExplicito.Establecer(tenantId)) Trabajo();
                        await unidad.SaveChangesAsync();
                    }
                }
            }
            class DosCaminos(IUnitOfWork unidad) : BackgroundService
            {
                async Task ExecuteAsync()
                {
                    using (AmbitoTenantExplicito.Establecer(tenantId)) await Guardar();
                    await Guardar();
                }
                Task Guardar() => unidad.SaveChangesAsync();
            }
            class ConAmbito(IUnitOfWork unidad) : BackgroundService
            {
                async Task ExecuteAsync()
                {
                    using var a = AmbitoTenantExplicito.Establecer(tenantId);
                    await Guardar();
                }
                Task Guardar() => unidad.SaveChangesAsync();
            }
            """]);

        resultado.Where(p => !p.Value).Select(p => p.Key).Should().BeEquivalentTo(["Tarde", "Cerrado", "DosCaminos"]);
        resultado["ConAmbito"].Should().BeTrue();
    }

    [Fact]
    public void Un_servicio_global_y_un_ambito_ajeno_no_encubren_una_vuelta_sin_Tenant()
    {
        var resultado = Inspeccionar(["""
            class Global : IHostedService { }
            class SinAmbito(IUnitOfWork unidad) : IHostedService
            {
                void StartAsync() { using var actor = AmbitoActorAuditoria.EstablecerSistema(); unidad.SaveChangesAsync(); }
            }
            class Lote(ITenantsQueryContext db) : BackgroundService
            {
                void ExecuteAsync()
                {
                    foreach (var tenantId in ids) { using var a = AmbitoTenantExplicito.Establecer(tenantId); Trabajo(); }
                    foreach (var tenantId in otros)
                    {
                        // using var b = AmbitoTenantExplicito.Establecer(tenantId);
                        AmbitoTenantExplicito.Establecer(tenantId);
                        Trabajo();
                    }
                }
            }
            class Distinto(ITenantsQueryContext db) : BackgroundService
            {
                void ExecuteAsync() { foreach (var tenantId in ids) { using var a = AmbitoTenantExplicito.Establecer(otro); Trabajo(); } }
            }
            class OtraSobrecarga(ITenantsQueryContext db) : BackgroundService
            {
                void ExecuteAsync() { foreach (var tenantId in ids) Procesar(tenantId); }
                void Procesar(Guid id) => Trabajo();
                void Procesar(Guid id, int lote) { using (AmbitoTenantExplicito.Establecer(id)) Trabajo(); }
            }
            class SinInvocar(ITenantsQueryContext db) : BackgroundService
            {
                void ExecuteAsync()
                {
                    foreach (var tenantId in ids)
                    {
                        Action aplazada = () => Procesar(tenantId);
                        Trabajo();
                    }
                }
                void Procesar(Guid id) { using (AmbitoTenantExplicito.Establecer(id)) Trabajo(); }
            }
            class Correcto(ITenantsQueryContext db) : BackgroundService
            {
                void ExecuteAsync() { foreach (var tenantId in ids) Procesar(tenantId); }
                void Procesar(Guid id) { using (AmbitoTenantExplicito.Establecer(id)) Trabajo(); }
            }
            """]);

        resultado.Keys.Should().NotContain("Global");
        resultado.Where(p => !p.Value).Select(p => p.Key).Should().BeEquivalentTo(
            ["SinAmbito", "Lote", "Distinto", "OtraSobrecarga", "SinInvocar"]);
        resultado["Correcto"].Should().BeTrue();
    }

    private static Dictionary<string, bool> Inspeccionar(IEnumerable<string> fuentes)
    {
        var clases = fuentes.SelectMany(f => CSharpSyntaxTree.ParseText(f).GetRoot()
            .DescendantNodes().OfType<ClassDeclarationSyntax>()).ToList();
        return clases.Where(c => c.BaseList?.Types.Any(b => Bases.Contains(b.Type.GetLastToken().ValueText)) == true)
            .Where(OperaPorTenant)
            .ToDictionary(c => c.Identifier.ValueText, c => FijaTenant(c, clases), StringComparer.Ordinal);
    }

    private static bool OperaPorTenant(ClassDeclarationSyntax clase)
    {
        var nombres = clase.DescendantTokens().Where(t => t.IsKind(SyntaxKind.IdentifierToken))
            .Select(t => t.ValueText).ToHashSet(StringComparer.Ordinal);
        // Leer el catálogo de Tenants para repartir el trabajo ya obliga a fijarlo. Para un trabajo que recibe
        // un solo elemento también cuentan el acceso a entidades y la persistencia. El contexto por sí solo sirve
        // además para SQL global (purgas de sesiones sin parámetros a través de Database.SqlQuery).
        return nombres.Any(n => n is "TenantId" or "tenantId" or "ITenantActual" or "IUnitOfWork" or "SaveChangesAsync" or "SaveChanges"
            or "ExecuteUpdate" or "ExecuteDelete" or "ExecuteUpdateAsync" or "ExecuteDeleteAsync" or "ISender" or "IMediator"
            || n.EndsWith("Repository", StringComparison.Ordinal) || n.EndsWith("QueryContext", StringComparison.Ordinal))
            || (nombres.Contains("CaeManagerDbContext") && (nombres.Contains("Set") || nombres.Overlaps(Conjuntos)));
    }

    private static bool FijaTenant(ClassDeclarationSyntax clase, List<ClassDeclarationSyntax> clases)
    {
        if (!EscriturasConAmbito(clase))
            return false;

        var vueltas = clase.DescendantNodes().OfType<ForEachStatementSyntax>()
            .Where(f => f.Identifier.ValueText.Equals("tenantId", StringComparison.OrdinalIgnoreCase)).ToList();
        if (vueltas.Count == 0)
            return clase.Members.OfType<MethodDeclarationSyntax>().Any(m => AbreAmbito(m, null));

        return vueltas.All(v => AbreAmbito(v.Statement, v.Identifier.ValueText)
            || v.Statement.DescendantNodesAndSelf(Descender).OfType<InvocationExpressionSyntax>()
                .Any(i => DelegaConAmbito(i, v.Identifier.ValueText, clase, clases)));
    }

    // Partimos de cada escritura, no de la primera apertura que aparezca en la clase. Si se guarda en
    // un auxiliar del servicio, todos los sitios que lo invocan deben aportar el ámbito que le falta.
    private static bool EscriturasConAmbito(ClassDeclarationSyntax clase)
    {
        var llamadas = clase.Members.OfType<MethodDeclarationSyntax>()
            .SelectMany(m => m.DescendantNodes().OfType<InvocationExpressionSyntax>()).ToList();
        return llamadas.Where(i => i.Expression.GetLastToken().ValueText is "SaveChanges" or "SaveChangesAsync"
            or "ExecuteDelete" or "ExecuteDeleteAsync" or "ExecuteUpdate" or "ExecuteUpdateAsync")
            .All(i => Cubierta(i, []));

        bool Cubierta(InvocationExpressionSyntax llamada, HashSet<MethodDeclarationSyntax> ruta)
        {
            var metodo = llamada.Ancestors().OfType<MethodDeclarationSyntax>().First();
            if (AbreAmbito(metodo, null, llamada))
                return true;
            if (!ruta.Add(metodo))
                return false;

            var sitios = llamadas.Where(i => (i.Expression is IdentifierNameSyntax or MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax })
                && i.Expression.GetLastToken().ValueText == metodo.Identifier.ValueText).ToList();
            var cubierta = sitios.Count > 0 && sitios.All(i => Cubierta(i, ruta));
            ruta.Remove(metodo);
            return cubierta;
        }
    }

    // El servicio puede pasar el identificador a un método propio o a una dependencia del constructor primario
    // (el despachador de la bandeja de salida). Comprobamos el parámetro correspondiente en el método llamado.
    private static bool DelegaConAmbito(InvocationExpressionSyntax llamada, string id, ClassDeclarationSyntax clase,
        List<ClassDeclarationSyntax> clases)
    {
        var argumentos = llamada.ArgumentList.Arguments;
        var argumento = argumentos.FirstOrDefault(a => a.Expression is IdentifierNameSyntax n && n.Identifier.ValueText == id);
        if (argumento is null)
            return false;
        var posicion = argumentos.IndexOf(argumento);

        if (llamada.Expression is MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax receptor })
        {
            var tipo = clase.ParameterList?.Parameters.FirstOrDefault(p => p.Identifier.ValueText == receptor.Identifier.ValueText)?.Type;
            if (tipo is null || clases.FirstOrDefault(c => c.Identifier.ValueText == tipo.ToString()) is not { } dependencia)
                return false;
            clase = dependencia;
        }

        var nombre = llamada.Expression.GetLastToken().ValueText;
        var candidatos = clase.Members.OfType<MethodDeclarationSyntax>()
            .Where(m => m.Identifier.ValueText == nombre && m.ParameterList.Parameters.Count >= argumentos.Count
                && m.ParameterList.Parameters.Skip(argumentos.Count).All(p => p.Default is not null)).ToList();
        return candidatos.Count > 0 && candidatos.All(m => AbreAmbito(m, m.ParameterList.Parameters[posicion].Identifier.ValueText));
    }

    private static bool Descender(SyntaxNode nodo) => nodo is not (LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax);

    private static bool AbreAmbito(SyntaxNode nodo, string? id, InvocationExpressionSyntax? escritura = null)
    {
        foreach (var llamada in nodo.DescendantNodesAndSelf(Descender).OfType<InvocationExpressionSyntax>())
        {
            if (llamada.Expression is not MemberAccessExpressionSyntax acceso || acceso.Name.Identifier.ValueText != "Establecer"
                || acceso.Expression.GetLastToken().ValueText != "AmbitoTenantExplicito"
                || llamada.ArgumentList.Arguments is not [{ Expression: IdentifierNameSyntax argumento }]
                || (id is not null && argumento.Identifier.ValueText != id))
                continue;

            if (llamada.Parent is UsingStatementSyntax bloque && bloque.Expression == llamada
                && bloque.Statement is not (EmptyStatementSyntax or BlockSyntax { Statements.Count: 0 })
                && (escritura is null || bloque.Statement.Span.Contains(escritura.Span)))
                return true;
            if (llamada.Parent is EqualsValueClauseSyntax { Parent.Parent.Parent: LocalDeclarationStatementSyntax declaracion }
                && declaracion.UsingKeyword.IsKind(SyntaxKind.UsingKeyword) && declaracion.Parent is BlockSyntax cuerpo
                && cuerpo.Statements.Last() != declaracion
                && (escritura is null || (declaracion.Span.End <= escritura.SpanStart && cuerpo.Span.Contains(escritura.Span))))
                return true;
        }

        return false;
    }
}
