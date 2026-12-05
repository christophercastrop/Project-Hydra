using System.Text.RegularExpressions;
using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Texto de la migración de las asignaciones confirmables (PR 1) sin base de datos. El comportamiento bajo
/// <c>cae_app_runtime</c> (no se autoconfirma ni por INSERT ni por UPDATE, el INSERT de la ranura anterior nace pendiente, y una
/// asignación pendiente no da lectura) lo prueba <c>AsignacionYCorteLecturaInboundBajoRuntimeTests</c> en CI.
/// </summary>
public class EstadoConfirmacionAsignacionesEsquemaTests
{
    private static string Normalizar(string sql) => Regex.Replace(sql, @"\s+", " ");

    private static string Cuerpo(string sql, string funcion)
    {
        var inicio = sql.IndexOf($"FUNCTION public.{funcion}(", StringComparison.Ordinal);
        inicio.Should().BeGreaterThan(-1, $"la migración define {funcion}");
        return sql[inicio..sql.IndexOf("$$;", inicio, StringComparison.Ordinal)];
    }

    [Theory]
    [InlineData("app_inbound_documentos_del_contrato")]
    [InlineData("app_inbound_autorizacion_del_contrato")]
    public void La_C4_exige_la_asignacion_Confirmada_y_el_Down_restaura_el_cuerpo_sin_estado(string funcion)
    {
        var up = Normalizar(Cuerpo(AnadeEstadoConfirmacionAsignaciones.FiltroC4, funcion));
        var down = Normalizar(Cuerpo(AnadeEstadoConfirmacionAsignaciones.RestauraSinEstado, funcion));

        up.Should().Contain("AND a.\"RetiradaEnUtc\" IS NULL AND a.\"Estado\" = 'Confirmada' AND ");
        down.Should().NotContain("Estado").And.Contain("AND a.\"RetiradaEnUtc\" IS NULL AND ");
        up.Replace(" AND a.\"Estado\" = 'Confirmada'", "").Should().Be(down, "el filtro es el único cambio del cuerpo");
    }

    [Fact]
    public void La_autorizacion_conserva_la_guardia_del_fallo_cerrado_tras_su_unico_BEGIN()
    {
        var cuerpo = Normalizar(Cuerpo(AnadeEstadoConfirmacionAsignaciones.FiltroC4, "app_inbound_autorizacion_del_contrato"));

        Regex.Matches(cuerpo, @"\bBEGIN\b").Should().ContainSingle();
        cuerpo.Should().Contain("BEGIN IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN")
            .And.Contain("LANGUAGE plpgsql SECURITY DEFINER SET search_path TO 'pg_catalog', 'pg_temp'");
    }

    [Fact]
    public void Toda_alta_nace_pendiente_y_el_runtime_no_recibe_ningun_privilegio_nuevo()
    {
        var sql = Normalizar(AnadeEstadoConfirmacionAsignaciones.DefaultYDisparador + AnadeEstadoConfirmacionAsignaciones.FiltroC4);

        sql.Should().Contain("ALTER COLUMN \"Estado\" SET DEFAULT 'PendienteDeConfirmar'")
            .And.Contain("IF NEW.\"Estado\" IS DISTINCT FROM 'PendienteDeConfirmar' OR NEW.\"DecididaEnUtc\" IS NOT NULL THEN")
            .And.Contain("IF OLD.\"Estado\" <> 'PendienteDeConfirmar' AND NEW.\"Estado\" = 'PendienteDeConfirmar' THEN")
            .And.NotContain("GRANT", "el UPDATE del runtime sigue siendo solo de las dos columnas de la retirada")
            .And.NotContain("SECURITY DEFINER SET search_path TO 'pg_catalog', 'pg_temp' AS $$ BEGIN IF TG_OP");
        Normalizar(AnadeEstadoConfirmacionAsignaciones.RestauraSinEstado).Should().NotContain("PendienteDeConfirmar");
    }

    [Fact]
    public void Las_existentes_nacen_Confirmada_sin_UPDATE_y_el_indice_deja_fuera_las_Rechazadas()
    {
        var up = new AnadeEstadoConfirmacionAsignaciones().UpOperations;

        up.OfType<AddColumnOperation>().Single(c => c.Name == "Estado").DefaultValue.Should().Be("Confirmada", "D1");
        up.OfType<AddColumnOperation>().Single(c => c.Name == "DecididaEnUtc").DefaultValueSql.Should().Be("now()");
        up.OfType<SqlOperation>().Should().NotContain(o => o.Sql.Contains("UPDATE public.\"AsignacionesTrabajadorContratoAcceso\""));
        up.OfType<CreateIndexOperation>().Single(i => i.Name == "IX_AsignacionesTrabajadorContrato_UnaVigente")
            .Should().Match<CreateIndexOperation>(i => i.IsUnique && i.Filter == "\"RetiradaEnUtc\" IS NULL AND \"Estado\" <> 'Rechazada'");
    }

    [Fact]
    public void El_Down_se_niega_si_hay_asignaciones_vigentes_sin_confirmar()
    {
        new AnadeEstadoConfirmacionAsignaciones().DownOperations.First().Should().BeOfType<SqlOperation>()
            .Which.Sql.Should().Be(AnadeEstadoConfirmacionAsignaciones.NegarDownConAsignacionesSinConfirmar);
        Normalizar(AnadeEstadoConfirmacionAsignaciones.NegarDownConAsignacionesSinConfirmar).Should()
            .Contain("WHERE \"RetiradaEnUtc\" IS NULL AND \"Estado\" <> 'Confirmada'");
    }
}
