using System.Text.RegularExpressions;
using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// <c>EndureceFuncionesDefinerInbound</c> sin base de datos: el texto que una revisión podría romper sin ponerla en rojo en
/// local. Inventario de las funciones <c>app_inbound_*</c> que toca y de sus privilegios: dos lecturas inversas que pasan a
/// filtrar al Trabajador anonimizado o eliminado, la decisión de asignaciones que no confirma a ese Trabajador, y tres
/// funciones sin consumidor que pierden <c>EXECUTE</c>. Lo que hacen bajo <c>cae_app_runtime</c> lo mide la integración, solo
/// en CI (<c>IngresosTecBajoRuntimeTests</c>, <c>CredencialesTecBajoRuntimeTests</c>,
/// <c>DecisionAsignacionesTceBajoRuntimeTests</c>, <c>VeredictosTecBajoRuntimeTests</c>,
/// <c>ConsentimientoLecturaBajoRuntimeTests</c> y el inventario de <c>LecturaInboundBajoRuntimeTests</c>).
/// </summary>
public class EndureceFuncionesDefinerInboundTests
{
    private static List<string> Up => new EndureceFuncionesDefinerInbound().UpOperations.OfType<SqlOperation>().Select(o => o.Sql).ToList();

    private static List<string> Down => new EndureceFuncionesDefinerInbound().DownOperations.OfType<SqlOperation>().Select(o => o.Sql).ToList();

    private static string Normalizado(string sql) => Regex.Replace(sql, @"\s+", " ");

    private static string FiltroTrabajadorVivo(string columna) =>
        Normalizado(string.Format(EndureceFuncionesDefinerInbound.TrabajadorVivoDelTenantTec, columna));

    [Fact]
    public void El_Up_toca_solo_las_seis_funciones_y_no_concede_nada()
    {
        Up.Should().HaveCount(4);
        Up.Take(3).Select(sql => Regex.Match(sql, @"^CREATE OR REPLACE FUNCTION public\.(\w+)\(").Groups[1].Value).Should().Equal(
            "app_inbound_tec_ingresos", "app_inbound_tec_credenciales", "app_inbound_tce_decidir_asignacion");
        Up.Take(3).Should().OnlyContain(sql => !sql.Contains("REVOKE") && !sql.Contains("GRANT"),
            "CREATE OR REPLACE conserva propietario y privilegios de las tres funciones reescritas");

        var todo = string.Join("\n", Up);
        todo.Should().NotContain("GRANT ", "el Up solo retira privilegios");
        foreach (var intacta in new[] { "app_inbound_tec_decidir_contrato", "app_inbound_tec_requerimientos", "app_inbound_senalar" })
            todo.Should().NotContain(intacta, $"{intacta} queda fuera de esta migración");
        todo.Should().NotContain("ALTER TABLE").And.NotContain("POLICY");
    }

    [Fact]
    public void Las_tres_funciones_sin_consumidor_pierden_EXECUTE_para_todos_los_roles_de_aplicacion_y_el_Down_lo_devuelve()
    {
        var retira = Up[3];
        EndureceFuncionesDefinerInbound.SinConsumidor.Should().Equal(
            "public.app_inbound_tce_tenants_tec_con_lectura()", "public.app_inbound_tec_cupo_contrato(uuid)",
            "public.app_inbound_tec_veredictos()");
        foreach (var firma in EndureceFuncionesDefinerInbound.SinConsumidor)
        {
            retira.Should().Contain(
                $"REVOKE ALL ON FUNCTION {firma} FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;");
            Down[0].Should().Contain($"GRANT EXECUTE ON FUNCTION {firma} TO cae_app_runtime;",
                "el Down vuelve al privilegio con que la creó su migración");
        }

        Regex.Matches(retira, "REVOKE").Should().HaveCount(3);
        Down[0].Should().NotContain("cae_app_soporte").And.NotContain("cae_app_aprovisionamiento").And.NotContain("PUBLIC");
    }

