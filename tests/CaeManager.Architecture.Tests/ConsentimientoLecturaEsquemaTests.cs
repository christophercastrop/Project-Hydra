using System.Text.RegularExpressions;
using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Esquema del consentimiento único de lectura documental (B-09a, CA-22, D-5) sin base de datos: el texto de la migración que
/// una revisión podría romper sin ponerla en rojo en local. En CI, <c>LecturaInboundBajoRuntimeTests</c> mide los
/// privilegios, la volatilidad y el fallo cerrado de la función, y <c>CoberturaRlsDelModeloTests</c> la RLS de toda tabla con
/// TenantId (también <c>ConfirmacionesTenantTce</c>, por estar en el modelo). <c>LecturaInboundBajoRuntimeTests</c> prueba
/// además bajo <c>cae_app_runtime</c> que sin confirmación vigente en estado Confirmado del Tenant TEC el Tenant TCE no lee, y
/// <c>ConsentimientoLecturaBajoRuntimeTests</c> el resto del comportamiento: revocaciones, gate D10, aislamiento de las tres
/// tablas, Soporte TALVEG y los disparadores en el alta y en la segunda transición.
/// </summary>
public class ConsentimientoLecturaEsquemaTests
{
    private const string Funcion = "public.app_inbound_tce_tenants_tec_con_lectura()";

    private static string Up => new AnadeConsentimientoLecturaDocumental()
        .UpOperations.OfType<SqlOperation>().Should().ContainSingle().Subject.Sql;

    private static string Cuerpo
    {
        get
        {
            var inicio = Up.IndexOf($"CREATE FUNCTION {Funcion}", StringComparison.Ordinal);
            inicio.Should().BeGreaterThan(-1);
            return Up[inicio..Up.IndexOf("$$;", inicio, StringComparison.Ordinal)];
        }
    }

    [Theory]
    [InlineData("ConsentimientosLecturaDocumental", "\"RevocadoPorUsuarioId\", \"RevocadoEnUtc\"")]
    [InlineData("RevocacionesLecturaTenantTce", "\"RestablecidaPorUsuarioId\", \"RestablecidaEnUtc\"")]
    [InlineData("ConfirmacionesTenantTce", "\"SustituidaPorUsuarioId\", \"SustituidaEnUtc\"")]
    public void Cada_tabla_es_del_Tenant_TEC_con_RLS_forzada_y_el_runtime_solo_escribe_su_transicion(string tabla, string columnas)
    {
        var t = $"public.\"{tabla}\"";
        var normalizado = Regex.Replace(Up, @"\s+", " ");

        normalizado.Should().Contain($"ALTER TABLE {t} ENABLE ROW LEVEL SECURITY;")
            .And.Contain($"ALTER TABLE ONLY {t} FORCE ROW LEVEL SECURITY;")
            .And.Contain($"CREATE POLICY aislamiento_tenant ON {t} " +
                         "USING (\"TenantId\" = (SELECT public.app_ctx_tenant_id())) " +
                         "WITH CHECK (\"TenantId\" = (SELECT public.app_ctx_tenant_id()));")
            .And.Contain($"REVOKE ALL ON TABLE {t} FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;")
            .And.Contain($"GRANT SELECT, INSERT ON TABLE {t} TO cae_app_runtime;")
            .And.Contain($"GRANT UPDATE ({columnas}) ON TABLE {t} TO cae_app_runtime;")
            .And.Contain($"GRANT SELECT ON TABLE {t} TO cae_app_soporte;");
        Regex.Matches(normalizado, $@"CREATE POLICY \w+ ON {Regex.Escape(t)}").Should().ContainSingle(
            "una sola política, la del Tenant propietario: ninguna deja ver la fila al Tenant TCE");
    }

