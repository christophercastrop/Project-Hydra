using System.Text.RegularExpressions;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// <c>LecturaVeredictosTecPorAsignacion</c> sin base de datos: el texto que una revisión podría romper sin ponerla en rojo en
/// local. La función vuelve a tener <c>EXECUTE</c> para el runtime solo con la autoridad que le faltaba (participación vigente
/// y, para un Trabajador, asignación vigente y Confirmada con el Trabajador vivo) y sin perder nada de lo que ya protegía. El
/// comportamiento bajo <c>cae_app_runtime</c> y el Up/Down sobre el catálogo los mide <c>VeredictosTecBajoRuntimeTests</c>
/// (integración, solo en CI).
/// </summary>
public class LecturaVeredictosTecPorAsignacionTests
{
    private const string Firma = "public.app_inbound_tec_veredictos()";

    private const string SensibilidadNoEspecial = "td.\"Sensibilidad\" IN ('SinDatosPersonales', 'DatosPersonales')";
    private const string NoEsDeSalud = "NOT e.\"SoloConclusionAptitud\" AND " + SensibilidadNoEspecial;
    private const string SoloSiNoEsDeSalud = "CASE WHEN e.\"Estado\" = 'Rechazada' AND " + NoEsDeSalud;
    private const string IndicadorPorRequisito =
        "e.\"Estado\" = 'Aceptada' AND pg_catalog.bool_or(e.\"Estado\" = 'Rechazada' AND e.\"SoloConclusionAptitud\") OVER ( "
        + "PARTITION BY e.\"TenantId\", e.\"ContratoAccesoId\", e.\"TipoDocumentoId\", e.\"TrabajadorOrigenId\")";

    private static string Up => new LecturaVeredictosTecPorAsignacion()
        .UpOperations.OfType<SqlOperation>().Should().ContainSingle().Subject.Sql;

    private static string Down => new LecturaVeredictosTecPorAsignacion()
        .DownOperations.OfType<SqlOperation>().Should().ContainSingle().Subject.Sql;

    private static string Cuerpo => CuerpoDe(Up, "CREATE FUNCTION " + Firma);

    [Fact]
    public void Borra_y_crea_la_funcion_con_EXECUTE_solo_para_el_runtime()
    {
        Up.Should().StartWith($"DROP FUNCTION {Firma};\nCREATE FUNCTION {Firma}", "cambia el tipo de retorno: CREATE OR REPLACE no basta");
        Cuerpo.Should().Contain("LANGUAGE plpgsql VOLATILE SECURITY DEFINER").And.Contain("SET search_path TO 'pg_catalog', 'pg_temp'");
        Up.Should().EndWith(
            $"REVOKE ALL ON FUNCTION {Firma} FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;\n"
            + $"GRANT EXECUTE ON FUNCTION {Firma} TO cae_app_runtime;");
        Regex.Matches(Up, @"GRANT\s").Should().ContainSingle("ningún otro rol recibe nada");
        Regex.Matches(Up, @"CREATE\s").Should().ContainSingle("solo la función: ni tablas, ni políticas, ni auxiliares nuevas");
        Up.Should().NotContain("\r", "el texto de la función no depende del sistema que compila");
    }

    [Fact]
    public void Sin_propietario_que_evite_la_RLS_falla_cerrada_y_sin_contexto_firmado_lanza_42501_antes_de_leer()
    {
        var inicio = Cuerpo.IndexOf("BEGIN", StringComparison.Ordinal) + "BEGIN".Length;
        Cuerpo[inicio..].TrimStart().Should().StartWith("IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles");
        var contexto = Cuerpo.IndexOf("IF NOT COALESCE(public.app_ctx_valido(), false) OR public.app_ctx_tenant_id() IS NULL OR public.app_ctx_usuario_id() IS NULL THEN", StringComparison.Ordinal);
        var lectura = Cuerpo.IndexOf("RETURN QUERY", StringComparison.Ordinal);

        Cuerpo.Should().Contain("no evita la RLS").And.Contain("USING ERRCODE = '42501'");
        contexto.Should().BeGreaterThan(inicio);
        lectura.Should().BeGreaterThan(contexto, "nada se lee antes de las dos comprobaciones");
        Cuerpo.Should().Contain("v_tec := public.app_ctx_tenant_id();").And.NotContain("current_setting(");
    }

