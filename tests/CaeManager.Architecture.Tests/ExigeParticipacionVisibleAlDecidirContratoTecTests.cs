using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Xunit;

namespace CaeManager.Architecture.Tests;

public class ExigeParticipacionVisibleAlDecidirContratoTecTests
{
    private static string DecisionAnterior =>
        ExigeParNoRechazadoYContratoAbiertoInbound.DecidirContrato.Split("$$;")[0] + "$$;";

    [Fact]
    public void Up_bloquea_primero_el_contrato_y_revalida_y_bloquea_la_Participacion_visible_al_decidir()
    {
        var migracion = new ExigeParticipacionVisibleAlDecidirContratoTec();
        var up = migracion.UpOperations.Should().ContainSingle().Which.Should().BeOfType<SqlOperation>().Which.Sql;

        const string reloj = "    v_hoy date := (pg_catalog.now() AT TIME ZONE 'Europe/Madrid')::date;";
        const string vinculo = "c.\"TenantContratistaId\" = v_tec";
        const string actualizar = "UPDATE public.\"ContratosAcceso\" c";
        const string visible = LecturaInboundPorParticipacion.ParticipacionVisibleDelTenantTec;
        var visibleBloqueada = visible[..^1] + " FOR SHARE OF pa)";

        // El bloqueo previo exige también la línea Inbound vigente y, al aceptar, que el par no esté rechazado.
        var bloqueo = $$"""
                PERFORM 1 FROM public."ContratosAcceso" c
                 WHERE c."Id" = p_contrato
                   AND c."TenantContratistaId" = v_tec
                   AND c."TenantId" <> v_tec
                   AND NOT c."EstaEliminado"
                   AND c."Estado" = 'PendienteDeConfirmar'
                   AND EXISTS (SELECT 1 FROM public."ProductosContratados" pc
                                WHERE pc."TenantId" = c."TenantId" AND pc."Linea" = 'Inbound'
                                  AND pc."Estado" = 'Vigente' AND NOT pc."EstaEliminado"
                                  AND pc."VigenteDesdeUtc" <= pg_catalog.clock_timestamp())
                   -- Regla n.º 2 (R1-05): con el par rechazado no se acepta un contrato suelto; antes se confirma el par.
                   AND (NOT p_aceptar
                        OR NOT EXISTS (SELECT 1 FROM public."ConfirmacionesTenantTce" cf
                                        WHERE cf."TenantId" = v_tec AND cf."TenantTceId" = c."TenantId"
                                          AND cf."Estado" = 'Rechazado' AND cf."SustituidaEnUtc" IS NULL))
                   AND {{visible}}
                   FOR NO KEY UPDATE OF c;
                IF NOT FOUND THEN
                    RETURN NULL;
                END IF;
            """;

        var esperado = DecisionAnterior
            .Replace("    v_estado text;", $"{reloj}\n    v_estado text;", StringComparison.Ordinal)
            .Replace(vinculo, $"{vinculo}\n       AND {visibleBloqueada}", StringComparison.Ordinal)
            .Replace(actualizar, $"{bloqueo}\n    {actualizar}", StringComparison.Ordinal);
        up.ReplaceLineEndings("\n").Should().Be(esperado.ReplaceLineEndings("\n"));
    }

    [Fact]
    public void Down_restaura_exactamente_la_funcion_anterior_sin_reasignar_privilegios()
    {
        var migracion = new ExigeParticipacionVisibleAlDecidirContratoTec();
        var down = migracion.DownOperations.Should().ContainSingle().Which.Should().BeOfType<SqlOperation>().Which.Sql;

        down.Should().Be(DecisionAnterior);
    }
}
