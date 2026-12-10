using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// <c>AlineaCierreRealLecturasInboundConAptitud</c>: las dos lecturas que dan acceso usan el predicado de la aptitud
/// (<c>ContratoAcceso.EstaVigenteEn</c> sobre un contrato <c>Activo</c>) y el carné acota el fin de cada contrato por su
/// cierre real antes de agregar por Centro. Solo cambian esas líneas: firma, <c>SECURITY DEFINER</c>, volatilidad,
/// <c>search_path</c> y privilegios quedan como estaban, y el Down devuelve el texto anterior.
/// </summary>
public class AlineaCierreRealLecturasInboundConAptitudTests
{
    [Fact]
    public void Las_dos_lecturas_solo_cuentan_el_contrato_Activo_hasta_su_cierre_real_inclusive()
    {
        var operaciones = new AlineaCierreRealLecturasInboundConAptitud().UpOperations;
        operaciones.Should().AllBeOfType<SqlOperation>().And.HaveCount(2);
        var tce = ((SqlOperation)operaciones[0]).Sql;
        var credenciales = ((SqlOperation)operaciones[1]).Sql;

        foreach (var sql in new[] { tce, credenciales })
        {
            sql.Should().StartWith("CREATE OR REPLACE FUNCTION public.app_inbound_")
                .And.Contain("SECURITY DEFINER").And.Contain("SET search_path TO 'pg_catalog', 'pg_temp'")
                .And.Contain("""AND c."Estado" = 'Activo'""")
                .And.Contain("""AND c."FechaInicio" <= v_hoy""")
                .And.Contain("""AND (c."FechaFin" IS NULL OR v_hoy <= c."FechaFin")""")
                .And.Contain("""AND (c."FechaCierreReal" IS NULL OR v_hoy <= c."FechaCierreReal")""")
                .And.NotContain("'Finalizado'", "la aptitud no cuenta un contrato Finalizado ningún día")
                .And.NotContain("""AND c."FechaCierreReal" IS NULL""")
                .And.NotContain("GRANT ").And.NotContain("REVOKE ", "CREATE OR REPLACE conserva propietario y privilegios");
        }

        tce.Should().StartWith(
            "CREATE OR REPLACE FUNCTION public.app_inbound_tce_asignaciones_confirmadas(p_tec uuid, p_centro uuid, p_trabajador uuid)")
            .And.Contain("LANGUAGE plpgsql STABLE SECURITY DEFINER");
        credenciales.Should().StartWith("CREATE OR REPLACE FUNCTION public.app_inbound_tec_credenciales()")
            .And.Contain("LANGUAGE plpgsql VOLATILE SECURITY DEFINER")
            .And.Contain("""CASE WHEN v.disponible AND NOT bool_or(LEAST(c."FechaFin", c."FechaCierreReal") IS NULL) THEN max(LEAST(c."FechaFin", c."FechaCierreReal")) END""",
                "el fin de cada contrato es el menor entre el fin contratado y el cierre real, antes de agregar por Centro");
    }

    [Fact]
    public void Solo_cambian_las_lineas_del_cierre_real_y_el_Down_devuelve_el_texto_anterior()
    {
        var migracion = new AlineaCierreRealLecturasInboundConAptitud();
        var anterior = new AnadeAsignacionConfirmadaParaTce().UpOperations.OfType<SqlOperation>().Select(o => o.Sql).ToList();
        var tceAnterior = LecturaInboundPorParticipacion.PorContrato(anterior[0]).ReplaceLineEndings("\n");
        var credencialesAnterior = anterior[1].ReplaceLineEndings("\n");

        migracion.DownOperations.OfType<SqlOperation>().Select(o => o.Sql).Should().Equal(credencialesAnterior, tceAnterior);

        var up = migracion.UpOperations.OfType<SqlOperation>().Select(o => o.Sql).ToList();
        LineasDistintas(tceAnterior, up[0]).Should().Equal(
            ("""AND c."Estado" IN ('Activo', 'Finalizado')""", """AND c."Estado" = 'Activo'"""));
        LineasDistintas(credencialesAnterior, up[1]).Should().Equal(
            ("""CASE WHEN v.disponible AND NOT bool_or(c."FechaFin" IS NULL) THEN max(c."FechaFin") END,""",
             """CASE WHEN v.disponible AND NOT bool_or(LEAST(c."FechaFin", c."FechaCierreReal") IS NULL) THEN max(LEAST(c."FechaFin", c."FechaCierreReal")) END,"""),
            ("""AND c."FechaCierreReal" IS NULL""", """AND (c."FechaCierreReal" IS NULL OR v_hoy <= c."FechaCierreReal")"""));
    }

    private static List<(string Antes, string Despues)> LineasDistintas(string antes, string despues)
    {
        var a = antes.Split('\n');
        var d = despues.Split('\n');
        d.Should().HaveCount(a.Length, "la alineación sustituye líneas, no añade ni quita");
        return a.Zip(d).Where(p => p.First != p.Second).Select(p => (p.First.Trim(), p.Second.Trim())).ToList();
    }
}
