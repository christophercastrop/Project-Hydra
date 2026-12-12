using System.Text.RegularExpressions;
using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Texto de la migración IN-43b, PR 2b-1 (<see cref="AnadeVigenciaPerfilTrabajador"/>) sin base de datos. El comportamiento en
/// PostgreSQL (versión vigente en la lectura, disparador, clave única, RLS y purga) lo prueban
/// <c>LecturaInboundBajoRuntimeTests.Perfiles</c>, <c>PerfilTrabajadorBajoRuntimeTests</c> y <c>EjecucionPurgaTests</c> en CI.
/// </summary>
public class VigenciaPerfilTrabajadorEsquemaTests
{
    private static string Normalizar(string sql) => Regex.Replace(sql, @"\s+", " ");

    [Fact]
    public void La_lectura_de_perfiles_solo_cambia_la_eleccion_de_la_version_vigente_hoy()
    {
        // Mata: devolver la versión de mañana, varias filas por Trabajador o la más antigua, o tocar guardias, condición o
        // privilegios al reescribirla.
        var vigente = AnadeVigenciaPerfilTrabajador.PerfilesDelContratoVigente;
        var cuerpo = Normalizar(vigente);
        cuerpo.Should().Contain("SELECT DISTINCT ON (p.\"TrabajadorId\") p.\"TrabajadorId\", p.\"CodigoPuesto\"::text")
            .And.Contain("WHERE p.\"TenantId\" = v_lec.tenant_contratista AND p.\"VigenteDesde\" <= v_hoy AND EXISTS (SELECT 1 FROM lec)")
            .And.Contain("ORDER BY p.\"TrabajadorId\", p.\"VigenteDesde\" DESC; END;")
            .And.Contain("v_hoy := (pg_catalog.now() AT TIME ZONE 'Europe/Madrid')::date;")
            .And.StartWith("CREATE OR REPLACE FUNCTION public.app_inbound_perfiles_del_contrato(p_contrato uuid)");

        vigente.Replace("DISTINCT ON (p.\"TrabajadorId\") ", "", StringComparison.Ordinal)
            .Replace("\n                       AND p.\"VigenteDesde\" <= v_hoy", "", StringComparison.Ordinal)
            .Replace(", p.\"VigenteDesde\" DESC;", ";", StringComparison.Ordinal)
            .Should().Be(AnadeVigenciaPerfilTrabajador.PerfilesDelContratoAnterior, "nada más cambia");
        AnadeVigenciaPerfilTrabajador.PerfilesDelContratoAnterior.Should().Be(
            AnadeLecturaPerfilesDelContratoInbound.PerfilesDelContrato.Replace(
                "CREATE FUNCTION ", "CREATE OR REPLACE FUNCTION ", StringComparison.Ordinal));
        Regex.Matches(cuerpo, @"\bGRANT\b").Should().BeEmpty("el GRANT a cae_app_runtime no llega en esta PR");
        cuerpo.Should().Contain("REVOKE ALL ON FUNCTION public.app_inbound_perfiles_del_contrato(uuid) FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;");
    }

    [Fact]
    public void Ninguna_otra_migracion_redefine_la_lectura_de_perfiles()
    {
        // La reescritura parte del texto con que se creó la función, no de la definición vigente: una migración intermedia que
        // la redefiniera quedaría revertida en silencio. Quien añada otra, que parta de PerfilesDelContratoVigente y la apunte aquí.
        typeof(AnadeVigenciaPerfilTrabajador).Assembly.GetTypes()
            .Where(t => t is { IsAbstract: false } && typeof(Migration).IsAssignableFrom(t))
            .Where(t => ((Migration)Activator.CreateInstance(t)!).UpOperations.OfType<SqlOperation>()
                .Any(o => Regex.IsMatch(o.Sql, @"\bFUNCTION\s+(""?public""?\s*\.\s*)?""?app_inbound_perfiles_del_contrato""?\s*\(",
                    RegexOptions.IgnoreCase)))
            .Select(t => t.Name)
            .Should().BeEquivalentTo(nameof(AnadeLecturaPerfilesDelContratoInbound), nameof(AnadeVigenciaPerfilTrabajador));
    }

