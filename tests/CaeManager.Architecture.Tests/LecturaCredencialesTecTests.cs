using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using CaeManager.Application.Inbound.CredencialesAcceso;
using CaeManager.Application.Inbound.CredencialesAcceso.Queries.ObtenerCarnesTec;
using CaeManager.Architecture.Tests.Soporte;
using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// La lectura entre Tenants del carné del Trabajador (AF-04, <c>app_inbound_tec_credenciales()</c>) sin base de datos: el
/// texto de la migración que una revisión podría romper sin ponerla en rojo en local, el DTO del puerto y quién lo pide. Qué
/// devuelve bajo <c>cae_app_runtime</c> (otro Tenant TEC no ve nada, sin contexto firmado 42501, revocada no disponible) lo
/// mide la suite de integración, solo en CI.
/// </summary>
public class LecturaCredencialesTecTests
{
    private static readonly string[] Columnas =
    [
        "CredencialId", "TenantTceId", "TenantTceNombre", "TrabajadorOrigenId", "Disponible", "Serie", "CentroId",
        "CentroNombre", "VigenteHasta", "FechaDatosUtc",
    ];

    private static string Up => new AnadeLecturaCredencialesTec()
        .UpOperations.OfType<SqlOperation>().Should().ContainSingle().Subject.Sql;

    private static string Down => new AnadeLecturaCredencialesTec()
        .DownOperations.OfType<SqlOperation>().Should().ContainSingle().Subject.Sql;

    private static string Cuerpo => CuerpoDe(Up, "CREATE FUNCTION public.app_inbound_tec_credenciales()");

    [Fact]
    public void Es_SECURITY_DEFINER_con_search_path_fijo_y_solo_la_ejecuta_el_runtime()
    {
        Cuerpo.Should().Contain("SECURITY DEFINER").And.Contain("SET search_path TO 'pg_catalog', 'pg_temp'");
        Up.Should().Contain("REVOKE ALL ON FUNCTION public.app_inbound_tec_credenciales() FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;")
            .And.Contain("GRANT EXECUTE ON FUNCTION public.app_inbound_tec_credenciales() TO cae_app_runtime;");
        Regex.Matches(Up, @"GRANT\s").Should().ContainSingle("ningún otro rol recibe nada");
        Regex.Matches(Up, @"CREATE\s").Should().ContainSingle("la migración solo crea la función: ni tablas ni políticas");
        Down.Should().Be("DROP FUNCTION IF EXISTS public.app_inbound_tec_credenciales();");
    }

    [Fact]
    public void Sin_propietario_que_evite_la_RLS_falla_cerrada_y_sin_contexto_firmado_lanza_42501_antes_de_leer()
    {
        var inicio = Cuerpo.IndexOf("BEGIN", StringComparison.Ordinal) + "BEGIN".Length;
        Cuerpo[inicio..].TrimStart().Should().StartWith("IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles");
        var guardia = Cuerpo.IndexOf("WHERE rolname = current_user AND (rolsuper OR rolbypassrls)", StringComparison.Ordinal);
        var contexto = Cuerpo.IndexOf("IF NOT COALESCE(public.app_ctx_valido(), false) OR public.app_ctx_tenant_id() IS NULL OR public.app_ctx_usuario_id() IS NULL THEN", StringComparison.Ordinal);
        var lectura = Cuerpo.IndexOf("RETURN QUERY", StringComparison.Ordinal);

        Cuerpo.Should().Contain("no evita la RLS").And.Contain("USING ERRCODE = '42501'");
        guardia.Should().BeGreaterThan(-1);
        contexto.Should().BeGreaterThan(guardia);
        lectura.Should().BeGreaterThan(contexto, "nada se lee antes de las dos comprobaciones");
    }

    [Fact]
    public void Solo_salen_credenciales_cuyo_origen_es_el_Tenant_TEC_del_contexto_firmado_y_solo_por_su_contrato()
    {
        Cuerpo.Should().Contain("v_tec := public.app_ctx_tenant_id();")
            .And.Contain("WHERE cr.\"TenantOrigenId\" = v_tec")
            .And.Contain("AND NOT cr.\"EstaEliminado\"")
            .And.Contain("WHERE c.\"TenantContratistaId\" = v_tec")
            .And.Contain("JOIN public.\"ContratosAcceso\" c ON c.\"TenantId\" = v.\"TenantId\"")
            .And.Contain("AND e.\"TenantOrigenId\" = v_tec AND e.\"TrabajadorOrigenId\" = v.\"TrabajadorOrigenId\"")
            .And.NotContain("current_setting(");
    }

