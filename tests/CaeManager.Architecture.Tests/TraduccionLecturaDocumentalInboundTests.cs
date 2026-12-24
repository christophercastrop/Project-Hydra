using System.Linq.Expressions;
using System.Reflection;
using System.Text.RegularExpressions;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// La lectura agrupada de la cola Inbound compone funciones tabulares con una lista de contratos. Compila aunque EF no
/// sepa traducirla, y la función documental escribe una traza por contrato concedido: ni puede fallar al traducirse ni
/// repetir un contrato. El listado llama una sola vez a la función del lote; la lectura con cadena completa, una por contrato.
/// </summary>
public class TraduccionLecturaDocumentalInboundTests
{
    [Theory]
    [InlineData("ContratosVigentes", "app_inbound_autorizacion_del_contrato", 1)]
    [InlineData("ContratosVigentes", "app_inbound_autorizacion_del_contrato", 23)]
    [InlineData("OriginalesConCadena", "app_inbound_documentos_autorizados_v3", 1)]
    [InlineData("OriginalesConCadena", "app_inbound_documentos_autorizados_v3", 23)]
    public void La_lectura_agrupada_se_traduce_con_un_parametro_por_contrato(string forma, string funcion, int contratos)
    {
        using var contexto = Contexto();
        var ids = Enumerable.Range(0, contratos).Select(_ => Guid.NewGuid()).ToArray();

        var sql = Traducir(contexto, forma, ids);

        var cuerpo = string.Join('\n', sql.Split('\n').Where(linea => !linea.StartsWith("--", StringComparison.Ordinal)));
        Regex.Matches(cuerpo, $@"JOIN LATERAL public\.{funcion}\(").Should().ContainSingle();
        var parametros = Regex.Matches(cuerpo, @"@\w+").Select(m => m.Value).ToArray();
        parametros.Should().HaveCount(contratos).And.OnlyHaveUniqueItems("repetir un contrato duplicaría su traza");
        ids.Should().OnlyContain(id => !cuerpo.Contains(id.ToString()), "los contratos viajan como parámetros")
            .And.OnlyContain(id => Regex.Matches(sql, id.ToString()).Count == 1, "cada contrato viaja en un solo parámetro");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(23)]
    public void El_listado_del_lote_se_traduce_en_una_sola_llamada_con_todos_los_contratos_en_un_parametro(int contratos)
    {
        using var contexto = Contexto();
        var ids = Enumerable.Range(0, contratos).Select(_ => Guid.NewGuid()).ToArray();

        var sql = Traducir(contexto, "Originales", ids);

        var cuerpo = string.Join('\n', sql.Split('\n').Where(linea => !linea.StartsWith("--", StringComparison.Ordinal)));
        Regex.Matches(cuerpo, @"public\.app_inbound_documentos_autorizados_lote\(@\w+\)").Should().ContainSingle();
        Regex.Matches(cuerpo, "app_inbound_").Should().ContainSingle("la función del lote ya decide la autoridad");
        cuerpo.Should().NotContain("LATERAL");
        Regex.Matches(cuerpo, @"@\w+").Should().ContainSingle();
        ids.Should().OnlyContain(id => !cuerpo.Contains(id.ToString()), "los contratos viajan como parámetro");
    }

    private static CaeManagerDbContext Contexto() => new(
        new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql("Host=localhost;Database=solo-para-construir-el-modelo;Username=x;Password=x")
            .Options,
        new EphemeralDataProtectionProvider(), new TenantActualAmbiental { TenantId = Guid.NewGuid() });

    private static string Traducir(CaeManagerDbContext contexto, string forma, Guid[] ids)
    {
        var metodo = typeof(FuncionesLecturaDocumentalInbound)
            .GetMethod(forma, BindingFlags.Instance | BindingFlags.NonPublic)!;
        var expresion = (LambdaExpression)metodo.Invoke(new LectorDocumentosInboundEnBase(contexto), [ids])!;
        var fila = expresion.ReturnType.GetGenericArguments().Single();
        var consulta = (IQueryable)typeof(DbContext).GetMethod(nameof(DbContext.FromExpression))!
            .MakeGenericMethod(fila).Invoke(contexto, [expresion])!;
        return consulta.ToQueryString();
    }
}