    [Fact]
    public void Nadie_borra_ni_el_aprovisionamiento_recibe_nada_y_las_filas_son_inmutables_tras_su_transicion()
    {
        var normalizado = Regex.Replace(Up, @"\s+", " ");

        Regex.Matches(normalizado, @"GRANT [^;]*DELETE").Should().BeEmpty("se revoca o se restablece, no se borra");
        Regex.Matches(normalizado, @"GRANT [^;]* TO cae_app_aprovisionamiento").Should().BeEmpty();
        Regex.Matches(normalizado, @"GRANT (?!SELECT ON TABLE)[^;]* TO cae_app_soporte").Should().BeEmpty(
            "Soporte TALVEG solo lee, y solo dentro de su Sesión Privilegiada sobre el Tenant TEC (aislamiento_tenant)");
        normalizado.Should().Contain("CREATE TRIGGER \"TR_ConsentimientosLectura_Inmutable\" BEFORE INSERT OR UPDATE ON public.\"ConsentimientosLecturaDocumental\"")
            .And.Contain("CREATE TRIGGER \"TR_RevocacionesLecturaTce_Inmutable\" BEFORE INSERT OR UPDATE ON public.\"RevocacionesLecturaTenantTce\"")
            .And.Contain("CREATE TRIGGER \"TR_ConfirmacionesTenantTce_Inmutable\" BEFORE INSERT OR UPDATE ON public.\"ConfirmacionesTenantTce\"")
            .And.Contain("IF OLD.\"RevocadoEnUtc\" IS NOT NULL THEN")
            .And.Contain("IF OLD.\"RestablecidaEnUtc\" IS NOT NULL THEN")
            .And.Contain("IF OLD.\"SustituidaEnUtc\" IS NOT NULL THEN");
        Up.Should().NotContain("current_setting(", "desde «contraer» se lee el contexto firmado, no el GUC suelto");
    }

    [Theory]
    [InlineData("consentimiento_lectura_inmutable", "RevocadoEnUtc", "RevocadoPorUsuarioId")]
    [InlineData("revocacion_lectura_tce_inmutable", "RestablecidaEnUtc", "RestablecidaPorUsuarioId")]
    [InlineData("confirmacion_tenant_tce_inmutable", "SustituidaEnUtc", "SustituidaPorUsuarioId")]
    public void Ninguna_fila_nace_con_su_transicion_hecha(string funcion, string instante, string autor)
    {
        var inicio = Up.IndexOf($"CREATE FUNCTION public.{funcion}()", StringComparison.Ordinal);
        inicio.Should().BeGreaterThan(-1);
        var cuerpo = Regex.Replace(Up[inicio..Up.IndexOf("$$;", inicio, StringComparison.Ordinal)], @"\s+", " ");

        // En el alta, antes de mirar OLD (que en un INSERT no existe): la transición nunca viene ya hecha.
        cuerpo.Should().Contain($"BEGIN IF TG_OP = 'INSERT' THEN IF NEW.\"{instante}\" IS NOT NULL OR NEW.\"{autor}\" IS NOT NULL THEN")
            .And.Contain("USING ERRCODE = 'check_violation'; END IF; RETURN NEW; END IF;");
        cuerpo.IndexOf("TG_OP = 'INSERT'", StringComparison.Ordinal).Should().BeLessThan(
            cuerpo.IndexOf("OLD.", StringComparison.Ordinal), "la rama del alta va antes de cualquier lectura de OLD");
    }

    [Fact]
    public void La_funcion_del_Tenant_TCE_es_SECURITY_DEFINER_sin_parametros_y_solo_la_ejecuta_el_runtime()
    {
        Cuerpo.Should().Contain("SECURITY DEFINER").And.Contain("SET search_path TO 'pg_catalog', 'pg_temp'")
            .And.Contain("RETURNS TABLE(\"TenantTecId\" uuid)");
        Up.Should().Contain($"REVOKE ALL ON FUNCTION {Funcion} FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;")
            .And.Contain($"GRANT EXECUTE ON FUNCTION {Funcion} TO cae_app_runtime;");
        Regex.Matches(Up, @"GRANT EXECUTE").Should().ContainSingle("ninguna otra función se expone");
    }

