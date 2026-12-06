using System.Text.RegularExpressions;
using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// El vínculo del contrato de acceso con el Tenant TEC por CIF (DN-1 (b), decisión de Chris del 2026-12-05,
/// <c>app_inbound_vincular_contrato_por_cif</c>) sin base de datos: el texto de la migración que una revisión podría romper
/// sin ponerla en rojo en local. Qué hace bajo <c>cae_app_runtime</c> lo mide la integración, solo en CI
/// (<c>VinculoContratoPorCifBajoRuntimeTests</c>).
/// </summary>
public class VinculoContratoPorCifInboundTests
{
    private static string Up => string.Join("\n", new AnadeVinculoContratoPorCifInbound().UpOperations.OfType<SqlOperation>().Select(o => o.Sql));

    private static string Cuerpo
    {
        get
        {
            var inicio = Up.IndexOf("CREATE FUNCTION public.app_inbound_vincular_contrato_por_cif(p_contrato uuid, p_version uuid)", StringComparison.Ordinal);
            inicio.Should().BeGreaterThan(-1);
            return Up[inicio..Up.IndexOf("$$;", inicio, StringComparison.Ordinal)];
        }
    }

    private static string Normalizado => Regex.Replace(Cuerpo, @"\s+", " ");

    [Fact]
    public void Es_SECURITY_DEFINER_con_search_path_fijo_y_solo_la_ejecuta_el_runtime()
    {
        Cuerpo.Should().Contain("SECURITY DEFINER").And.Contain("SET search_path TO 'pg_catalog', 'pg_temp'");
        Up.Should().Contain("REVOKE ALL ON FUNCTION public.app_inbound_vincular_contrato_por_cif(uuid, uuid) FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;")
            .And.Contain("GRANT EXECUTE ON FUNCTION public.app_inbound_vincular_contrato_por_cif(uuid, uuid) TO cae_app_runtime;");
        Regex.Matches(Up, @"GRANT\s").Should().HaveCount(2,
            "el runtime solo ejecuta el vínculo y el predicado del atajo; ni tablas, ni políticas, ni la regla auxiliar");
        Up.Should().NotContain("CREATE POLICY").And.NotContain("ALTER TABLE");
    }

    [Fact]
    public void La_regla_de_elegibilidad_es_auxiliar_y_nadie_salvo_el_propietario_la_ejecuta()
    {
        var regla = Funcion("CREATE FUNCTION public.app_inbound_tenant_tec_elegible(p_tec uuid, p_tce uuid)");

        regla.Should().NotContain("SECURITY DEFINER", "corre como la función pública ya elevada que la llama")
            .And.Contain("SET search_path TO 'pg_catalog', 'pg_temp'");
        Regex.Replace(regla, @"\s+", " ").Should()
            .Contain("t.\"Id\" = p_tec AND t.\"Id\" <> p_tce")
            .And.Contain("AND t.\"EsParticipanteTec\" AND t.\"Estado\" = 'Activo' AND t.\"EstadoComercial\" <> 'Suspendida' AND NOT t.\"EsPlataforma\"")
            .And.Contain("WHERE e.\"TenantId\" = p_tec AND e.\"EsPropia\" AND NOT e.\"EstaEliminado\") = 1;");
        Up.Should().Contain("REVOKE ALL ON FUNCTION public.app_inbound_tenant_tec_elegible(uuid, uuid) FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;")
            .And.NotContain("GRANT EXECUTE ON FUNCTION public.app_inbound_tenant_tec_elegible(uuid, uuid)");
    }

    [Fact]
    public void El_predicado_del_atajo_lee_solo_contratos_del_Tenant_del_contexto_aplica_la_regla_comun_y_devuelve_solo_un_booleano()
    {
        var predicado = Funcion("CREATE FUNCTION public.app_inbound_tenant_tec_elegible_para_contrato(p_referencia uuid)");
        var normalizado = Regex.Replace(predicado, @"\s+", " ");

        predicado.Should().Contain("RETURNS boolean").And.Contain("SECURITY DEFINER")
            .And.Contain("SET search_path TO 'pg_catalog', 'pg_temp'")
            .And.Contain("no evita la RLS").And.Contain("USING ERRCODE = '42501'");
        normalizado.Should()
            .Contain("v_tce := public.app_ctx_tenant_id();")
            .And.Contain("pc.\"TenantId\" = v_tce AND pc.\"Linea\" = 'Inbound'")
            .And.Contain("WHERE c.\"Id\" = p_referencia AND c.\"TenantId\" = v_tce AND NOT c.\"EstaEliminado\";")
            .And.Contain("RETURN v_tec IS NOT NULL AND public.app_inbound_tenant_tec_elegible(v_tec, v_tce);");
        Regex.Matches(predicado, @"RETURN\s").Should().ContainSingle("el Guid del Tenant TEC no sale: solo el booleano");
        predicado.Should().NotContain("CifsPropietarioTenant", "maqueta de Vincular, n.º 3: el atajo no busca por CIF")
            .And.NotContain("ConsultasCifInbound", "ni cuenta para los límites ni deja traza")
            .And.NotContain("pg_advisory_xact_lock");
        Up.Should().Contain("REVOKE ALL ON FUNCTION public.app_inbound_tenant_tec_elegible_para_contrato(uuid) FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;")
            .And.Contain("GRANT EXECUTE ON FUNCTION public.app_inbound_tenant_tec_elegible_para_contrato(uuid) TO cae_app_runtime;");
    }

