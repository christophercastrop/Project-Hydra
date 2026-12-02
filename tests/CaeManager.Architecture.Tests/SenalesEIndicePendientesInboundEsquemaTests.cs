using System.Text.RegularExpressions;
using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Texto de la migración B-21a (X-3, D-3 y D-4) sin base de datos: lo que una revisión podría romper sin ponerla en rojo en
/// local. El comportamiento bajo <c>cae_app_runtime</c> (a quién avisa la señal, RLS con dos Tenants TCE y dos TEC,
/// privilegios, disparadores) lo prueba <c>SenalesEIndicePendientesBajoRuntimeTests</c> en CI, y el contrato de privilegios
/// de la función, <c>LecturaInboundBajoRuntimeTests</c>.
/// </summary>
public class SenalesEIndicePendientesInboundEsquemaTests
{
    private const string Senales = "public.\"SenalesInbound\"";
    private const string Pendientes = "public.\"PendientesValidacionInbound\"";

    private static string Normalizar(string sql) => Regex.Replace(sql, @"\s+", " ");

    private static string TodoElUp => string.Join("\n", AnadeSenalesEIndicePendientesInbound.TablaSenales,
        AnadeSenalesEIndicePendientesInbound.TablaPendientes, AnadeSenalesEIndicePendientesInbound.FuncionSenalar);

    private static string CuerpoSenalar
    {
        get
        {
            var sql = AnadeSenalesEIndicePendientesInbound.FuncionSenalar;
            var inicio = sql.IndexOf("FUNCTION public.app_inbound_senalar(", StringComparison.Ordinal);
            inicio.Should().BeGreaterThan(-1);
            return sql[inicio..sql.IndexOf("$$;", inicio, StringComparison.Ordinal)];
        }
    }

    [Theory]
    [InlineData("SenalesInbound")]
    [InlineData("PendientesValidacionInbound")]
    public void Las_dos_tablas_son_del_Tenant_TCE_con_RLS_forzada_y_una_sola_politica(string tabla)
    {
        // Mata: quitar ENABLE o FORCE, cambiar la política o añadir otra que deje ver la fila a otro Tenant.
        var t = $"public.\"{tabla}\"";
        var normalizado = Normalizar(TodoElUp);

        normalizado.Should().Contain($"ALTER TABLE {t} ENABLE ROW LEVEL SECURITY;")
            .And.Contain($"ALTER TABLE ONLY {t} FORCE ROW LEVEL SECURITY;")
            .And.Contain($"CREATE POLICY aislamiento_tenant ON {t} " +
                         "USING (\"TenantId\" = (SELECT public.app_ctx_tenant_id())) " +
                         "WITH CHECK (\"TenantId\" = (SELECT public.app_ctx_tenant_id()));")
            .And.Contain($"REVOKE ALL ON TABLE {t} FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;")
            .And.Contain($"GRANT SELECT ON TABLE {t} TO cae_app_soporte;");
        Regex.Matches(normalizado, $@"CREATE POLICY \w+ ON {Regex.Escape(t)}").Should().ContainSingle();
    }

    [Fact]
    public void El_runtime_no_inserta_senales_solo_marca_la_procesada_y_nadie_borra()
    {
        // Mata: dar INSERT al runtime (el Tenant TCE podría fabricarse señales), ampliar el UPDATE o dar DELETE.
        var normalizado = Normalizar(AnadeSenalesEIndicePendientesInbound.TablaSenales);

        normalizado.Should().Contain($"GRANT SELECT ON TABLE {Senales} TO cae_app_runtime;")
            .And.Contain($"GRANT UPDATE (\"ProcesadaEnUtc\") ON TABLE {Senales} TO cae_app_runtime;")
            .And.Contain($"CREATE TRIGGER \"TR_SenalesInbound_SoloSeProcesa\" BEFORE INSERT OR UPDATE ON {Senales}");
        Regex.Matches(normalizado, @"GRANT [^;]*INSERT").Should().BeEmpty();
        Regex.Matches(Normalizar(TodoElUp), @"GRANT [^;]*DELETE").Should().BeEmpty("ni la señal ni el índice se borran");
        Regex.Matches(Normalizar(TodoElUp), @"GRANT [^;]* TO cae_app_aprovisionamiento").Should().BeEmpty();
    }

    [Fact]
    public void El_runtime_indexa_y_solo_actualiza_el_estado_y_el_momento_de_salida()
    {
        // Mata: ampliar el UPDATE por columna (el Tenant TCE podría reescribir la procedencia de una entrada).
        Normalizar(AnadeSenalesEIndicePendientesInbound.TablaPendientes).Should()
            .Contain($"GRANT SELECT, INSERT ON TABLE {Pendientes} TO cae_app_runtime;")
            .And.Contain($"GRANT UPDATE (\"Estado\", \"ResueltoEnUtc\") ON TABLE {Pendientes} TO cae_app_runtime;")
            .And.Contain($"CREATE TRIGGER \"TR_PendientesValidacionInbound_SoloAvanza\" BEFORE INSERT OR UPDATE ON {Pendientes}");
    }

