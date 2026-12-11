using System.Text.RegularExpressions;
using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// B-22, PR 2: la escritura que se concede sobre <c>VeredictosInbound</c>, sin base de datos. El comportamiento bajo
/// <c>cae_app_runtime</c> (privilegios efectivos, disparador y RLS) lo prueba <c>VeredictosInboundBajoRuntimeTests</c> en CI.
/// </summary>
public class ConcedeEscrituraVeredictosInboundEsquemaTests
{
    private const string Veredictos = "public.\"VeredictosInbound\"";

    private static readonly string[] Transicion = ["Estado", "DeshechoEnUtc", "MaterializadoEnUtc", "DescartadoEnUtc", "EvidenciaId"];

    private static string Normalizar(string sql) => Regex.Replace(sql, @"\s+", " ").Trim();

    private static string[] ColumnasDelUpdate(string sql, string verbo) =>
        Regex.Match(sql, verbo + @" UPDATE \(([^)]*)\)").Groups[1].Value
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(c => c.Trim('"'))
            .ToArray();

    [Fact]
    public void Up_concede_a_runtime_solo_INSERT_y_el_UPDATE_de_las_columnas_de_la_transicion()
    {
        // Mata: conceder UPDATE de toda la tabla o de una columna congelada, DELETE, TRUNCATE o ALL, o escritura a otro rol.
        var up = new ConcedeEscrituraVeredictosInbound().UpOperations;
        up.Should().ContainSingle().Which.Should().BeOfType<SqlOperation>().Which.Sql.Should().Be(ConcedeEscrituraVeredictosInbound.Concede);

        var sql = Normalizar(ConcedeEscrituraVeredictosInbound.Concede);
        Regex.Matches(sql, "GRANT ").Should().HaveCount(2);
        sql.Should().Contain($"GRANT INSERT ON TABLE {Veredictos} TO cae_app_runtime;");
        sql.Should().Contain($"ON TABLE {Veredictos} TO cae_app_runtime;");
        ColumnasDelUpdate(sql, "GRANT").Should().Equal(Transicion);
        Regex.Matches(sql, @"\b(DELETE|TRUNCATE|ALL|SELECT)\b").Should().BeEmpty();
        Regex.Matches(sql, @"cae_app_(soporte|aprovisionamiento)|PUBLIC").Should().BeEmpty();
    }

    [Fact]
    public void Las_columnas_de_la_transicion_existen_en_la_tabla()
    {
        // El disparador congela todas las demás (VeredictosInboundEsquemaTests); aquí solo se fija que el GRANT no nombra
        // una columna que no existe, que haría fallar la migración en la base.
        var tabla = new AnadeVeredictosInbound().UpOperations.OfType<CreateTableOperation>().Single(t => t.Name == "VeredictosInbound");

        tabla.Columns.Select(c => c.Name).Should().Contain(Transicion);
    }

    [Fact]
    public void Down_retira_exactamente_lo_que_concede_Up()
    {
        var down = new ConcedeEscrituraVeredictosInbound().DownOperations;
        down.Should().ContainSingle().Which.Should().BeOfType<SqlOperation>().Which.Sql.Should().Be(ConcedeEscrituraVeredictosInbound.Retira);

        var sql = Normalizar(ConcedeEscrituraVeredictosInbound.Retira);
        Regex.Matches(sql, "REVOKE ").Should().HaveCount(2);
        sql.Should().Contain($"REVOKE INSERT ON TABLE {Veredictos} FROM cae_app_runtime;");
        ColumnasDelUpdate(sql, "REVOKE").Should().Equal(Transicion);
        sql.Should().NotContain("GRANT");
    }
}
