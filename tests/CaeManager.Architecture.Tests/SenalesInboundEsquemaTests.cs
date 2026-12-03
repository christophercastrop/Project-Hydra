using System.Text.RegularExpressions;
using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Texto de la migración B-21a (X-3) sin base de datos: lo que una revisión podría romper sin ponerla en rojo en local. El
/// comportamiento bajo <c>cae_app_runtime</c> (a quién avisa la señal, RLS con dos Tenants TCE y dos TEC, privilegios,
/// disparador) lo prueba <c>SenalesInboundBajoRuntimeTests</c> en CI, y el contrato de privilegios de la función,
/// <c>LecturaInboundBajoRuntimeTests</c>.
/// </summary>
public class SenalesInboundEsquemaTests
{
    private const string Senales = "public.\"SenalesInbound\"";

    private static string Normalizar(string sql) => Regex.Replace(sql, @"\s+", " ");

    private static string TodoElUp => string.Join("\n", AnadeSenalesInbound.TablaSenales, AnadeSenalesInbound.FuncionSenalar);

    private static string CuerpoSenalar
    {
        get
        {
            var sql = AnadeSenalesInbound.FuncionSenalar;
            var inicio = sql.IndexOf("FUNCTION public.app_inbound_senalar(", StringComparison.Ordinal);
            inicio.Should().BeGreaterThan(-1);
            return sql[inicio..sql.IndexOf("$$;", inicio, StringComparison.Ordinal)];
        }
    }

    [Fact]
    public void La_senal_es_del_Tenant_TCE_con_RLS_forzada_y_una_sola_politica()
    {
        // Mata: quitar ENABLE o FORCE, cambiar la política o añadir otra que deje ver la fila a otro Tenant.
        var normalizado = Normalizar(TodoElUp);

        normalizado.Should().Contain($"ALTER TABLE {Senales} ENABLE ROW LEVEL SECURITY;")
            .And.Contain($"ALTER TABLE ONLY {Senales} FORCE ROW LEVEL SECURITY;")
            .And.Contain($"CREATE POLICY aislamiento_tenant ON {Senales} " +
                         "USING (\"TenantId\" = (SELECT public.app_ctx_tenant_id())) " +
                         "WITH CHECK (\"TenantId\" = (SELECT public.app_ctx_tenant_id()));")
            .And.Contain($"REVOKE ALL ON TABLE {Senales} FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;")
            .And.Contain($"GRANT SELECT ON TABLE {Senales} TO cae_app_soporte;");
        Regex.Matches(normalizado, $@"CREATE POLICY \w+ ON {Regex.Escape(Senales)}").Should().ContainSingle();
    }

    [Fact]
    public void El_runtime_no_inserta_senales_solo_marca_la_procesada_y_nadie_borra()
    {
        // Mata: dar INSERT al runtime (el Tenant TCE podría fabricarse señales), ampliar el UPDATE o dar DELETE.
        var normalizado = Normalizar(TodoElUp);

        normalizado.Should().Contain($"GRANT SELECT ON TABLE {Senales} TO cae_app_runtime;")
            .And.Contain($"GRANT UPDATE (\"ProcesadaEnUtc\") ON TABLE {Senales} TO cae_app_runtime;")
            .And.Contain($"CREATE TRIGGER \"TR_SenalesInbound_SoloSeProcesa\" BEFORE INSERT OR UPDATE ON {Senales}");
        Regex.Matches(normalizado, @"GRANT [^;]*INSERT").Should().BeEmpty();
        Regex.Matches(normalizado, @"GRANT [^;]*DELETE").Should().BeEmpty("la señal no se borra");
        Regex.Matches(normalizado, @"GRANT [^;]* TO cae_app_aprovisionamiento").Should().BeEmpty();
    }

    [Fact]
    public void El_disparador_no_es_SECURITY_DEFINER_y_fija_el_search_path()
    {
        var inicio = TodoElUp.IndexOf("FUNCTION public.senal_inbound_solo_se_procesa()", StringComparison.Ordinal);
        inicio.Should().BeGreaterThan(-1);
        var cuerpo = TodoElUp[inicio..TodoElUp.IndexOf("$$;", inicio, StringComparison.Ordinal)];
        cuerpo.Should().NotContain("SECURITY DEFINER").And.Contain("SET search_path TO 'pg_catalog', 'pg_temp'");
    }