    [Fact]
    public void Exige_la_participacion_vigente_y_para_un_Trabajador_la_asignacion_Confirmada_con_el_Trabajador_vivo()
    {
        var normalizado = Normalizar(Cuerpo);

        normalizado.Should().Contain(Normalizar(LecturaInboundPorParticipacion.ParticipacionVigenteDelTenantTec))
            .And.Contain(Normalizar(LecturaVeredictosTecPorAsignacion.TrabajadorConAsignacionConfirmada))
            .And.Contain("WHERE e.\"TenantOrigenId\" = v_tec")
            .And.NotContain("c.\"TenantContratistaId\" = v_tec", "el Tenant TEC sale de la participación, no de la columna de compatibilidad");
        Normalizar(LecturaVeredictosTecPorAsignacion.TrabajadorConAsignacionConfirmada).Should().Contain(
            "public.app_inbound_trabajadores_del_contrato(v_tec, c.\"TenantId\", c.\"Id\", c.\"CentroId\")",
            "el Tenant TEC del contexto, el Tenant TCE, el contrato y el Centro que el contrato tiene hoy");

        // La auxiliar es la de C4: asignación sin retirar y Confirmada, del Tenant TCE que lee, y Trabajador vivo.
        var c4 = Normalizar(AnadeLecturaPerfilesDelContratoInbound.TrabajadoresDelContrato);
        c4.Should().Contain("a.\"RetiradaEnUtc\" IS NULL").And.Contain("a.\"Estado\" = 'Confirmada'")
            .And.Contain("a.\"TenantId\" = p_tenant AND a.\"TenantTceId\" = p_lector")
            .And.Contain("a.\"ContratoAccesoId\" = p_contrato AND a.\"CentroId\" = p_centro")
            .And.Contain("NOT t.\"EstaEliminado\" AND t.\"AnonimizadoEnUtc\" IS NULL");
    }

    [Fact]
    public void El_gate_D10_y_la_proteccion_de_salud_son_los_del_texto_anterior()
    {
        var anterior = CuerpoDe(LecturaInboundPorParticipacion.PorParticipacion(AnadeLecturaVeredictosTec.CreaFuncionVeredictosTec),
            "CREATE OR REPLACE FUNCTION " + Firma);

        GateD10(Cuerpo).Should().Be(GateD10(anterior), "estado, cierre, baja, fechas y línea Inbound del Tenant TCE");
        var normalizado = Normalizar(Cuerpo);
        normalizado.Should().Contain(SoloSiNoEsDeSalud + " THEN e.\"CausaRechazo\"::text END,")
            .And.Contain(SoloSiNoEsDeSalud + " THEN e.\"MotivoRechazo\"::text END,")
            .And.Contain("CASE WHEN e.\"Estado\" = 'Rechazada' THEN COALESCE(e.\"RechazadaEnUtc\", e.\"ValidadaEnUtc\") ELSE e.\"ValidadaEnUtc\" END")
            .And.Contain("AND e.\"Estado\" IN ('Aceptada', 'Rechazada')")
            .And.Contain("AND NOT e.\"EstaEliminado\"");
        Regex.Matches(Cuerpo, "e\\.\"CausaRechazo\"").Should().ContainSingle("la causa no sale por ningún otro camino");
        Regex.Matches(Cuerpo, "e\\.\"MotivoRechazo\"").Should().ContainSingle("el motivo no sale por ningún otro camino");
        Cuerpo.Should().NotContain("\"ConclusionAptitud\"").And.NotContain("<> 'CategoriaEspecialSalud'");
        // Una aptitud de solo conclusión Aceptada puede ser «No apto»: no sale como veredicto, ni la conclusión por otro camino.
        normalizado.Should().Contain("AND NOT (e.\"Estado\" = 'Aceptada' AND e.\"SoloConclusionAptitud\")");
        Cuerpo.Should().Contain("v_hoy := (pg_catalog.now() AT TIME ZONE 'Europe/Madrid')::date;");
    }