    [Fact]
    public void El_disparador_rechaza_cambios_y_altas_de_sucesoras_que_ya_habrian_empezado()
    {
        // Mata: comparar con «<» (la versión de hoy se podría reescribir) o dejar mover el día o el Trabajador de una versión.
        var sql = Normalizar(AnadeVigenciaPerfilTrabajador.VersionEmpezadaNoCambia);
        sql.Should().Contain("IF (CASE WHEN TG_OP = 'INSERT' THEN NEW.\"VigenteDesde\" <= v_hoy AND EXISTS (" +
                             " SELECT 1 FROM public.\"PerfilesTrabajador\" p " +
                             "WHERE p.\"TenantId\" = NEW.\"TenantId\" AND p.\"TrabajadorId\" = NEW.\"TrabajadorId\" ) " +
                             "ELSE OLD.\"VigenteDesde\" <= v_hoy " +
                             "OR NEW.\"VigenteDesde\" IS DISTINCT FROM OLD.\"VigenteDesde\" " +
                             "OR NEW.\"TrabajadorId\" IS DISTINCT FROM OLD.\"TrabajadorId\" END) THEN RAISE EXCEPTION")
            .And.Contain("USING ERRCODE = 'check_violation', CONSTRAINT = 'TR_PerfilesTrabajador_VersionEmpezadaNoCambia'; END IF; RETURN NEW;")
            .And.Contain("BEFORE INSERT OR UPDATE ON public.\"PerfilesTrabajador\" FOR EACH ROW")
            .And.Contain("SECURITY INVOKER").And.Contain("SET search_path TO 'pg_catalog', 'pg_temp'");
    }

    [Fact]
    public void El_disparador_toma_el_dia_del_reloj_de_la_sentencia_y_no_del_inicio_de_la_transaccion()
    {
        // Revisión Codex de la #383, media 2: now(), current_date, transaction_timestamp() y LOCALTIMESTAMP se fijan al empezar la
        // transacción. Una que empieza a las 23:59:59 de Madrid y actualiza a las 00:00:01 vería todavía futura la versión que
        // acaba de entrar en vigor. Solo clock_timestamp() avanza dentro de la transacción.
        var sql = AnadeVigenciaPerfilTrabajador.VersionEmpezadaNoCambia;
        Regex.Matches(sql, @"\b(now|transaction_timestamp|statement_timestamp)\s*\(|\bcurrent_(date|timestamp)\b|\blocaltimestamp\b",
            RegexOptions.IgnoreCase).Should().BeEmpty();
        Regex.Matches(sql, @"pg_catalog\.clock_timestamp\(\) AT TIME ZONE 'Europe/Madrid'").Should().ContainSingle();
    }

    [Fact]
    public void La_senal_aplica_el_mismo_corte_por_dia_que_la_lectura()
    {
        // Revisión Codex de la #383, baja 5. Mata: una versión que empieza mañana avisaría a un Tenant TCE que no la puede leer.
        var vigente = AnadeVigenciaPerfilTrabajador.TrabajadoresConPerfilVigente;
        Normalizar(vigente).Should().StartWith(
                "CREATE OR REPLACE FUNCTION public.app_inbound_trabajadores_con_perfil_del_contrato(p_tenant uuid, p_lector uuid, p_contrato uuid, p_centro uuid)")
            .And.Contain("WHERE p.\"TenantId\" = p_tenant AND p.\"VigenteDesde\" <= (pg_catalog.now() AT TIME ZONE 'Europe/Madrid')::date AND p.\"TrabajadorId\" IN")
            .And.Contain("REVOKE ALL ON FUNCTION public.app_inbound_trabajadores_con_perfil_del_contrato(uuid, uuid, uuid, uuid) FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;")
            .And.NotContain("SECURITY DEFINER").And.NotContain("GRANT ");

        vigente.Replace("                 AND p.\"VigenteDesde\" <= (pg_catalog.now() AT TIME ZONE 'Europe/Madrid')::date\n", "", StringComparison.Ordinal)
            .Should().Be(AnadeVigenciaPerfilTrabajador.TrabajadoresConPerfilAnterior, "nada más cambia");
        AnadeVigenciaPerfilTrabajador.TrabajadoresConPerfilAnterior.Should().Be(
            AnadeLecturaPerfilesDelContratoInbound.TrabajadoresConPerfilDelContrato.Replace(
                "CREATE FUNCTION ", "CREATE OR REPLACE FUNCTION ", StringComparison.Ordinal));

        typeof(AnadeVigenciaPerfilTrabajador).Assembly.GetTypes()
            .Where(t => t is { IsAbstract: false } && typeof(Migration).IsAssignableFrom(t))
            .Where(t => ((Migration)Activator.CreateInstance(t)!).UpOperations.OfType<SqlOperation>()
                .Any(o => Regex.IsMatch(o.Sql, @"\bFUNCTION\s+(""?public""?\s*\.\s*)?""?app_inbound_trabajadores_con_perfil_del_contrato""?\s*\(",
                    RegexOptions.IgnoreCase)))
            .Select(t => t.Name)
            .Should().BeEquivalentTo([nameof(AnadeLecturaPerfilesDelContratoInbound), nameof(AnadeVigenciaPerfilTrabajador)],
                "la reescritura parte del texto con que se creó: quien añada otra, que parta de TrabajadoresConPerfilVigente");
    }