    [Fact]
    public void El_gate_D10_es_el_mismo_texto_que_el_de_los_requerimientos()
    {
        var p0a = CuerpoDe(
            new LecturaRequerimientosTecConInclusionesYEquivalencias().UpOperations.OfType<SqlOperation>().Single().Sql,
            "CREATE FUNCTION public.app_inbound_tec_requerimientos()");

        GateD10(Cuerpo).Should().Be(GateD10(p0a), "D10 es igual que en P0a: estado, cierre, baja, fechas y línea Inbound del Tenant TCE");
        Cuerpo.Should().Contain("v_hoy := (pg_catalog.now() AT TIME ZONE 'Europe/Madrid')::date;")
            .And.NotContain("CURRENT_DATE").And.NotContain("current_date");
    }

    [Fact]
    public void Ninguna_columna_identifica_a_una_persona_del_Tenant_TCE_ni_dice_por_que_no_esta_disponible()
    {
        var columnas = Regex.Match(Cuerpo, @"RETURNS TABLE\((?<columnas>[^)]*)\)").Groups["columnas"].Value;

        Regex.Matches(columnas, "\"(?<nombre>[A-Za-z]+)\"").Select(m => m.Groups["nombre"].Value).Should().Equal(Columnas);
        Cuerpo.Should().NotContainAny("Usuario", "Gestor", "Email", "Correo", "AspNetUsers", "Motivo", "Sujeto", "Documento",
            "EmitidaPor", "RevocadaPor", "RegeneradaPor", "RevocadaEn", "CaducadaEn", "\"Estado\"::text");
    }

    [Fact]
    public void Sin_disponibilidad_no_salen_ni_la_serie_ni_la_fecha_con_que_firmar()
    {
        var normalizado = Regex.Replace(Cuerpo, @"\s+", " ");

        normalizado.Should().Contain("(cr.\"Estado\" = 'Emitida') AS disponible")
            .And.Contain("CASE WHEN v.disponible THEN v.\"Serie\" END,")
            .And.Contain("CASE WHEN v.disponible AND NOT bool_or(c.\"FechaFin\" IS NULL) THEN max(c.\"FechaFin\") END,");
        Regex.Matches(Cuerpo, "v\\.\"Serie\"").Should().HaveCount(2, "la serie solo sale por el CASE (y el GROUP BY)");
    }

    [Fact]
    public void Elige_la_Emitida_y_si_no_la_ultima_y_solo_cuenta_evidencias_no_eliminadas()
    {
        var normalizado = Regex.Replace(Cuerpo, @"\s+", " ");

        normalizado.Should().Contain(
            "ORDER BY cr.\"TenantId\", cr.\"TrabajadorOrigenId\", (cr.\"Estado\" = 'Emitida') DESC, cr.\"EmitidaEnUtc\" DESC, cr.\"Id\"",
            "una credencial por Trabajador y Tenant TCE: la Emitida si la hay y si no la más reciente");
        normalizado.Should().Contain(
            "AND e.\"TenantOrigenId\" = v_tec AND e.\"TrabajadorOrigenId\" = v.\"TrabajadorOrigenId\" AND NOT e.\"EstaEliminado\")",
            "una evidencia eliminada no añade su Centro al carné firmado");
    }

    [Fact]
    public void El_DTO_del_puerto_tiene_las_mismas_columnas_y_ninguna_identidad_de_persona_del_Tenant_TCE()
    {
        typeof(CredencialTecDto).GetProperties().Select(p => p.Name).Should().BeEquivalentTo(Columnas);
        typeof(CarneTecDto).GetProperties().Should().NotContain(
            p => p.Name.Contains("Usuario") || p.Name.Contains("Gestor") || p.Name.Contains("Motivo") || p.Name.Contains("Dni") || p.Name.Contains("Documento"),
            "P-4: el carné no dice quién del Tenant TCE emitió o revocó ni por qué, ni lleva el documento de identidad");
    }