    [Fact]
    public void Ninguna_columna_del_resultado_identifica_a_una_persona()
    {
        var columnas = Regex.Match(Cuerpo, @"RETURNS TABLE\((?<columnas>[^)]*)\)").Groups["columnas"].Value;
        Regex.Matches(columnas, "\"(?<nombre>[A-Za-z]+)\"").Select(m => m.Groups["nombre"].Value).Should().Equal(
            "ContratoAccesoId", "DocumentoOrigenId", "TipoDocumentoId", "Estado", "CausaRechazo", "MotivoRechazo", "FechaVeredictoUtc",
            "FechaEmision", "FechaVencimiento", "TipoTceAdmiteTolerancia", "RequisitoTieneRechazoDeSoloConclusion");

        var select = Proyeccion();
        const string fechaVisible = "CASE WHEN e.\"Estado\" <> 'Rechazada' OR (" + NoEsDeSalud + ")";
        select.Should().Contain(
            $"{fechaVisible} THEN e.\"FechaEmision\" END, {fechaVisible} THEN e.\"FechaVencimiento\" END,",
            "ambas fechas vienen de la evidencia y solo se enmascaran en rechazos de salud");
        select.Should().NotContainAny("Usuario", "ValidadaPor", "RechazadaPor", "Sujeto", "ArchivoUrl", "HuellaSha256",
            "AutorizacionId");
        Regex.Matches(select, "TrabajadorOrigenId").Should().ContainSingle("solo agrupa, sin devolver el identificador");
    }

    [Fact]
    public void La_tolerancia_sale_del_tipo_adjudicado_del_catalogo_del_Tenant_TCE()
    {
        var gruposSinTolerancia = string.Join(", ", ReglaToleranciaRequisito.GruposSinTolerancia
            .Select(g => g.ToString()).OrderBy(g => g, StringComparer.Ordinal).Select(g => $"'{g}'"));
        Proyeccion().Should().Contain(
            $"CASE WHEN e.\"Estado\" = 'Aceptada' AND td.\"Grupo\" NOT IN ({gruposSinTolerancia}) "
            + $"AND {SensibilidadNoEspecial} THEN true ELSE false END,");
        Normalizar(Cuerpo).Should().Contain(
            "JOIN public.\"TiposDocumento\" td ON td.\"TenantId\" = e.\"TenantId\" AND td.\"Id\" = e.\"TipoDocumentoId\"");
    }

    [Fact]
    public void El_rechazo_de_solo_conclusion_llega_como_un_booleano_por_requisito_en_las_filas_aceptadas()
    {
        Proyeccion().Should().EndWith(IndicadorPorRequisito);
        Normalizar(Cuerpo).Should().Contain("\"RequisitoTieneRechazoDeSoloConclusion\" boolean)");
    }

    [Fact]
    public void El_Down_vuelve_al_texto_por_participacion_sin_EXECUTE_para_ningun_rol_de_aplicacion()
    {
        Down.Should().Be(LecturaVeredictosTecPorAsignacion.RestauraFuncionSinConsumidor);
        Down.Should().StartWith($"DROP FUNCTION {Firma};\n")
            .And.Contain(LecturaInboundPorParticipacion.PorParticipacion(AnadeLecturaVeredictosTec.CreaFuncionVeredictosTec))
            .And.EndWith($"REVOKE ALL ON FUNCTION {Firma} FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;");
        Regex.Matches(Down, @"GRANT\s").Should().BeEmpty("como la dejó EndureceFuncionesDefinerInbound");
        EndureceFuncionesDefinerInbound.SinConsumidor.Should().Contain(Firma, "control: la migración que retiró EXECUTE");
    }

    private static string CuerpoDe(string sql, string cabecera)
    {
        var inicio = sql.IndexOf(cabecera, StringComparison.Ordinal);
        inicio.Should().BeGreaterThan(-1, cabecera);
        return sql[inicio..sql.IndexOf("$$;", inicio, StringComparison.Ordinal)];
    }

    private static string Normalizar(string texto) => Regex.Replace(texto, @"\s+", " ").Trim();

    private static string Proyeccion()
    {
        var cuerpo = Cuerpo;
        var inicio = cuerpo.IndexOf("RETURN QUERY", StringComparison.Ordinal);
        return Normalizar(cuerpo[inicio..cuerpo.IndexOf("FROM public.\"EvidenciasInbound\"", inicio, StringComparison.Ordinal)]);
    }

    // Del filtro de baja del contrato al cierre del EXISTS de la línea Inbound, con los espacios normalizados.
    private static string GateD10(string cuerpo)
    {
        const string desde = "AND NOT c.\"EstaEliminado\"";
        const string hasta = "pg_catalog.clock_timestamp())";
        var inicio = cuerpo.IndexOf(desde, StringComparison.Ordinal);
        inicio.Should().BeGreaterThan(-1);
        var fin = cuerpo.IndexOf(hasta, inicio, StringComparison.Ordinal);
        fin.Should().BeGreaterThan(inicio);
        return Normalizar(cuerpo[inicio..(fin + hasta.Length)]);
    }
}
