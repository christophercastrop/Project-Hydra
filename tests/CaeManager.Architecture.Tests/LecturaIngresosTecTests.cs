using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using CaeManager.Application.Inbound.AccesoFisico.IngresosTec;
using CaeManager.Architecture.Tests.Soporte;
using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// La lectura entre Tenants de Mis ingresos (AF-15, <c>app_inbound_tec_ingresos(p_desde, p_hasta)</c>) sin base de datos: el
/// texto de la migración que una revisión podría romper sin ponerla en rojo en local, el DTO del puerto y quién lo pide. Qué
/// devuelve bajo <c>cae_app_runtime</c> (otro Tenant TEC no ve nada, sin contexto firmado 42501, subcontratas fuera, emparejado por contrato)
/// lo mide la suite de integración, solo en CI.
/// </summary>
public class LecturaIngresosTecTests
{
    private static readonly string[] Columnas =
    [
        "TenantTceId", "TenantTceNombre", "CentroId", "CentroNombre", "TrabajadorOrigenId", "EntradaUtc", "MedioEntrada",
        "SalidaUtc", "MedioSalida",
    ];

    private static string Up => new AnadeLecturaIngresosTec()
        .UpOperations.OfType<SqlOperation>().Should().ContainSingle().Subject.Sql;

    private static string Down => new AnadeLecturaIngresosTec()
        .DownOperations.OfType<SqlOperation>().Should().ContainSingle().Subject.Sql;

    private static string Cuerpo => CuerpoDe(Up, "CREATE FUNCTION public.app_inbound_tec_ingresos(p_desde date, p_hasta date)");

    private static string Normalizado => Regex.Replace(Cuerpo, @"\s+", " ");

    [Fact]
    public void Es_SECURITY_DEFINER_con_search_path_fijo_y_solo_la_ejecuta_el_runtime()
    {
        Cuerpo.Should().Contain("SECURITY DEFINER").And.Contain("SET search_path TO 'pg_catalog', 'pg_temp'");
        Up.Should().Contain("REVOKE ALL ON FUNCTION public.app_inbound_tec_ingresos(date, date) FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;")
            .And.Contain("GRANT EXECUTE ON FUNCTION public.app_inbound_tec_ingresos(date, date) TO cae_app_runtime;");
        Regex.Matches(Up, @"GRANT\s").Should().ContainSingle("ningún otro rol recibe nada");
        Regex.Matches(Up, @"CREATE\s").Should().ContainSingle("la migración solo crea la función: ni tablas ni políticas");
        Down.Should().Be("DROP FUNCTION IF EXISTS public.app_inbound_tec_ingresos(date, date);");
    }

    [Fact]
    public void Sin_propietario_que_evite_la_RLS_falla_cerrada_y_sin_contexto_firmado_lanza_42501_antes_de_leer()
    {
        var inicio = Cuerpo.IndexOf("BEGIN", StringComparison.Ordinal) + "BEGIN".Length;
        Cuerpo[inicio..].TrimStart().Should().StartWith("IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles");
        var guardia = Cuerpo.IndexOf("WHERE rolname = current_user AND (rolsuper OR rolbypassrls)", StringComparison.Ordinal);
        var contexto = Cuerpo.IndexOf("IF NOT COALESCE(public.app_ctx_valido(), false) OR public.app_ctx_tenant_id() IS NULL OR public.app_ctx_usuario_id() IS NULL THEN", StringComparison.Ordinal);
        var rango = Cuerpo.IndexOf("IF p_desde IS NULL OR p_hasta IS NULL OR p_hasta < p_desde THEN", StringComparison.Ordinal);
        var lectura = Cuerpo.IndexOf("RETURN QUERY", StringComparison.Ordinal);

        Cuerpo.Should().Contain("no evita la RLS").And.Contain("USING ERRCODE = '42501'");
        guardia.Should().BeGreaterThan(-1);
        contexto.Should().BeGreaterThan(guardia);
        rango.Should().BeGreaterThan(contexto, "un rango vacío no se confunde con «sin contexto»: primero el 42501");
        lectura.Should().BeGreaterThan(rango, "nada se lee antes de las comprobaciones");
    }

