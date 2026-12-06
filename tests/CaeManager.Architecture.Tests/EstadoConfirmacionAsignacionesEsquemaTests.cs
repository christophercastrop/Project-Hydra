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
    private static string Normalizar(string sql) =>
        Regex.Replace(Regex.Replace(sql, @"\s+", " "), @"\bCREATE OR REPLACE FUNCTION\b", "CREATE FUNCTION");

    // Desde el CREATE de la función hasta el cierre de su cuerpo, normalizado: CREATE y CREATE OR REPLACE cuentan igual.
    private static string Cuerpo(string sql, string funcion)
    {
        var normalizado = Normalizar(sql);
        var inicio = normalizado.IndexOf($"CREATE FUNCTION public.{funcion}(", StringComparison.Ordinal);
        inicio.Should().BeGreaterThan(-1, $"la migración define {funcion}");
        return normalizado[inicio..normalizado.IndexOf("$$;", inicio, StringComparison.Ordinal)];
    }

    [Theory]
    [InlineData("app_inbound_documentos_del_contrato")]
    [InlineData("app_inbound_autorizacion_del_contrato")]
    public void La_C4_exige_la_asignacion_Confirmada_y_el_Down_restaura_el_cuerpo_vigente(string funcion)
    {
        var up = Cuerpo(AnadeEstadoConfirmacionAsignaciones.FiltroC4, funcion);
        var down = Cuerpo(AnadeEstadoConfirmacionAsignaciones.RestauraSinEstado, funcion);
        var vigente = Cuerpo(AnadeAsignacionYCorteLecturaInbound.CorteLectura, funcion);

        down.Should().Be(vigente, "el Down deja la función como la dejó AnadeAsignacionYCorteLecturaInbound, la última que la definió");
        up.Should().Contain("AND a.\"RetiradaEnUtc\" IS NULL AND a.\"Estado\" = 'Confirmada' AND ");
        up.Replace(" AND a.\"Estado\" = 'Confirmada'", "").Should().Be(vigente, "el filtro es el único cambio del cuerpo vigente");
    }

    [Fact]
    public void El_Down_restaura_el_disparador_vigente_y_el_Up_solo_le_anade_las_reglas_del_estado()
    {
        const string funcion = "asignacion_trabajador_contrato_inmutable";
        var vigente = Cuerpo(AnadeAsignacionYCorteLecturaInbound.TablaAsignaciones, funcion);
        var down = Cuerpo(AnadeEstadoConfirmacionAsignaciones.RestauraSinEstado, funcion);
        var up = Cuerpo(AnadeEstadoConfirmacionAsignaciones.DefaultYDisparador, funcion);

        down.Should().Be(vigente, "el Down deja el disparador como lo dejó AnadeAsignacionYCorteLecturaInbound");
        up.Should().NotBe(vigente);
        var sinReglasDeEstado = Regex.Replace(
            up, @" IF (NEW|OLD)\.""Estado"" .*? END IF;", "", RegexOptions.None, TimeSpan.FromSeconds(1));
        sinReglasDeEstado.Should().Be(vigente, "las reglas del estado son el único cambio del disparador");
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
            .And.Contain("IF OLD.\"Estado\" = 'Rechazada' AND NEW.\"Estado\" = 'Confirmada' THEN")
            .And.NotContain("IF OLD.\"Estado\" = 'Confirmada' AND NEW.\"Estado\" = 'Rechazada'",
                "Confirmada → Rechazada se permite: la PR 2 lo decidió (rechazar después de confirmar corta la lectura C4 en el acto)")
            .And.NotContain("GRANT", "el UPDATE del runtime sigue siendo solo de las dos columnas de la retirada")
            .And.NotContain("SECURITY DEFINER SET search_path TO 'pg_catalog', 'pg_temp' AS $$ BEGIN IF TG_OP");
        Normalizar(AnadeEstadoConfirmacionAsignaciones.RestauraSinEstado).Should().NotContain("PendienteDeConfirmar");
    }

    [Fact]
    public void Las_existentes_nacen_Confirmada_sin_UPDATE_y_el_indice_deja_fuera_las_Rechazadas()
    {
        var up = new AnadeEstadoConfirmacionAsignaciones().UpOperations;

        up.OfType<AddColumnOperation>().Single(c => c.Name == "Estado").DefaultValue.Should().Be("Confirmada", "D1");
        up.OfType<AddColumnOperation>().Single(c => c.Name == "DecididaEnUtc").DefaultValueSql.Should().Be("clock_timestamp()",
            "volátil para que PostgreSQL reescriba la tabla: con now() el instante de la migración quedaría en attmissingval, distinto en cada base migrada");
        var update = new Regex(@"\bUPDATE\s+(ONLY\s+)?(public\s*\.\s*)?""?AsignacionesTrabajadorContratoAcceso""?", RegexOptions.IgnoreCase);
        up.OfType<SqlOperation>().Should().NotContain(o => update.IsMatch(o.Sql), "D1 rellena con el DEFAULT del ADD COLUMN, sin UPDATE");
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