    [Fact]
    public void El_Up_anade_la_columna_antes_de_la_clave_y_el_Down_restaura_la_funcion_anterior()
    {
        var migracion = new AnadeVigenciaPerfilTrabajador();
        var up = migracion.UpOperations.ToList();
        var columna = up.OfType<AddColumnOperation>().Should().ContainSingle().Subject;
        (columna.Name, columna.IsNullable, columna.DefaultValueSql)
            .Should().Be(("VigenteDesde", false, "(now() AT TIME ZONE 'Europe/Madrid')::date"));
        up.IndexOf(columna).Should().BeLessThan(up.IndexOf(up.OfType<CreateIndexOperation>().Single()),
            "los perfiles existentes toman su día antes de que la clave lo incluya");
        up.OfType<CreateIndexOperation>().Single().Columns.Should().Equal("TenantId", "TrabajadorId", "VigenteDesde");
        up.OfType<SqlOperation>().Select(o => o.Sql).Should().Equal(
            AnadeVigenciaPerfilTrabajador.VersionEmpezadaNoCambia, AnadeVigenciaPerfilTrabajador.TrabajadoresConPerfilVigente,
            AnadeVigenciaPerfilTrabajador.PerfilesDelContratoVigente);
        up.Should().NotContain(o => o is DropColumnOperation || o is DropTableOperation || o is RenameColumnOperation,
            "la ranura anterior del relevo sigue leyendo la tabla");

        var down = migracion.DownOperations;
        down.OfType<SqlOperation>().Select(o => o.Sql).Should().Equal(
            AnadeVigenciaPerfilTrabajador.PerfilesDelContratoAnterior, AnadeVigenciaPerfilTrabajador.TrabajadoresConPerfilAnterior,
            AnadeVigenciaPerfilTrabajador.QuitaVersionEmpezadaNoCambia);
        down.OfType<CreateIndexOperation>().Single().IsUnique.Should().BeTrue("el Down falla si hay dos versiones: no las borra");
        down.Should().NotContain(o => o is SqlOperation && ((SqlOperation)o).Sql.Contains("DELETE"));
    }

    [Fact]
    public void El_Down_deshace_cada_operacion_del_Up_y_quita_la_columna_al_final()
    {
        // Revisión Codex de la #383, baja 6: sin el DropColumn, el Down «funciona» y el siguiente Up falla al añadir una
        // columna que ya existe. El Up/Down/Up con una fila lo prueba PerfilTrabajadorBajoRuntimeTests en CI.
        var migracion = new AnadeVigenciaPerfilTrabajador();
        var up = migracion.UpOperations.ToList();
        var down = migracion.DownOperations.ToList();

        var columna = down.OfType<DropColumnOperation>().Should().ContainSingle().Subject;
        (columna.Table, columna.Name).Should().Be(("PerfilesTrabajador", "VigenteDesde"));
        down.IndexOf(columna).Should().Be(down.Count - 1, "la clave anterior se recrea antes de quitar la columna que no incluye");

        down.OfType<DropIndexOperation>().Should().ContainSingle()
            .Which.Name.Should().Be(up.OfType<CreateIndexOperation>().Single().Name);
        down.OfType<CreateIndexOperation>().Should().ContainSingle()
            .Which.Name.Should().Be(up.OfType<DropIndexOperation>().Single().Name);
        down.OfType<CreateIndexOperation>().Single().Columns.Should().Equal("TenantId", "TrabajadorId");
        down.Should().HaveCount(up.Count, "una operación de vuelta por cada una de ida");
    }
}
