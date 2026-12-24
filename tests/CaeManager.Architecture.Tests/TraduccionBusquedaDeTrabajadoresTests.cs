using System.Text.RegularExpressions;
using CaeManager.Application.Trabajadores;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Sin conexión, sobre el modelo real de PostgreSQL: la búsqueda de Trabajadores por nombre completo se traduce entera a SQL,
/// con cada columna comparada por su lado con la expresión de sus índices (<c>texto_de_busqueda(columna) LIKE …</c>) y cada
/// palabra como parámetro. Contra PostgreSQL: <c>BuscarGlobalAlcanceTests</c>.
/// </summary>
public class TraduccionBusquedaDeTrabajadoresTests
{
    private const string Comparacion =
        @"public\.texto_de_busqueda\(\w+\.""(?<columna>\w+)""\) LIKE public\.patron_de_busqueda\((?<parametro>@\w+)\) ESCAPE '\\'";

    [Fact]
    public void El_buscador_global_compara_cada_palabra_con_el_nombre_y_con_los_apellidos_y_con_nada_mas()
    {
        var sql = Sql("maria lopez", conAlias: false, conDocumento: false);

        var comparaciones = Regex.Matches(sql, Comparacion);
        comparaciones.Select(c => c.Groups["columna"].Value).Should().Equal("Nombre", "Apellidos", "Nombre", "Apellidos");
        comparaciones.Select(c => c.Groups["parametro"].Value).Distinct().Should().HaveCount(2, "cada palabra es su propio parámetro");
        Filtro(sql).Should().NotContain("\"Dni\"").And.NotContain("\"Alias\"").And.Contain("\"TenantId\" = ").And
            .NotContain("lopez", "lo que escribe la persona va en un parámetro, no en el texto del SQL");
    }

    [Fact]
    public void El_listado_compara_ademas_el_alias_y_el_documento_con_el_termino_entero()
    {
        var sql = Sql("maria lopez", conAlias: true, conDocumento: true);

        var porParametro = Regex.Matches(sql, Comparacion)
            .GroupBy(c => c.Groups["parametro"].Value, c => c.Groups["columna"].Value)
            .Select(g => string.Join(",", g.Distinct().Order()));
        porParametro.Should().BeEquivalentTo("Apellidos,Nombre", "Apellidos,Nombre", "Alias,Dni");
    }

    [Fact]
    public void Sin_documento_la_consulta_no_lo_compara()
    {
        Filtro(Sql("maria lopez", conAlias: true, conDocumento: false)).Should().NotContain("\"Dni\"").And.Contain("\"Alias\"");
    }

    private static string Filtro(string sql) => sql[sql.IndexOf("WHERE", StringComparison.Ordinal)..];

    private static string Sql(string termino, bool conAlias, bool conDocumento)
    {
        using var contexto = CrearContextoSinConexion();
        return contexto.Trabajadores.QueCoincidenCon(termino, conAlias, conDocumento).ToQueryString();
    }

    private static CaeManagerDbContext CrearContextoSinConexion()
    {
        var tenantActual = new TenantActualAmbiental { TenantId = Guid.NewGuid() };
        var options = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql("Host=localhost;Database=solo-para-construir-el-modelo;Username=x;Password=x")
            .Options;

        return new CaeManagerDbContext(options, new EphemeralDataProtectionProvider(), tenantActual);
    }
}