    [Fact]
    public void Senalar_falla_cerrada_sin_propietario_que_evite_la_RLS_y_sin_contexto_firmado_y_solo_la_ejecuta_el_runtime()
    {
        // Mata: quitar cualquiera de las dos guardias, invertir su orden, o exponer la función a soporte o a PUBLIC.
        var cuerpo = CuerpoSenalar;
        var inicio = cuerpo.IndexOf("BEGIN", StringComparison.Ordinal) + "BEGIN".Length;

        cuerpo.Should().Contain("SECURITY DEFINER").And.Contain("SET search_path TO 'pg_catalog', 'pg_temp'")
            .And.Contain("USING ERRCODE = '42501'");
        cuerpo[inicio..].TrimStart().Should().StartWith("IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles");
        var guardia = cuerpo.IndexOf("WHERE rolname = current_user AND (rolsuper OR rolbypassrls)", StringComparison.Ordinal);
        var contexto = cuerpo.IndexOf(
            "IF NOT COALESCE(public.app_ctx_valido(), false) OR public.app_ctx_tenant_id() IS NULL OR public.app_ctx_usuario_id() IS NULL THEN",
            StringComparison.Ordinal);
        guardia.Should().BeGreaterThan(-1);
        contexto.Should().BeGreaterThan(guardia);

        var normalizado = Normalizar(AnadeSenalesInbound.FuncionSenalar);
        normalizado.Should().Contain("REVOKE ALL ON FUNCTION public.app_inbound_senalar(text, uuid) FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;")
            .And.Contain("GRANT EXECUTE ON FUNCTION public.app_inbound_senalar(text, uuid) TO cae_app_runtime;");
        Regex.Matches(TodoElUp, "GRANT EXECUTE").Should().ContainSingle("solo se expone app_inbound_senalar");
    }

    [Fact]
    public void Senalar_calcula_el_Tenant_TCE_con_la_condicion_de_X1_y_nunca_lo_recibe_por_parametro()
    {
        // Mata: aceptar el Tenant TCE o el contrato por parámetro, saltarse app_inbound_lectura_del_contrato (C1 a C3, gate
        // D10 y línea Inbound) o app_inbound_documentos_del_contrato (filtros del Documento y C4), o tomar el Tenant TEC de
        // otro sitio que el contexto firmado.
        var cuerpo = Normalizar(CuerpoSenalar);

        cuerpo.Should().Contain("FUNCTION public.app_inbound_senalar(p_tipo text, p_id uuid) RETURNS void")
            .And.Contain("v_tec := public.app_ctx_tenant_id();")
            .And.Contain("FROM public.\"ContratosAcceso\" c CROSS JOIN LATERAL public.app_inbound_lectura_del_contrato(c.\"TenantId\", c.\"Id\", v_hoy) l")
            .And.Contain("WHERE c.\"TenantContratistaId\" = v_tec AND c.\"TenantId\" <> v_tec AND l.tenant_contratista = v_tec")
            .And.Contain("AND EXISTS (SELECT 1 FROM public.app_inbound_documentos_del_contrato(v_tec, c.\"TenantId\", c.\"Id\", l.centro_id) x WHERE x = p_id)")
            .And.Contain("ON CONFLICT (\"TenantId\", \"ContratoAccesoId\", \"Tipo\", \"ObjetoId\") WHERE \"ProcesadaEnUtc\" IS NULL DO NOTHING;");
        Regex.Matches(cuerpo, "INSERT INTO").Should().ContainSingle("la función solo escribe la señal");
        cuerpo.Should().NotContainAny(["\"Documentos\"", "\"Trabajadores\"", "\"AsignacionesTrabajadorContratoAcceso\"",
            "\"ConsentimientosLecturaDocumental\""], "la condición de X-1 no se copia: se llama a las auxiliares de B-09a2");
    }