    [Fact]
    public void Sin_propietario_que_evite_la_RLS_falla_cerrada_y_sin_contexto_firmado_lanza_42501_antes_de_leer()
    {
        var inicio = Cuerpo.IndexOf("BEGIN", StringComparison.Ordinal) + "BEGIN".Length;
        Cuerpo[inicio..].TrimStart().Should().StartWith("IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles");
        var guardia = Cuerpo.IndexOf("WHERE rolname = current_user AND (rolsuper OR rolbypassrls)", StringComparison.Ordinal);
        var contexto = Cuerpo.IndexOf("IF NOT COALESCE(public.app_ctx_valido(), false) OR public.app_ctx_tenant_id() IS NULL OR public.app_ctx_usuario_id() IS NULL THEN", StringComparison.Ordinal);
        var lectura = Cuerpo.IndexOf("RETURN QUERY", StringComparison.Ordinal);

        Cuerpo.Should().Contain("USING ERRCODE = '42501'");
        guardia.Should().BeGreaterThan(-1);
        contexto.Should().BeGreaterThan(guardia);
        lectura.Should().BeGreaterThan(contexto, "nada se lee antes de las dos comprobaciones");
    }

    [Fact]
    public void El_Tenant_TCE_sale_del_contexto_firmado_y_solo_ve_Tenants_TEC_con_contrato_consentimiento_confirmacion_y_sin_revocacion()
    {
        var normalizado = Regex.Replace(Cuerpo, @"\s+", " ");

        normalizado.Should().Contain("v_tce := public.app_ctx_tenant_id();")
            .And.Contain("FROM public.\"ContratosAcceso\" c WHERE c.\"TenantId\" = v_tce AND NOT c.\"EstaEliminado\"")
            .And.Contain("AND c.\"TenantContratistaId\" IS NOT NULL")
            .And.Contain("WHERE co.\"TenantId\" = c.\"TenantContratistaId\" AND co.\"RevocadoEnUtc\" IS NULL)")
            // El contrato lo escribe el Tenant TCE; solo la confirmación vigente del Tenant TEC, en su propio Tenant, abre la
            // lectura (cierra el hallazgo alto de la ronda 1: un contrato que nace Activo no basta).
            .And.Contain("AND EXISTS (SELECT 1 FROM public.\"ConfirmacionesTenantTce\" cf " +
                         "WHERE cf.\"TenantId\" = c.\"TenantContratistaId\" AND cf.\"TenantTceId\" = v_tce " +
                         "AND cf.\"Estado\" = 'Confirmado' AND cf.\"SustituidaEnUtc\" IS NULL)")
            .And.Contain("AND NOT EXISTS (SELECT 1 FROM public.\"RevocacionesLecturaTenantTce\" r " +
                         "WHERE r.\"TenantId\" = c.\"TenantContratistaId\" AND r.\"TenantTceId\" = v_tce AND r.\"RestablecidaEnUtc\" IS NULL)");
        Cuerpo.Should().NotContainAny(["UsuarioId", "VersionTexto", "OtorgadoEnUtc", "RevocadaEnUtc", "DecididaEnUtc"],
            "la función dice quién lee, no quién consintió ni cuándo ni qué texto");
    }

    [Fact]
    public void El_gate_D10_es_el_predicado_de_contrato_de_app_inbound_tenant_contratista_del_contrato_y_la_funcion_es_VOLATILE()
    {
        // El texto vigente del gate entre Tenants: el que deja GateInboundConRelojDeEvaluacion. Allí el Tenant lector y el día
        // llegan como p_lector y p_hoy; aquí salen del contexto firmado (v_tce) y del reloj de Europe/Madrid (v_hoy).
        var reloj = new GateInboundConRelojDeEvaluacion().UpOperations.OfType<SqlOperation>().Single().Sql;
        var referencia = GateD10(reloj).Replace("p_lector", "v_tce", StringComparison.Ordinal)
            .Replace("p_hoy", "v_hoy", StringComparison.Ordinal);

        GateD10(Cuerpo).Should().Be(referencia,
            "solo un contrato Activo o Finalizado, no eliminado, en fechas, sin cierre real anterior a hoy, vinculado y con la " +
            "línea Inbound vigente del Tenant TCE da lectura: el mismo gate que la lectura de Documentos entre Tenants");
        referencia.Should().Contain("c.\"Estado\" IN ('Activo', 'Finalizado')")
            .And.Contain("(c.\"FechaCierreReal\" IS NULL OR v_hoy <= c.\"FechaCierreReal\")",
                "control: la normalización no vació la referencia");
        Cuerpo.Should().Contain("LANGUAGE plpgsql VOLATILE SECURITY DEFINER")
            .And.Contain("v_hoy := (pg_catalog.now() AT TIME ZONE 'Europe/Madrid')::date;");
    }

