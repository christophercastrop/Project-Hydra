using System.Text.RegularExpressions;
using CaeManager.Migrations.PostgreSQL;
using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// La auxiliar de las lecturas entre Tenants guarda su plan porque está en PL/pgSQL; en SQL se planifica en cada llamada. Una
/// migración posterior que la reescribiera en SQL quitaría esa mejora sin cambiar ninguna respuesta, y ninguna otra prueba lo
/// vería.
/// </summary>
public class AuxiliarLecturaInboundConPlanGuardadoTests
{
    private const string Nombre = "app_inbound_tenant_contratista_del_contrato";

    [Fact]
    public void Solo_cambia_el_lenguaje_y_la_envoltura_del_cuerpo()
    {
        var anterior = LecturasInboundPorLoteSql.AuxiliarAnterior.ReplaceLineEndings("\n");
        var nueva = LecturasInboundPorLoteSql.AuxiliarConPlanGuardado;

        anterior.Should().Be(LecturaInboundPorParticipacion.AuxiliarPorParticipacion.ReplaceLineEndings("\n"));
        nueva.Should().NotBe(anterior);
        nueva.Replace("LANGUAGE plpgsql STABLE", "LANGUAGE sql STABLE").Replace("BEGIN\n  RETURN (\n", "").Replace(");\nEND;\n$$;", ";\n$$;")
            .Should().Be(anterior);
        nueva.Should().NotContain("GROUP BY", "sin agrupar, la agregación da siempre una fila: RETURN (SELECT …) no puede fallar por varias");
        Regex.Matches(nueva, @"SELECT CASE WHEN count\(DISTINCT ").Should().ContainSingle();
    }

    [Fact]
    public void Ninguna_otra_migracion_la_redefine_despues()
    {
        var raiz = new DirectoryInfo(AppContext.BaseDirectory);
        while (raiz is not null && !File.Exists(Path.Combine(raiz.FullName, "CaeManager.slnx")))
            raiz = raiz.Parent;
        raiz.Should().NotBeNull();
        var definiciones = Directory
            .EnumerateFiles(Path.Combine(raiz!.FullName, "src", "CaeManager.Migrations.PostgreSQL"), "*.cs", SearchOption.AllDirectories)
            .Where(f => Regex.IsMatch(File.ReadAllText(f), $@"CREATE\s+(OR\s+REPLACE\s+)?FUNCTION\s+(public\.)?""?{Nombre}\b", RegexOptions.IgnoreCase))
            .Select(Path.GetFileNameWithoutExtension);

        definiciones.Should().BeEquivalentTo(
            [
                "20261023150000_AnadeLecturaInboundEntreTenants", "20261114193929_AnadeLineaInboundProductoContratado",
                "20261115061922_AnadeEstadoContratoAcceso", "20261115190000_GateInboundConRelojDeEvaluacion",
                "20261203040000_LecturaInboundPorParticipacion",
            ],
            "quien cambie la auxiliar parte de LecturasInboundPorLoteSql.AuxiliarConPlanGuardado y la deja en PL/pgSQL");
    }
}
