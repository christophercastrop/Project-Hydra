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
        // Cada posición se exige antes de compararla: un IndexOf de -1 (el literal desaparecido) pasaría la comparación
        // (ronda 1 de Codex).
        var regla = vincular.IndexOf(Abierto, StringComparison.Ordinal);
        var bloqueo = vincular.IndexOf("FROM public.\"ContratosAcceso\" c", StringComparison.Ordinal);
        var forUpdate = bloqueo < 0 ? -1 : vincular.IndexOf("FOR UPDATE;", bloqueo, StringComparison.Ordinal);
        var candados = vincular.IndexOf("pg_advisory_xact_lock", StringComparison.Ordinal);
        regla.Should().BeGreaterThanOrEqualTo(0, "la regla de contrato abierto está en la función");
        bloqueo.Should().BeGreaterThanOrEqualTo(0, "la función lee el contrato");
        forUpdate.Should().BeGreaterThanOrEqualTo(0, "la lectura del contrato lo bloquea");
        candados.Should().BeGreaterThanOrEqualTo(0, "el cotejo toma sus candados");
        vincular.Should().NotContain("FOR SHARE", "el bloqueo del contrato es exclusivo");
        regla.Should().BeGreaterThan(forUpdate, "la regla mira la fila ya bloqueada")
            .And.BeLessThan(candados, "antes de cotejar ni contar");
        ExigeParNoRechazadoYContratoAbiertoInbound.VincularContratoPorCifAnterior.Should().NotContain("v_cierre");
    }

    /// <summary>
    /// R3-02 para todos los caminos y para la ranura anterior: el disparador rechaza, sin condición de rol, el primer
    /// vínculo de un contrato cerrado con el mismo predicado que la función por CIF, antes y después de la fila; el Down lo
    /// quita antes de devolver las funciones. Lo que hace bajo <c>cae_app_runtime</c> lo mide
    /// <c>AtajoVinculoSoloVigentesBajoRuntimeTests</c>.
    /// </summary>
    [Fact]
    public void El_disparador_rechaza_vincular_un_contrato_cerrado_y_el_Down_lo_quita()
    {
        var disparador = ExigeParNoRechazadoYContratoAbiertoInbound.VinculoSoloAbierto;
        disparador.Should().Contain("CREATE FUNCTION public.contrato_acceso_vinculo_solo_abierto() RETURNS trigger\n    LANGUAGE plpgsql\n    SET search_path TO 'pg_catalog', 'pg_temp'\n")
            .And.Contain("USING ERRCODE = 'check_violation', CONSTRAINT = 'TR_ContratosAcceso_VinculoSoloAbierto';")
            .And.Contain("BEFORE UPDATE OF \"TenantContratistaId\" ON public.\"ContratosAcceso\"\n    FOR EACH ROW\n")
            .And.Contain("NEW.\"TenantContratistaId\" IS NOT NULL\n          AND NEW.\"TenantContratistaId\" IS DISTINCT FROM OLD.\"TenantContratistaId\"")
            .And.Contain("OLD.\"FechaCierreReal\" IS NOT NULL OR OLD.\"Estado\" NOT IN ('PendienteDeConfirmar', 'Activo', 'Suspendido')")
            .And.Contain("NEW.\"FechaCierreReal\" IS NOT NULL OR NEW.\"Estado\" NOT IN ('PendienteDeConfirmar', 'Activo', 'Suspendido')")
            .And.NotContain("current_user").And.NotContain("SECURITY DEFINER");

        ExigeParNoRechazadoYContratoAbiertoInbound.QuitaVinculoSoloAbierto.Should()
            .Contain("DROP TRIGGER \"TR_ContratosAcceso_VinculoSoloAbierto\" ON public.\"ContratosAcceso\";")
            .And.Contain("DROP FUNCTION public.contrato_acceso_vinculo_solo_abierto();");

        var migracion = new ExigeParNoRechazadoYContratoAbiertoInbound();
        TextosSql(migracion, arriba: true).Should().Equal(
            ExigeParNoRechazadoYContratoAbiertoInbound.DecidirContrato,
            ExigeParNoRechazadoYContratoAbiertoInbound.VincularContratoPorCif,
            disparador);
        TextosSql(migracion, arriba: false).Should().Equal(
            ExigeParNoRechazadoYContratoAbiertoInbound.QuitaVinculoSoloAbierto,
            ExigeParNoRechazadoYContratoAbiertoInbound.DecidirContratoAnterior,
            ExigeParNoRechazadoYContratoAbiertoInbound.VincularContratoPorCifAnterior);
    }

    private static List<string> TextosSql(Microsoft.EntityFrameworkCore.Migrations.Migration migracion, bool arriba) =>
        (arriba ? migracion.UpOperations : migracion.DownOperations)
            .OfType<Microsoft.EntityFrameworkCore.Migrations.Operations.SqlOperation>()
            .Select(o => o.Sql)
            .ToList();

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