    [Fact]
    public void Los_CHECK_los_indices_unicos_filtrados_y_las_columnas_de_nacimiento_del_disparador_estan_en_la_migracion()
    {
        var migracion = new AnadeConsentimientoLecturaDocumental();
        var checks = migracion.UpOperations.OfType<CreateTableOperation>()
            .SelectMany(t => t.CheckConstraints).ToDictionary(c => c.Name, c => c.Sql);
        var indices = migracion.UpOperations.OfType<CreateIndexOperation>().ToDictionary(i => i.Name);
        var normalizado = Regex.Replace(Up, @"\s+", " ");

        checks.Should().ContainKey("CK_RevocacionesLecturaTce_TceAjeno").WhoseValue.Should().Be("\"TenantTceId\" <> \"TenantId\"");
        checks.Keys.Should().Contain(["CK_ConsentimientosLectura_VersionTextoNoVacia", "CK_ConsentimientosLectura_RevocacionEntera",
            "CK_ConsentimientosLectura_RevocacionNoAnterior", "CK_RevocacionesLecturaTce_RestablecimientoEntero",
            "CK_RevocacionesLecturaTce_RestablecimientoNoAnterior"]);
        indices["IX_ConsentimientosLectura_UnoSinRevocarPorTenant"].Should().Match<CreateIndexOperation>(
            i => i.IsUnique && i.Filter == "\"RevocadoEnUtc\" IS NULL" && i.Columns.SequenceEqual(new[] { "TenantId" }));
        indices["IX_RevocacionesLecturaTce_UnaVigentePorPar"].Should().Match<CreateIndexOperation>(
            i => i.IsUnique && i.Filter == "\"RestablecidaEnUtc\" IS NULL" && i.Columns.SequenceEqual(new[] { "TenantId", "TenantTceId" }));
        checks.Should().ContainKey("CK_ConfirmacionesTenantTce_TceAjeno").WhoseValue.Should().Be("\"TenantTceId\" <> \"TenantId\"");
        checks.Should().ContainKey("CK_ConfirmacionesTenantTce_Estado").WhoseValue.Should().Be("\"Estado\" IN ('Confirmado', 'Rechazado')");
        checks.Keys.Should().Contain(["CK_ConfirmacionesTenantTce_SustitucionEntera", "CK_ConfirmacionesTenantTce_SustitucionNoAnterior"]);
        indices["IX_ConfirmacionesTenantTce_UnaVigentePorPar"].Should().Match<CreateIndexOperation>(
            i => i.IsUnique && i.Filter == "\"SustituidaEnUtc\" IS NULL" && i.Columns.SequenceEqual(new[] { "TenantId", "TenantTceId" }));
        foreach (var columna in new[] { "TenantId", "OtorgadoPorUsuarioId", "OtorgadoEnUtc", "VersionTexto", "TenantTceId",
                     "RevocadaPorUsuarioId", "RevocadaEnUtc", "Estado", "DecididaPorUsuarioId", "DecididaEnUtc" })
            normalizado.Should().Contain($"OR NEW.\"{columna}\" IS DISTINCT FROM OLD.\"{columna}\"", "la columna de nacimiento no cambia");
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
        return Regex.Replace(cuerpo[inicio..(fin + hasta.Length)], @"\s+", " ");
    }
}