    [Fact]
    public void Solo_la_implementacion_su_registro_y_la_consulta_del_carne_nombran_el_puerto()
    {
        string[] ensamblados = ["CaeManager.Application", "CaeManager.Web", "CaeManager.Infrastructure"];

        ensamblados
            .Select(ReflexionArquitecturaHelper.CargarAssembly)
            .SelectMany(a => ReflexionArquitecturaHelper.TiposQueNombranTipoEnIl(a, typeof(ILectorCredencialesTec)))
            .Select(Exterior)
            .Where(t => t != typeof(ILectorCredencialesTec))
            .Distinct()
            .Should().BeEquivalentTo(
                [
                    typeof(CaeManager.Infrastructure.Inbound.Autorizacion.LectorCredencialesTecEnBase),
                    typeof(CaeManager.Infrastructure.DependencyInjection.InfrastructureServiceCollectionExtensions),
                    typeof(ObtenerCarnesTecQueryHandler),
                ],
                "el carné solo se lee por la consulta que exige ParticipanteTec y Administrador");
    }

    /// <summary>
    /// El color del carné (<c>app_inbound_tec_colores_carne()</c>) es la segunda lectura entre Tenants del carné: no repite
    /// el gate, se apoya en la primera, y no saca de la plantilla nada más que la clave del color.
    /// </summary>
    [Fact]
    public void El_color_del_carne_se_apoya_en_las_credenciales_en_vigor_y_solo_devuelve_la_clave()
    {
        var cuerpo = CuerpoDe(AnadeColorCarne.CreaFuncionColoresCarne, "CREATE FUNCTION public.app_inbound_tec_colores_carne()");

        cuerpo.Should().Contain("RETURNS TABLE(\"CredencialId\" uuid, \"Color\" text)", "ni el Tenant TCE, ni los campos, ni el texto libre")
            .And.Contain("LANGUAGE sql VOLATILE SECURITY DEFINER")
            .And.Contain("SET search_path TO 'pg_catalog', 'pg_temp'")
            .And.Contain("SELECT DISTINCT f.\"CredencialId\", p.\"Color\"::text")
            .And.Contain("FROM public.app_inbound_tec_credenciales() f")
            .And.Contain("JOIN public.\"PlantillasCredencial\" p ON p.\"TenantId\" = f.\"TenantTceId\" AND NOT p.\"EstaEliminado\"")
            .And.Contain("WHERE f.\"Disponible\";", "una credencial revocada no enseña su color");
        Regex.Matches(cuerpo, @"\bpublic\.").Should().HaveCount(3, "la propia función, las credenciales y la plantilla: ninguna otra tabla");
    }

    [Fact]
    public void La_migracion_del_color_solo_da_EXECUTE_al_runtime_y_su_Down_la_borra_antes_que_la_columna()
    {
        var migracion = new AnadeColorCarne();
        var up = string.Join('\n', migracion.UpOperations.OfType<SqlOperation>().Select(o => o.Sql));

        up.Should().Contain("REVOKE ALL ON FUNCTION public.app_inbound_tec_colores_carne() FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;")
            .And.Contain("GRANT EXECUTE ON FUNCTION public.app_inbound_tec_colores_carne() TO cae_app_runtime;")
            .And.Contain("GRANT UPDATE (\"Color\") ON TABLE public.\"PlantillasCredencial\" TO cae_app_runtime;")
            .And.Contain("p.oid = 'public.app_inbound_tec_credenciales()'::regprocedure", "el propietario es el de la función en la que se apoya");
        Regex.Matches(up, @"GRANT\s").Should().HaveCount(2, "la columna y la función, los dos al runtime");
        Regex.Matches(up, @"CREATE\s").Should().ContainSingle("no crea tablas ni políticas");

        migracion.DownOperations[0].Should().BeOfType<SqlOperation>()
            .Which.Sql.Should().Be("DROP FUNCTION IF EXISTS public.app_inbound_tec_colores_carne();", "la función lee la columna");
        migracion.DownOperations.OfType<DropColumnOperation>().Should().ContainSingle().Which.Name.Should().Be("Color");
    }

    private static string CuerpoDe(string sql, string cabecera)
    {
        var inicio = sql.IndexOf(cabecera, StringComparison.Ordinal);
        inicio.Should().BeGreaterThan(-1);
        return sql[inicio..sql.IndexOf("$$;", inicio, StringComparison.Ordinal)];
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

    private static Type Exterior(Type tipo)
    {
        while (tipo.DeclaringType is { } exterior && tipo.IsDefined(typeof(CompilerGeneratedAttribute), false))
            tipo = exterior;
        return tipo;
    }
}