    [Fact]
    public void El_Down_quita_las_tres_funciones()
    {
        var down = string.Join("\n", new AnadeVinculoContratoPorCifInbound().DownOperations.OfType<SqlOperation>().Select(o => o.Sql));

        down.Should().Contain("DROP FUNCTION IF EXISTS public.app_inbound_tenant_tec_elegible_para_contrato(uuid);")
            .And.Contain("DROP FUNCTION IF EXISTS public.app_inbound_vincular_contrato_por_cif(uuid, uuid);")
            .And.Contain("DROP FUNCTION IF EXISTS public.app_inbound_tenant_tec_elegible(uuid, uuid);");
    }

    private static string Funcion(string cabecera)
    {
        var inicio = Up.IndexOf(cabecera, StringComparison.Ordinal);
        inicio.Should().BeGreaterThan(-1, $"falta «{cabecera}»");
        return Up[inicio..Up.IndexOf("$$;", inicio, StringComparison.Ordinal)];
    }

    [Fact]
    public void Devuelve_solo_uno_de_cuatro_textos_y_nunca_el_Tenant_TEC()
    {
        Cuerpo.Should().Contain("RETURNS text");
        Regex.Matches(Cuerpo, @"RETURN\s+(?<valor>[^;]+);").Select(m => m.Groups["valor"].Value.Trim()).Distinct()
            .Should().BeEquivalentTo(["'SinCoincidencia'", "'YaVinculado'", "'ConflictoVersion'", "'Vinculado'"],
                "DN-1 (b): el identificador del Tenant TEC no llega a la aplicación");
        Cuerpo.Should().NotContain("RETURN QUERY").And.NotContain("RETURN v_");
    }

    [Fact]
    public void El_CIF_sale_de_la_Empresa_contratista_del_contrato_del_Tenant_del_contexto()
    {
        Cuerpo.Should().NotContain("p_cif", "el CIF nunca llega por parámetro");
        Normalizado.Should()
            .Contain("v_tce := public.app_ctx_tenant_id();")
            .And.Contain("FROM public.\"ContratosAcceso\" c WHERE c.\"Id\" = p_contrato AND c.\"TenantId\" = v_tce AND NOT c.\"EstaEliminado\" FOR UPDATE;")
            .And.Contain("FROM public.\"Empresas\" e WHERE e.\"Id\" = v_empresa AND e.\"TenantId\" = v_tce AND NOT e.\"EstaEliminado\";")
            .And.Contain("WHERE c.\"Cif\" = v_cif;")
            .And.Contain("v_encontrado := NOT v_persona_fisica AND v_tec IS NOT NULL AND public.app_inbound_tenant_tec_elegible(v_tec, v_tce);");
        Cuerpo.Should().NotContain("EsPlataforma", "la elegibilidad del Tenant TEC vive una sola vez, en app_inbound_tenant_tec_elegible");
        Cuerpo.Should().NotContain("current_setting('app.");
    }

    [Fact]
    public void Comparte_candados_y_limites_con_el_cotejo_y_los_cuenta_antes_de_buscar_y_escribir()
    {
        int En(string texto)
        {
            var posicion = Cuerpo.IndexOf(texto, StringComparison.Ordinal);
            posicion.Should().BeGreaterThan(-1, $"falta «{texto}»");
            return posicion;
        }

        var contexto = En("IF NOT COALESCE(public.app_ctx_valido(), false)");
        var linea = En("pc.\"TenantId\" = v_tce AND pc.\"Linea\" = 'Inbound'");
        var contrato = En("FROM public.\"ContratosAcceso\" c");
        var yaVinculado = En("RETURN 'YaVinculado';");
        var version = En("RETURN 'ConflictoVersion';");
        var candadoUsuario = En("'app_inbound_empresa_por_cif:usuario:' || v_usuario::text");
        var candadoTenant = En("'app_inbound_empresa_por_cif:tenant:' || v_tce::text");
        var limite = En("USING ERRCODE = '54000'");
        var busqueda = En("FROM public.\"CifsPropietarioTenant\" c");
        var traza = En("'Consultante', v_encontrado, v_ahora");
        var escritura = En("UPDATE public.\"ContratosAcceso\" c");

        linea.Should().BeGreaterThan(contexto);
        contrato.Should().BeGreaterThan(linea);
        yaVinculado.Should().BeGreaterThan(contrato);
        version.Should().BeGreaterThan(yaVinculado);
        candadoUsuario.Should().BeGreaterThan(version);
        candadoTenant.Should().BeGreaterThan(candadoUsuario, "el mismo orden que el cotejo: sin ciclo entre los dos");
        limite.Should().BeGreaterThan(candadoTenant);
        busqueda.Should().BeGreaterThan(limite);
        traza.Should().BeGreaterThan(busqueda);
        escritura.Should().BeGreaterThan(traza, "solo se vincula tras dejar la traza");
        Normalizado.Should()
            .Contain($"interval '1 hour') >= {AnadeCotejoCifInbound.LimiteCotejosPorUsuarioHora}")
            .And.Contain($"interval '24 hours') >= {AnadeCotejoCifInbound.LimiteCotejosPorTenantDia}")
            .And.Contain("SET \"TenantContratistaId\" = v_tec, \"Version\" = public.app_inbound_nuevo_id() " +
                         "WHERE c.\"Id\" = p_contrato AND c.\"TenantId\" = v_tce AND c.\"TenantContratistaId\" IS NULL AND c.\"Version\" = p_version;");
        Cuerpo.Should().NotContain("gen_random_uuid", "P1-M3: los Ids son UUID v7");
    }
}
