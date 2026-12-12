using System.Text.RegularExpressions;
using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Sin base de datos: el texto de <see cref="AcotaLecturasYReferenciaInbound"/> (SQL04 y SQL09). El tope de los ingresos
/// (SQL08) lo fija <see cref="LecturaInboundPorParticipacionTests"/>; qué hace cada función bajo el runtime, las pruebas de
/// integración.
/// </summary>
public class AcotaLecturasYReferenciaInboundEsquemaTests
{
    private const string AsignacionesV1 = "public.app_inbound_tce_asignaciones_del_contrato(uuid)";

    private static readonly AcotaLecturasYReferenciaInbound Migracion = new();

    private static List<string> Up => Migracion.UpOperations.OfType<SqlOperation>().Select(o => o.Sql).ToList();

    private static List<string> Down => Migracion.DownOperations.OfType<SqlOperation>().Select(o => o.Sql).ToList();

    private static string Plano(string sql) => Regex.Replace(sql, @"\s+", " ").Trim();

    private static string ReferenciaOriginal =>
        LecturaInboundPorParticipacion.PorContrato(AnadeVinculoContratoPorCifInbound.CreaPredicadoTenantTecElegibleParaContrato);

    [Fact]
    public void El_Up_solo_retira_EXECUTE_de_la_v1_al_runtime_y_el_Down_le_devuelve_el_GRANT_con_el_que_se_creo()
    {
        Up.Should().HaveCount(3);
        Down.Should().HaveCount(3);
        Up[0].Should().Be($"REVOKE EXECUTE ON FUNCTION {AsignacionesV1} FROM cae_app_runtime;",
            "la v2 con testigo es la única que llama la aplicación; la v1 sigue existiendo con su propietario");
        Down[2].Should().Be($"GRANT EXECUTE ON FUNCTION {AsignacionesV1} TO cae_app_runtime;");
        AnadeAsignacionesDelContratoParaTce.CreaLecturaTce.Should().Contain(Down[2], "el mismo GRANT con el que la creó su migración");
        string.Concat(Up.Concat(Down)).Should().NotContain("_v2", "la v2 no se toca");
    }

    [Fact]
    public void La_referencia_del_atajo_exige_un_contrato_sin_estado_final_y_el_Down_vuelve_al_texto_de_su_creacion()
    {
        var up = Up[2];
        up.Should().StartWith("CREATE OR REPLACE FUNCTION public.app_inbound_tenant_tec_elegible_para_contrato(",
            "CREATE OR REPLACE conserva propietario y privilegios");
        up.Should().NotContain("REVOKE").And.NotContain("GRANT");

        // ContratoVinculadoSinFinalizar.SinEstadoFinal: PendienteDeConfirmar, o Activo o Suspendido sin cierre real.
        const string sinEstadoFinal = "AND NOT c.\"EstaEliminado\" AND (c.\"Estado\" = 'PendienteDeConfirmar'"
            + " OR (c.\"Estado\" IN ('Activo', 'Suspendido') AND c.\"FechaCierreReal\" IS NULL));";
        Plano(up).Replace(sinEstadoFinal, "AND NOT c.\"EstaEliminado\";", StringComparison.Ordinal)
            .Should().Be(Plano(ReferenciaOriginal), "fuera del filtro de estado, la función es la misma");

        Plano(Down[0]).Should().Be(Plano(ReferenciaOriginal), "la única definición anterior: la de AnadeVinculoContratoPorCifInbound");
    }
}
