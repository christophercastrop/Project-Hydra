using System.Text.RegularExpressions;
using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// El cotejo de CIF del alta de una Empresa contratista (B-07, Q-2, cruce X-5, <c>app_inbound_empresa_por_cif(p_cif)</c>)
/// sin base de datos: el texto de la migración que una revisión podría romper sin ponerla en rojo en local. Qué devuelve
/// bajo <c>cae_app_runtime</c> (los dos campos o nada, la traza por Tenant y el límite) lo mide la suite de integración,
/// solo en CI (<c>EmpresaPorCifBajoRuntimeTests</c>).
/// </summary>
public class CotejoCifInboundTests
{
    private static string Up => string.Join("\n", new AnadeCotejoCifInbound().UpOperations.OfType<SqlOperation>().Select(o => o.Sql));

    private static string Cuerpo
    {
        get
        {
            var inicio = Up.IndexOf("CREATE FUNCTION public.app_inbound_empresa_por_cif(p_cif text)", StringComparison.Ordinal);
            inicio.Should().BeGreaterThan(-1);
            return Up[inicio..Up.IndexOf("$$;", inicio, StringComparison.Ordinal)];
        }
    }

    [Fact]
    public void Devuelve_solo_razon_social_y_CIF()
    {
        var columnas = Regex.Match(Cuerpo, @"RETURNS TABLE\((?<columnas>[^)]*)\)").Groups["columnas"].Value;

        Regex.Matches(columnas, "\"(?<nombre>[A-Za-z]+)\"").Select(m => m.Groups["nombre"].Value)
            .Should().Equal(["RazonSocial", "Cif"], "decisión de Chris del 2026-12-02: el domicilio fiscal entra cuando Empresa tenga una columna fiable");
        Cuerpo.Should().NotContainAny(
            ["Contacto", "Correo", "Telefono", "Tecnico", "Mutua", "OrganizacionSpa", "Trabajador", "Documento", "Firmante", "Notas",
             "Domicilio", "Direccion"],
            "Q-2: nunca domicilio, contactos, Trabajadores ni documentos del Tenant TEC");
        Cuerpo.Should().Contain("RETURN QUERY SELECT v_razon_social, p_cif;");
    }

    [Fact]
    public void Es_SECURITY_DEFINER_con_search_path_fijo_y_solo_la_ejecuta_el_runtime()
    {
        Cuerpo.Should().Contain("SECURITY DEFINER").And.Contain("SET search_path TO 'pg_catalog', 'pg_temp'");
        Up.Should().Contain("REVOKE ALL ON FUNCTION public.app_inbound_empresa_por_cif(text) FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;")
            .And.Contain("GRANT EXECUTE ON FUNCTION public.app_inbound_empresa_por_cif(text) TO cae_app_runtime;")
            .And.Contain("REVOKE ALL ON TABLE public.\"ConsultasCifInbound\" FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;")
            .And.Contain("GRANT SELECT ON TABLE public.\"ConsultasCifInbound\" TO cae_app_runtime;");
        Regex.Matches(Up, @"GRANT\s").Should().HaveCount(2, "el runtime solo ejecuta la función y lee la traza; nadie más recibe nada");
    }

    [Fact]
    public void Comprueba_rol_contexto_linea_Inbound_y_CIF_antes_del_limite_y_el_limite_antes_de_buscar()
    {
        int En(string texto)
        {
            var posicion = Cuerpo.IndexOf(texto, StringComparison.Ordinal);
            posicion.Should().BeGreaterThan(-1, $"falta «{texto}»");
            return posicion;
        }

        var guardia = En("WHERE rolname = current_user AND (rolsuper OR rolbypassrls)");
        var contexto = En("IF NOT COALESCE(public.app_ctx_valido(), false) OR public.app_ctx_tenant_id() IS NULL OR public.app_ctx_usuario_id() IS NULL THEN");
        var linea = En("pc.\"TenantId\" = v_tce AND pc.\"Linea\" = 'Inbound'");
        var cif = En("IF p_cif IS NULL OR p_cif !~");
        var aislamiento = En("IF pg_catalog.current_setting('transaction_isolation') <> 'read committed' THEN");
        var candadoUsuario = En("'app_inbound_empresa_por_cif:usuario:' || v_usuario::text");
        var candadoTenant = En("'app_inbound_empresa_por_cif:tenant:' || v_tce::text");
        var limite = En("USING ERRCODE = '54000'");
        var busqueda = En("FROM public.\"CifsPropietarioTenant\" c");
        var empresaPropia = En("FROM public.\"Empresas\" e");

        contexto.Should().BeGreaterThan(guardia);
        linea.Should().BeGreaterThan(contexto);
        cif.Should().BeGreaterThan(linea);
        aislamiento.Should().BeGreaterThan(cif);
        candadoUsuario.Should().BeGreaterThan(aislamiento, "los candados solo garantizan el límite en READ COMMITTED");
        candadoTenant.Should().BeGreaterThan(candadoUsuario, "siempre el del Usuario antes que el del Tenant: sin ciclo entre cotejos");
        limite.Should().BeGreaterThan(candadoTenant, "el recuento se hace con los dos candados tomados: dos cotejos a la vez no pasan los dos");
        busqueda.Should().BeGreaterThan(limite, "un cotejo rechazado no llega a buscar el CIF");
        empresaPropia.Should().BeGreaterThan(busqueda);
        Regex.Matches(Cuerpo, @"pg_advisory_xact_lock\(").Should().HaveCount(2);
        // El Tenant y el Usuario salen del contexto firmado, nunca de un GUC suelto; el único current_setting es el de la
        // guarda de READ COMMITTED.
        Cuerpo.Should().Contain("v_tce := public.app_ctx_tenant_id();").And.NotContain("current_setting('app.");
        Regex.Matches(Cuerpo, @"current_setting\(").Should().ContainSingle()
            .Which.Index.Should().Be(aislamiento + "IF pg_catalog.".Length);
        Regex.Replace(Cuerpo, @"\s+", " ").Should().Contain(
            "pc.\"TenantId\" = v_tce AND pc.\"Linea\" = 'Inbound' AND pc.\"Estado\" = 'Vigente' AND NOT pc.\"EstaEliminado\" " +
            "AND pc.\"VigenteDesdeUtc\" <= pg_catalog.clock_timestamp()",
            "la línea Inbound tiene que estar vigente hoy: ni finalizada, ni eliminada, ni con la vigencia aún sin empezar");
    }

