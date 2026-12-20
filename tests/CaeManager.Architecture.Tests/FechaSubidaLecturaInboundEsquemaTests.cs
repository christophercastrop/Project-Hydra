using System.Text.RegularExpressions;
using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace CaeManager.Architecture.Tests;

public class FechaSubidaLecturaInboundEsquemaTests
{
    private const string Funcion = "public.app_inbound_documentos_autorizados";

    private static string Normalizar(string sql) =>
        Regex.Replace(Regex.Replace(sql, @"\s+", " "), @"\bCREATE OR REPLACE FUNCTION\b", "CREATE FUNCTION").Trim();

    private static string Cuerpo(string sql)
    {
        var inicio = sql.IndexOf($"CREATE FUNCTION {Funcion}(", StringComparison.Ordinal);
        inicio.Should().BeGreaterThan(-1, $"la migración define {Funcion}");
        return sql[inicio..sql.IndexOf("$$;", inicio, StringComparison.Ordinal)];
    }

    [Fact]
    public void El_vinculo_de_sustitucion_solo_amplia_la_proyeccion_y_revierte_a_la_definicion_anterior()
    {
        var migracion = new VinculoVersionValidadaInbound();
        var anterior = Normalizar(new AnadeFechaSubidaLecturaInbound().UpOperations.OfType<SqlOperation>().Single().Sql);
        Normalizar(migracion.DownOperations.OfType<SqlOperation>().Single().Sql)
            .Should().Be($"DROP FUNCTION {Funcion}_v2(uuid);");
        var sql = Normalizar(migracion.UpOperations.OfType<SqlOperation>().Single().Sql);
        sql.Should().NotContain($"FUNCTION {Funcion}(").And.Contain($"CREATE FUNCTION {Funcion}_v2(");
        var desde = sql.IndexOf(", CASE WHEN NOT td.", StringComparison.Ordinal);
        var hasta = sql.IndexOf(" END FROM public.\"Documentos\" d", desde, StringComparison.Ordinal);
        sql.Remove(desde, hasta + 4 - desde).Replace(", \"EvidenciaAnteriorId\" uuid", "")
            .Replace($"{Funcion}_v2(", $"{Funcion}(")
            .Should().Be(anterior.Replace($"DROP FUNCTION {Funcion}(uuid); ", ""));
        sql.Should().Contain("e.\"TenantId\" = v_lector").And.Contain("e.\"ContratoAccesoId\" = p_contrato")
            .And.Contain("e.\"TenantOrigenId\" = d.\"TenantId\"").And.Contain("NOT e.\"SoloConclusionAptitud\"");
    }

    [Fact]
    public void El_Up_solo_anade_la_fecha_de_subida_y_el_Down_restaura_la_lectura_con_sus_privilegios()
    {
        var migracion = new AnadeFechaSubidaLecturaInbound();
        var up = Normalizar(migracion.UpOperations.OfType<SqlOperation>().Single().Sql);
        var down = Normalizar(migracion.DownOperations.OfType<SqlOperation>().Single().Sql);
        var vigente = Cuerpo(Normalizar(AnadeAsignacionYCorteLecturaInbound.CorteLectura));

        Cuerpo(down).Should().Be(vigente, "el Down restaura la definición de AnadeAsignacionYCorteLecturaInbound");
        var conFecha = Cuerpo(up);
        conFecha.Should().Contain("\"SubidoPorQuienLee\" boolean, \"SubidoUtc\" timestamptz)")
            .And.Contain("false), d.\"CreadoEnUtc\" FROM public.\"Documentos\" d");
        conFecha.Replace(", \"SubidoUtc\" timestamptz", "").Replace(", d.\"CreadoEnUtc\"", "")
            .Should().Be(vigente, "el Up conserva todos los filtros y la traza de lectura");

        foreach (var sql in new[] { up, down })
        {
            Cuerpo(sql).Should().Contain("LANGUAGE plpgsql SECURITY DEFINER SET search_path TO 'pg_catalog', 'pg_temp'");
            Regex.Matches(sql, @"\bGRANT\b", RegexOptions.IgnoreCase).Should().ContainSingle();
            sql.Should().EndWith(
                $"$$; REVOKE ALL ON FUNCTION {Funcion}(uuid) FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento; " +
                $"GRANT EXECUTE ON FUNCTION {Funcion}(uuid) TO cae_app_runtime; " +
                $"EXECUTE pg_catalog.format('ALTER FUNCTION {Funcion}(uuid) OWNER TO %I', v_propietario); END; $migracion$;");
        }
    }
}
