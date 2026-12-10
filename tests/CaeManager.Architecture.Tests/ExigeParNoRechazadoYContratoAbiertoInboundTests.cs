using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Xunit;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// El texto de la migración <see cref="ExigeParNoRechazadoYContratoAbiertoInbound"/> (R1-05 y R3-02) sin base de datos: el
/// Up redefine las dos funciones con la misma firma, <c>SECURITY DEFINER</c>, <c>search_path</c> y privilegios, y con la regla
/// nueva; el Down las devuelve al texto exacto que crearon sus migraciones. Lo que hacen bajo <c>cae_app_runtime</c> lo
/// miden <c>DecisionesTenantTecCommandsBajoRuntimeTests</c> y <c>VinculoContratoPorCifBajoRuntimeTests</c>, solo en CI.
/// </summary>
public class ExigeParNoRechazadoYContratoAbiertoInboundTests
{
    private const string Cabecera = "    RETURNS text\n    LANGUAGE plpgsql VOLATILE SECURITY DEFINER\n    SET search_path TO 'pg_catalog', 'pg_temp'\n";

    public static TheoryData<string, string, string, string> Funciones => new()
    {
        {
            ExigeParNoRechazadoYContratoAbiertoInbound.DecidirContrato,
            ExigeParNoRechazadoYContratoAbiertoInbound.DecidirContratoAnterior,
            "public.app_inbound_tec_decidir_contrato(p_contrato uuid, p_aceptar boolean)",
            "public.app_inbound_tec_decidir_contrato(uuid, boolean)"
        },
        {
            ExigeParNoRechazadoYContratoAbiertoInbound.VincularContratoPorCif,
            ExigeParNoRechazadoYContratoAbiertoInbound.VincularContratoPorCifAnterior,
            "public.app_inbound_vincular_contrato_por_cif(p_contrato uuid, p_version uuid)",
            "public.app_inbound_vincular_contrato_por_cif(uuid, uuid)"
        },
    };

    [Theory]
    [MemberData(nameof(Funciones))]
    public void Up_y_Down_redefinen_la_misma_funcion_con_su_contrato_y_sus_privilegios(string up, string down, string firma, string tipos)
    {
        foreach (var texto in new[] { up, down }.Select(t => t.ReplaceLineEndings("\n")))
        {
            texto.Should().StartWith($"CREATE OR REPLACE FUNCTION {firma}\n{Cabecera}");
            texto.Should().Contain($"REVOKE ALL ON FUNCTION {tipos} FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;")
                .And.Contain($"GRANT EXECUTE ON FUNCTION {tipos} TO cae_app_runtime;")
                .And.NotContain("DROP FUNCTION");
        }
    }

    [Fact]
    public void Up_anade_las_dos_reglas_y_Down_las_quita()
    {
        const string ParRechazado = "cf.\"Estado\" = 'Rechazado' AND cf.\"SustituidaEnUtc\" IS NULL";
        ExigeParNoRechazadoYContratoAbiertoInbound.DecidirContrato.Should().Contain(ParRechazado).And.Contain("AND (NOT p_aceptar");
        ExigeParNoRechazadoYContratoAbiertoInbound.DecidirContratoAnterior.Should().NotContain("ConfirmacionesTenantTce");

        const string Abierto = "IF v_cierre IS NOT NULL OR v_estado IS NULL OR v_estado NOT IN ('PendienteDeConfirmar', 'Activo', 'Suspendido') THEN";
        var vincular = ExigeParNoRechazadoYContratoAbiertoInbound.VincularContratoPorCif;
        vincular.Should().Contain(Abierto);
        vincular.IndexOf(Abierto, StringComparison.Ordinal).Should()
            .BeGreaterThan(vincular.IndexOf("FOR UPDATE;", StringComparison.Ordinal), "la regla mira la fila ya bloqueada")
            .And.BeLessThan(vincular.IndexOf("pg_advisory_xact_lock", StringComparison.Ordinal), "antes de cotejar ni contar");
        ExigeParNoRechazadoYContratoAbiertoInbound.VincularContratoPorCifAnterior.Should().NotContain("v_cierre");
    }

    [Fact]
    public void Down_es_el_texto_que_crearon_sus_migraciones_salvo_CREATE_OR_REPLACE()
    {
        AnadeAsignacionYCorteLecturaInbound.FuncionesTec.Should().Contain(
            ExigeParNoRechazadoYContratoAbiertoInbound.DecidirContratoAnterior
                .Split("$$;")[0].Replace("CREATE OR REPLACE FUNCTION", "CREATE FUNCTION", StringComparison.Ordinal));
        AnadeVinculoContratoPorCifInbound.CreaFuncionVincularContratoPorCif.Should().Contain(
            ExigeParNoRechazadoYContratoAbiertoInbound.VincularContratoPorCifAnterior
                .Split("$$;")[0].Replace("CREATE OR REPLACE FUNCTION", "CREATE FUNCTION", StringComparison.Ordinal));
    }
}