    [Fact]
    public void Solo_salen_entradas_cuyo_origen_es_el_Tenant_TEC_del_contexto_firmado_y_solo_por_su_contrato()
    {
        Cuerpo.Should().Contain("v_tec := public.app_ctx_tenant_id();")
            .And.Contain("WHERE c.\"TenantContratistaId\" = v_tec")
            .And.Contain("AND e.\"TenantOrigenId\" = v_tec")
            .And.Contain("AND e.\"Tipo\" = 'Entrada'")
            .And.Contain("JOIN public.\"ContratosAcceso\" c ON c.\"TenantId\" = e.\"TenantId\" AND c.\"Id\" = e.\"ContratoAccesoId\"")
            .And.NotContain("current_setting(");
        Regex.Matches(Cuerpo, "\"TenantOrigenId\" = v_tec").Should().ContainSingle(
            "X-9: el origen es el Tenant TEC directamente, sin ninguna vía para los Trabajadores de una subcontrata");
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
    public void El_rango_son_dias_peninsulares_de_la_entrada_ambos_incluidos()
    {
        Normalizado.Should().Contain("AND e.\"OcurridoEnUtc\" >= (p_desde::timestamp AT TIME ZONE 'Europe/Madrid')")
            .And.Contain("AND e.\"OcurridoEnUtc\" < ((p_hasta + 1)::timestamp AT TIME ZONE 'Europe/Madrid')");
    }

    [Fact]
    public void La_salida_es_la_primera_del_mismo_sujeto_Centro_y_contrato_sin_otra_entrada_del_contrato_entre_las_dos()
    {
        Normalizado.Should().Contain(
                "WHERE sa.\"TenantId\" = e.\"TenantId\" AND sa.\"CentroId\" = e.\"CentroId\" AND sa.\"ContratoAccesoId\" = e.\"ContratoAccesoId\" AND sa.\"TenantOrigenId\" = e.\"TenantOrigenId\" AND sa.\"TrabajadorOrigenId\" = e.\"TrabajadorOrigenId\" AND sa.\"Tipo\" <> 'Entrada' AND sa.\"OcurridoEnUtc\" >= e.\"OcurridoEnUtc\"",
                "X-9: la salida es del mismo contrato que la entrada, que ya pasa el gate D10 para el Tenant TEC")
            .And.Contain(
                "WHERE x.\"TenantId\" = e.\"TenantId\" AND x.\"CentroId\" = e.\"CentroId\" AND x.\"ContratoAccesoId\" = e.\"ContratoAccesoId\" AND x.\"TenantOrigenId\" = e.\"TenantOrigenId\" AND x.\"TrabajadorOrigenId\" = e.\"TrabajadorOrigenId\" AND x.\"Tipo\" = 'Entrada'",
                "X-9: solo una entrada del mismo contrato corta el emparejado")
            .And.Contain("AND x.\"OcurridoEnUtc\" > e.\"OcurridoEnUtc\" AND x.\"OcurridoEnUtc\" <= sa.\"OcurridoEnUtc\")")
            .And.Contain("ORDER BY sa.\"OcurridoEnUtc\", sa.\"Id\" LIMIT 1) s ON true");
        Regex.Matches(Normalizado, "\"ContratoAccesoId\" = e\\.\"ContratoAccesoId\"").Should().HaveCount(2,
            "la salida y las entradas intermedias; la entrada lo lleva por el JOIN con el contrato que pasa el gate D10");
        Regex.Matches(Normalizado, "FROM public\\.\"RegistrosAcceso\"").Should().HaveCount(3,
            "tres lecturas de la bitácora: la entrada, la salida y las intermedias, y las tres acotadas al contrato");
    }

    [Fact]
    public void Ninguna_columna_identifica_a_una_persona_del_Tenant_TCE_ni_da_el_veredicto()
    {
        var columnas = Regex.Match(Cuerpo, @"RETURNS TABLE\((?<columnas>[^)]*)\)").Groups["columnas"].Value;

        Regex.Matches(columnas, "\"(?<nombre>[A-Za-z]+)\"").Select(m => m.Groups["nombre"].Value).Should().Equal(Columnas);
        Cuerpo.Should().NotContainAny("Usuario", "Gestor", "Email", "Correo", "AspNetUsers", "Motivo", "Sujeto", "Documento",
            "RegistradoPor", "PuntoDeAcceso", "Veredicto", "ClaveIdempotencia", "RegistradoEn", "FechaDatosInstantanea", "CredencialId");
    }

    [Fact]
    public void El_DTO_del_puerto_tiene_las_mismas_columnas_y_ninguna_identidad_de_persona_del_Tenant_TCE()
    {
        typeof(IngresoTecFilaDto).GetProperties().Select(p => p.Name).Should().BeEquivalentTo(Columnas);
        typeof(IngresoTecDto).GetProperties().Should().NotContain(
            p => p.Name.Contains("Usuario") || p.Name.Contains("Gestor") || p.Name.Contains("Registrado") || p.Name.Contains("Punto")
                || p.Name.Contains("Veredicto") || p.Name.Contains("Dni") || p.Name.Contains("Documento") || p.Name.Contains("Cliente"),
            "P-4: el ingreso no dice quién del Tenant TCE lo registró ni con qué veredicto; el Tenant TCE se nombra como tal");
    }

    [Fact]
    public void Solo_la_implementacion_su_registro_y_la_consulta_de_ingresos_nombran_el_puerto()
    {
        string[] ensamblados = ["CaeManager.Application", "CaeManager.Web", "CaeManager.Infrastructure"];

        ensamblados
            .Select(ReflexionArquitecturaHelper.CargarAssembly)
            .SelectMany(a => ReflexionArquitecturaHelper.TiposQueNombranTipoEnIl(a, typeof(ILectorIngresosTec)))
            .Select(Exterior)
            .Where(t => t != typeof(ILectorIngresosTec))
            .Distinct()
            .Should().BeEquivalentTo(
                [
                    typeof(CaeManager.Infrastructure.Inbound.Autorizacion.LectorIngresosTecEnBase),
                    typeof(CaeManager.Infrastructure.DependencyInjection.InfrastructureServiceCollectionExtensions),
                    typeof(ObtenerIngresosTecQueryHandler),
                ],
                "los ingresos solo se leen por la consulta que exige ParticipanteTec y Administrador");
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
