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
    public void El_disparador_solo_deja_cambiar_la_version_que_aun_no_ha_empezado()
    {
        // Mata: comparar con «<» (la versión de hoy se podría reescribir) o dejar mover el día o el Trabajador de una versión.
        // El disparador vigila solo el UPDATE: el día de inicio de un alta lo decide el dominio (PerfilTrabajador.Cambiar), y
        // cambiar eso es una decisión aparte, no un efecto lateral de este texto.
        var sql = Normalizar(AnadeVigenciaPerfilTrabajador.VersionEmpezadaNoCambia);
        sql.Should().Contain("IF OLD.\"VigenteDesde\" <= (pg_catalog.now() AT TIME ZONE 'Europe/Madrid')::date " +
                             "OR NEW.\"VigenteDesde\" IS DISTINCT FROM OLD.\"VigenteDesde\" " +
                             "OR NEW.\"TrabajadorId\" IS DISTINCT FROM OLD.\"TrabajadorId\" THEN RAISE EXCEPTION")
            .And.Contain("USING ERRCODE = 'check_violation', CONSTRAINT = 'TR_PerfilesTrabajador_VersionEmpezadaNoCambia'; END IF; RETURN NEW;")
            .And.Contain("BEFORE UPDATE ON public.\"PerfilesTrabajador\" FOR EACH ROW")
            .And.Contain("SECURITY INVOKER").And.Contain("SET search_path TO 'pg_catalog', 'pg_temp'")
            .And.NotContain("INSERT");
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
            AnadeVigenciaPerfilTrabajador.VersionEmpezadaNoCambia, AnadeVigenciaPerfilTrabajador.PerfilesDelContratoVigente);
        up.Should().NotContain(o => o is DropColumnOperation || o is DropTableOperation || o is RenameColumnOperation,
            "la ranura anterior del relevo sigue leyendo la tabla");

        var down = migracion.DownOperations;
        down.OfType<SqlOperation>().Select(o => o.Sql).Should().Equal(
            AnadeVigenciaPerfilTrabajador.PerfilesDelContratoAnterior, AnadeVigenciaPerfilTrabajador.QuitaVersionEmpezadaNoCambia);
        down.OfType<CreateIndexOperation>().Single().IsUnique.Should().BeTrue("el Down falla si hay dos versiones: no las borra");
        down.Should().NotContain(o => o is SqlOperation && ((SqlOperation)o).Sql.Contains("DELETE"));
    }
}