    [Fact]
    public void Ingresos_y_credenciales_parten_del_texto_por_participacion_y_filtran_al_Trabajador_vivo_una_vez()
    {
        foreach (var (sql, columna) in new[] { (Up[0], "e.\"TrabajadorOrigenId\""), (Up[1], "cr.\"TrabajadorOrigenId\"") })
        {
            var normalizado = Normalizado(sql);
            normalizado.Should().NotContain(Normalizado(LecturaInboundPorParticipacion.FiltroPorContrato));
            Regex.Matches(normalizado, Regex.Escape(Normalizado(LecturaInboundPorParticipacion.ParticipacionVigenteDelTenantTec)))
                .Should().ContainSingle("conserva la participación vigente de IN-44, parte 2b3");
            Regex.Matches(normalizado, Regex.Escape(FiltroTrabajadorVivo(columna))).Should().ContainSingle(columna);
        }

        // Quitar el filtro devuelve exactamente el texto vigente: nada más cambia.
        Normalizado(Up[0]).Replace(" AND " + FiltroTrabajadorVivo("e.\"TrabajadorOrigenId\""), "", StringComparison.Ordinal)
            .Should().Be(Normalizado(EndureceFuncionesDefinerInbound.IngresosVigente));
        Normalizado(Up[1]).Replace(" AND " + FiltroTrabajadorVivo("cr.\"TrabajadorOrigenId\""), "", StringComparison.Ordinal)
            .Should().Be(Normalizado(EndureceFuncionesDefinerInbound.CredencialesVigente));
    }

    [Fact]
    public void El_filtro_del_Trabajador_vivo_es_el_criterio_del_cupo_sobre_el_Tenant_TEC_del_contexto()
    {
        var filtro = FiltroTrabajadorVivo("x");
        filtro.Should().Contain("FROM public.\"Trabajadores\" t")
            .And.Contain("t.\"TenantId\" = v_tec AND t.\"Id\" = x")
            .And.Contain("NOT t.\"EstaEliminado\" AND t.\"AnonimizadoEnUtc\" IS NULL");
        filtro.Should().StartWith("EXISTS (", "sin la fila del Trabajador en su Tenant TEC no sale nada: falla cerrada");
    }

    [Fact]
    public void Confirmar_exige_y_bloquea_un_Trabajador_vivo_antes_de_Retirada_y_rechazar_no_lo_mira()
    {
        var decision = Normalizado(Up[2]);
        var comprobacion = decision.IndexOf(
            "IF p_confirmar THEN PERFORM 1 FROM public.\"Trabajadores\" t WHERE t.\"TenantId\" = v_tec AND t.\"Id\" = v_trabajador AND NOT t.\"EstaEliminado\" AND t.\"AnonimizadoEnUtc\" IS NULL FOR SHARE; IF NOT FOUND THEN RETURN 'NoEncontrada'; END IF; END IF;",
            StringComparison.Ordinal);
        comprobacion.Should().BeGreaterThan(-1,
            "la misma lectura que mira la baja y la anonimización bloquea la fila con FOR SHARE (FOR KEY SHARE no choca con su UPDATE)"); comprobacion.Should().BeLessThan(decision.IndexOf("IF v_retirada IS NOT NULL THEN", StringComparison.Ordinal),
            "Retirada y SinCambios no distinguen a un Trabajador que la base ya no muestra");
        comprobacion.Should().BeGreaterThan(decision.IndexOf("SELECT a.\"Estado\"::text, a.\"RetiradaEnUtc\", a.\"TrabajadorId\" INTO v_estado, v_retirada, v_trabajador", StringComparison.Ordinal));
        decision.Should().NotContain("'Trabajador", "ninguna respuesta nueva: la aplicación ya conoce NoEncontrada");
        Regex.Matches(decision, "RETURN '(\\w+)'").Select(m => m.Groups[1].Value).Distinct().Should().BeEquivalentTo(
            "NoEncontrada", "Retirada", "SinCambios", "YaRechazada", "SuperaCupo");
    }

    [Fact]
    public void El_Down_devuelve_las_tres_funciones_al_texto_vigente()
    {
        Down.Should().HaveCount(4);
        Down[1].Should().Be(EndureceFuncionesDefinerInbound.DecisionVigente);
        Down[2].Should().Be(EndureceFuncionesDefinerInbound.CredencialesVigente);
        Down[3].Should().Be(EndureceFuncionesDefinerInbound.IngresosVigente);
        EndureceFuncionesDefinerInbound.IngresosVigente.Should().Be(
            LecturaInboundPorParticipacion.PorParticipacion(AnadeLecturaIngresosTec.CreaFuncionIngresosTec));
        EndureceFuncionesDefinerInbound.CredencialesVigente.Should().Be(
            LecturaInboundPorParticipacion.PorParticipacion(AnadeLecturaCredencialesTec.CreaFuncionCredencialesTec));
        var creacion = AnadeDecisionAsignacionesTce.CreaFuncionDecidirAsignacion;
        Normalizado(EndureceFuncionesDefinerInbound.DecisionVigente).Should().Be(Normalizado(
            creacion[..creacion.IndexOf("REVOKE ALL", StringComparison.Ordinal)]
                .Replace("CREATE FUNCTION ", "CREATE OR REPLACE FUNCTION ", StringComparison.Ordinal)).Trim(),
            "la decisión vigente es la de su creación, sin el REVOKE y el GRANT que conserva CREATE OR REPLACE");
    }
}