    [Fact]
    public void Los_Ids_de_la_traza_son_UUID_v7()
    {
        Cuerpo.Should().NotContain("gen_random_uuid", "P1-M3: un Id de entidad es UUID v7");
        Regex.Matches(Cuerpo, @"public\.app_inbound_nuevo_id\(\)").Should().HaveCount(2, "una por cada fila de traza");
    }

    [Fact]
    public void El_CIF_sale_de_CifsPropietarioTenant_y_solo_cuenta_un_Tenant_TEC_activo_con_una_sola_Empresa_propia()
    {
        var normalizado = Regex.Replace(Cuerpo, @"\s+", " ");

        normalizado.Should().Contain("FROM public.\"CifsPropietarioTenant\" c JOIN public.\"Tenants\" t ON t.\"Id\" = c.\"TenantId\" WHERE c.\"Cif\" = p_cif")
            .And.Contain("t.\"EsParticipanteTec\" AND t.\"Estado\" = 'Activo' AND t.\"EstadoComercial\" <> 'Suspendida' " +
                         "AND NOT t.\"EsPlataforma\" AND t.\"Id\" <> v_tce")
            .And.Contain("WHERE e.\"TenantId\" = v_tec AND e.\"EsPropia\" AND NOT e.\"EstaEliminado\";")
            .And.Contain("v_encontrado := NOT v_persona_fisica AND v_tec IS NOT NULL AND v_propias = 1;")
            .And.Contain("v_persona_fisica := p_cif !~ '^[ABCDEFGHJNPQRSUVW]';",
                "decisión de Chris del 2026-12-02: todo lo que no es un NIF de persona jurídica (DNI o NIE) falla cerrado");
        Regex.Matches(Cuerpo, "\"Cif\"").Select(m => Cuerpo[Math.Max(0, m.Index - 2)..m.Index])
            .Should().NotContain("e.", "decisión de Chris del 2026-12-02: Empresas.\"Cif\" lo reescribe el propio Tenant TEC y no acredita nada");
        Cuerpo.Should().NotContain("translate(").And.NotContain("regexp_replace(",
            "CifsPropietarioTenant ya está normalizado: no se reduce ningún CIF de Empresa");
    }

    [Fact]
    public void Los_limites_son_los_decididos_y_el_del_Usuario_suma_entre_Tenants()
    {
        AnadeCotejoCifInbound.LimiteCotejosPorUsuarioHora.Should().Be(30, "decisión de Chris del 2026-12-02");
        AnadeCotejoCifInbound.LimiteCotejosPorTenantDia.Should().Be(200, "decisión de Chris del 2026-12-02");
        var normalizado = Regex.Replace(Cuerpo, @"\s+", " ");
        normalizado.Should()
            .Contain("WHERE q.\"Papel\" = 'Consultante' AND q.\"UsuarioConsultanteId\" = v_usuario " +
                     $"AND q.\"OcurridoEnUtc\" > v_ahora - interval '1 hour') >= {AnadeCotejoCifInbound.LimiteCotejosPorUsuarioHora}",
                "el recuento por Usuario no filtra por Tenant: suma entre todos los Tenants TCE que opera")
            .And.Contain("WHERE q.\"TenantId\" = v_tce AND q.\"Papel\" = 'Consultante' " +
                         $"AND q.\"OcurridoEnUtc\" > v_ahora - interval '24 hours') >= {AnadeCotejoCifInbound.LimiteCotejosPorTenantDia}");
    }
}