    [Fact]
    public void Los_disparadores_no_son_SECURITY_DEFINER_y_fijan_el_search_path()
    {
        foreach (var funcion in new[] { "senal_inbound_solo_se_procesa", "pendiente_validacion_inbound_solo_avanza" })
        {
            var inicio = TodoElUp.IndexOf($"FUNCTION public.{funcion}()", StringComparison.Ordinal);
            inicio.Should().BeGreaterThan(-1, funcion);
            var cuerpo = TodoElUp[inicio..TodoElUp.IndexOf("$$;", inicio, StringComparison.Ordinal)];
            cuerpo.Should().NotContain("SECURITY DEFINER").And.Contain("SET search_path TO 'pg_catalog', 'pg_temp'");
        }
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

        var normalizado = Normalizar(AnadeSenalesEIndicePendientesInbound.FuncionSenalar);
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
        var tabla = new AnadeSenalesEIndicePendientesInbound().UpOperations.OfType<CreateTableOperation>()
            .Single(t => t.Name == "SenalesInbound");

        tabla.Columns.Select(c => c.Name).Should().BeEquivalentTo(
            ["Id", "TenantId", "TenantOrigenId", "ContratoAccesoId", "Tipo", "ObjetoId", "CreadaEnUtc", "ProcesadaEnUtc"]);
        tabla.CheckConstraints.Should().Contain(c => c.Name == "CK_SenalesInbound_Tipo" && c.Sql == "\"Tipo\" IN ('DocumentoSubido')");
    }

    [Fact]
    public void El_indice_guarda_solo_metadatos_y_tiene_los_indices_de_sus_dos_lecturas()
    {
        // Mata: añadir archivo, nombre o documento de identidad (D-4), o perder un índice de lectura.
        var up = new AnadeSenalesEIndicePendientesInbound().UpOperations;
        var tabla = up.OfType<CreateTableOperation>().Single(t => t.Name == "PendientesValidacionInbound");

        tabla.Columns.Select(c => c.Name).Should().BeEquivalentTo(
            ["Id", "TenantId", "ContratoAccesoId", "TenantOrigenId", "DocumentoOrigenId", "TrabajadorOrigenId", "TipoDocumentoId",
             "FechaEmision", "FechaVencimiento", "IndexadoEnUtc", "Estado", "ResueltoEnUtc"]);

        const string filtro = "\"Estado\" = 'PendienteDeVeredicto'";
        var indices = up.OfType<CreateIndexOperation>().Where(i => i.Table == "PendientesValidacionInbound").ToList();
        indices.Should().ContainSingle(i => i.Name == "IX_PendientesValidacionInbound_UnaPendiente" && i.IsUnique && i.Filter == filtro
            && i.Columns.SequenceEqual(new[] { "TenantId", "ContratoAccesoId", "DocumentoOrigenId" }));
        indices.Should().ContainSingle(i => i.Name == "IX_PendientesValidacionInbound_Selector" && i.Filter == filtro
            && i.Columns.SequenceEqual(new[] { "TenantId", "ContratoAccesoId", "TrabajadorOrigenId", "TipoDocumentoId" }));
        indices.Should().ContainSingle(i => i.Name == "IX_PendientesValidacionInbound_Cola" && i.Filter == filtro
            && i.Columns.SequenceEqual(new[] { "TenantId", "IndexadoEnUtc", "Id" }));
    }

    [Fact]
    public void El_Down_se_niega_primero_si_hay_filas_y_ninguna_SQL_usa_gen_random_uuid_ni_el_GUC_suelto()
    {
        // Mata: un Down que borre señales o entradas del índice sin avisar, o un id que no sea v7.
        var down = new AnadeSenalesEIndicePendientesInbound().DownOperations;
        down.First().Should().BeOfType<SqlOperation>()
            .Which.Sql.Should().Be(AnadeSenalesEIndicePendientesInbound.NegarDownConDatos);
        AnadeSenalesEIndicePendientesInbound.NegarDownConDatos.Should()
            .Contain($"LOCK TABLE {Senales} IN SHARE ROW EXCLUSIVE MODE;")
            .And.Contain($"LOCK TABLE {Pendientes} IN SHARE ROW EXCLUSIVE MODE;");

        var todo = TodoElUp + AnadeSenalesEIndicePendientesInbound.QuitaFuncionYDisparadores;
        todo.Should().NotContain("gen_random_uuid").And.NotContain("current_setting(");
        AnadeSenalesEIndicePendientesInbound.QuitaFuncionYDisparadores.Should()
            .Contain("DROP FUNCTION public.app_inbound_senalar(text, uuid);");
    }
}