    [Fact]
    public void Un_tipo_desconocido_o_un_id_nulo_se_rechazan_antes_de_escribir()
    {
        // Mata: quitar la guarda del tipo (una señal de un tipo sin condición) o del id.
        var cuerpo = Normalizar(CuerpoSenalar);
        var guarda = cuerpo.IndexOf("IF p_tipo IS DISTINCT FROM 'DocumentoSubido' OR p_id IS NULL THEN", StringComparison.Ordinal);

        guarda.Should().BeGreaterThan(-1);
        cuerpo.IndexOf("INSERT INTO", StringComparison.Ordinal).Should().BeGreaterThan(guarda);
        cuerpo.Should().Contain("USING ERRCODE = '22023'");
    }

    [Fact]
    public void La_senal_no_tiene_columnas_de_datos_ni_de_usuario()
    {
        // Mata: añadir a la señal una columna de texto libre, de nombre o de usuario.
        var up = new AnadeSenalesInbound().UpOperations;
        var tabla = up.OfType<CreateTableOperation>().Single(t => t.Name == "SenalesInbound");

        tabla.Columns.Select(c => c.Name).Should().BeEquivalentTo(
            ["Id", "TenantId", "TenantOrigenId", "ContratoAccesoId", "Tipo", "ObjetoId", "CreadaEnUtc", "ProcesadaEnUtc"]);
        tabla.CheckConstraints.Should().Contain(c => c.Name == "CK_SenalesInbound_Tipo" && c.Sql == "\"Tipo\" IN ('DocumentoSubido')");
        up.OfType<CreateIndexOperation>().Should().ContainSingle(i => i.Name == "IX_SenalesInbound_UnaSinProcesar" && i.IsUnique
            && i.Filter == "\"ProcesadaEnUtc\" IS NULL"
            && i.Columns.SequenceEqual(new[] { "TenantId", "ContratoAccesoId", "Tipo", "ObjetoId" }));
    }

    [Fact]
    public void El_Down_se_niega_primero_si_hay_filas_y_ninguna_SQL_usa_gen_random_uuid_ni_el_GUC_suelto()
    {
        // Mata: un Down que borre señales sin avisar, o un id que no sea v7.
        var down = new AnadeSenalesInbound().DownOperations;
        var guarda = down.First().Should().BeOfType<SqlOperation>().Which;
        guarda.Sql.Should().Be(AnadeSenalesInbound.NegarDownConDatos);
        // Mata: sacar la guarda de la transacción de la migración (suppressTransaction): si abortara, el NO FORCE quedaría
        // aplicado.
        guarda.SuppressTransaction.Should().BeFalse();
        AnadeSenalesInbound.NegarDownConDatos.Should().Contain($"LOCK TABLE {Senales} IN ACCESS EXCLUSIVE MODE;");

        // Mata: contar las señales con FORCE puesto (sin Tenant en el contexto, el propietario no vería ninguna y el Down
        // borraría las de todos), quitar FORCE después de contar, o quitar la negativa cuando la RLS sigue activa.
        var negar = Normalizar(AnadeSenalesInbound.NegarDownConDatos);
        var sinForce = negar.IndexOf($"ALTER TABLE ONLY {Senales} NO FORCE ROW LEVEL SECURITY;", StringComparison.Ordinal);
        var rlsActiva = negar.IndexOf(
            "IF pg_catalog.row_security_active('public.\"SenalesInbound\"'::regclass) THEN RAISE EXCEPTION", StringComparison.Ordinal);
        var cuenta = negar.IndexOf($"IF EXISTS (SELECT 1 FROM {Senales}) THEN", StringComparison.Ordinal);
        sinForce.Should().BeGreaterThan(-1);
        rlsActiva.Should().BeGreaterThan(sinForce);
        cuenta.Should().BeGreaterThan(rlsActiva);
        negar.Should().NotContain("DISABLE ROW LEVEL SECURITY", "basta con quitar FORCE: el propietario deja de estar sujeto")
            .And.NotContain("SECURITY DEFINER");

        var todo = TodoElUp + AnadeSenalesInbound.QuitaFuncionYDisparador;
        todo.Should().NotContain("gen_random_uuid").And.NotContain("current_setting(");
        AnadeSenalesInbound.QuitaFuncionYDisparador.Should().Contain("DROP FUNCTION public.app_inbound_senalar(text, uuid);");
    }
}
