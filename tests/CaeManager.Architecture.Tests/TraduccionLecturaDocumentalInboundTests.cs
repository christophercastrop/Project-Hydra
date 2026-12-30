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
/// sepa traducirla, y la función documental escribe una traza por fila de entrada: ni puede fallar al traducirse ni
/// repetir un contrato.
/// </summary>
public class TraduccionLecturaDocumentalInboundTests
{
    [Theory]
    [InlineData("ContratosVigentes", "app_inbound_autorizacion_del_contrato", 1)]
    [InlineData("ContratosVigentes", "app_inbound_autorizacion_del_contrato", 23)]
    [InlineData("Originales", "app_inbound_documentos_autorizados_v2", 1)]
    [InlineData("Originales", "app_inbound_documentos_autorizados_v2", 23)]
    public void La_lectura_agrupada_se_traduce_con_un_parametro_por_contrato(string forma, string funcion, int contratos)
    {
        var options = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql("Host=localhost;Database=solo-para-construir-el-modelo;Username=x;Password=x")
            .Options;
        using var contexto = new CaeManagerDbContext(
            options, new EphemeralDataProtectionProvider(), new TenantActualAmbiental { TenantId = Guid.NewGuid() });
        var ids = Enumerable.Range(0, contratos).Select(_ => Guid.NewGuid()).ToArray();

        var sql = Traducir(contexto, forma, ids);

        var cuerpo = string.Join('\n', sql.Split('\n').Where(linea => !linea.StartsWith("--", StringComparison.Ordinal)));
        Regex.Matches(cuerpo, $@"JOIN LATERAL public\.{funcion}\(").Should().ContainSingle();
        var parametros = Regex.Matches(cuerpo, @"@\w+").Select(m => m.Value).ToArray();
        parametros.Should().HaveCount(contratos).And.OnlyHaveUniqueItems("repetir un contrato duplicaría su traza");
        ids.Should().OnlyContain(id => !cuerpo.Contains(id.ToString()), "los contratos viajan como parámetros")
            .And.OnlyContain(id => Regex.Matches(sql, id.ToString()).Count == 1, "cada contrato viaja en un solo parámetro");
    }

    [Fact]
    public void El_cotejo_solo_proyecta_el_numero_del_original_en_el_contrato_visible()
    {
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql("Host=localhost;Database=solo-para-construir-el-modelo;Username=x;Password=x")
            .Options;
        using var contexto = new CaeManagerDbContext(
            opciones, new EphemeralDataProtectionProvider(), new TenantActualAmbiental { TenantId = Guid.NewGuid() });
        var metodo = typeof(FuncionesLecturaDocumentalInbound)
            .GetMethod("NumeroDelOriginal", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var consulta = (IQueryable<string?>)metodo.Invoke(new LectorDocumentosInboundEnBase(contexto),
            [contexto.ContratosAcceso, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()])!;

        var sql = consulta.ToQueryString();
        sql.Should().Contain("app_inbound_documentos_autorizados_v2(").And.Contain("TrabajadorDni")
            .And.Contain("DocumentoId").And.Contain("TrabajadorId").And.Contain("ContratosAcceso")
            .And.NotContain("TrabajadorNombre").And.NotContain("TrabajadorApellidos");
    }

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
