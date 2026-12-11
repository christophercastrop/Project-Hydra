using FluentAssertions;
using FluentAssertions.Execution;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

/// <summary>
/// Privilegios de las funciones Inbound (<c>app_inbound_*</c> y <c>app_operacion_inbound_amparada</c>) leídos del catálogo
/// de una base migrada. Dos pruebas con dos contratos distintos, a propósito:
/// <list type="bullet">
/// <item><see cref="Toda_funcion_Inbound_SECURITY_DEFINER_tiene_search_path_fijo_el_propietario_de_las_tablas_y_no_la_ejecuta_PUBLIC"/>
/// son invariantes sin lista: valen para cualquier función Inbound, también para la que añada mañana una migración, y no
/// hay que tocarlas al crear una.</item>
/// <item><see cref="Cada_funcion_Inbound_tiene_el_EXECUTE_efectivo_de_su_clase_para_cada_rol_de_la_aplicacion"/> es la
/// matriz de EXECUTE por rol: qué rol de la aplicación puede llamar a cada firma no se deduce del catálogo, se decide al
/// escribir la función, así que una firma nueva sin clasificar pone el test en rojo con el sitio exacto donde
/// clasificarla.</item>
/// </list>
/// Lo que cada función hace con lo que recibe lo prueban sus tests bajo runtime (<c>*BajoRuntimeTests</c>); aquí solo se mira
/// quién puede llamarla y con qué identidad corre.
/// </summary>
public class PrivilegiosFuncionesInboundTests : IAsyncLifetime
{
    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionUnica();

    public Task InitializeAsync() => BaseDatosPostgresDePruebas.MigrarAsync(_cadena);
    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    private const string SearchPathFijo = "search_path=pg_catalog, pg_temp";

    /// <summary>
    /// Toda función Inbound del esquema <c>public</c>, sin filtrar por <c>prosecdef</c>: una degradación a INVOKER, o una
    /// auxiliar nueva, también tiene que verse. La firma (<c>oidvectortypes</c>) distingue sobrecargas. El EXECUTE de PUBLIC
    /// sale de <c>aclexplode</c> sobre el ACL o, si es nulo, sobre el ACL por defecto de una función, que concede EXECUTE a
    /// PUBLIC: una función recién creada sin <c>REVOKE</c> lo tiene.
    /// </summary>
    private const string ConsultaFunciones = """
        SELECT p.proname || '(' || oidvectortypes(p.proargtypes) || ')',
               p.prosecdef, coalesce(array_to_string(p.proconfig, ';'), ''),
               p.proowner = (SELECT relowner FROM pg_class WHERE oid = 'public."ContratosAcceso"'::regclass),
               EXISTS (SELECT FROM aclexplode(coalesce(p.proacl, acldefault('f', p.proowner))) a
                       WHERE a.grantee = 0 AND a.privilege_type = 'EXECUTE'),
               has_function_privilege('cae_app_runtime', p.oid, 'EXECUTE'),
               has_function_privilege('cae_app_soporte', p.oid, 'EXECUTE'),
               has_function_privilege('cae_app_aprovisionamiento', p.oid, 'EXECUTE')
        FROM pg_proc p
        WHERE p.pronamespace = 'public'::regnamespace
          AND (starts_with(p.proname, 'app_inbound_') OR p.proname = 'app_operacion_inbound_amparada')
        """;

    private sealed record Funcion(
        string Firma, bool Definer, string Configuracion, bool PropietarioDeLasTablas, bool Publica,
        bool Runtime, bool Soporte, bool Aprovisionamiento);

    private static async Task<List<Funcion>> LeerFuncionesAsync(NpgsqlConnection conexion, NpgsqlTransaction? transaccion = null)
    {
        await using var comando = new NpgsqlCommand(ConsultaFunciones, conexion, transaccion);
        await using var lector = await comando.ExecuteReaderAsync();
        var funciones = new List<Funcion>();
        while (await lector.ReadAsync())
            funciones.Add(new(lector.GetString(0), lector.GetBoolean(1), lector.GetString(2), lector.GetBoolean(3),
                lector.GetBoolean(4), lector.GetBoolean(5), lector.GetBoolean(6), lector.GetBoolean(7)));
        return funciones;
    }

    /// <summary>Las funciones SECURITY DEFINER que incumplen alguno de los invariantes, con el motivo.</summary>
    private static IEnumerable<string> IncumplimientosDefiner(IEnumerable<Funcion> funciones) =>
        funciones.Where(f => f.Definer).SelectMany(f => new[]
        {
            f.Configuracion == SearchPathFijo ? null
                : $"{f.Firma}: search_path «{f.Configuracion}» en vez de «{SearchPathFijo}»; con public en el camino, un objeto homónimo la secuestraría",
            f.Publica ? $"{f.Firma}: la ejecuta PUBLIC; falta REVOKE ALL ON FUNCTION ... FROM PUBLIC" : null,
            f.PropietarioDeLasTablas ? null
                : $"{f.Firma}: su propietario no es el de las tablas; corre con otra identidad que la que las migraciones prevén",
        }).OfType<string>();

    /// <summary>
    /// Opción (b): invariantes sin catálogo. Una función SECURITY DEFINER corre con la identidad de su propietario, que
    /// salta la RLS de las tablas Inbound; por eso su <c>search_path</c> tiene que estar fijo y nadie fuera de los roles a
    /// los que se concede explícitamente puede llamarla.
    ///
    /// <para>
    /// Sensibilidad del detector, dentro de una transacción que se deshace: una función <c>app_inbound_*</c> SECURITY
    /// DEFINER creada sin <c>SET search_path</c> ni <c>REVOKE</c> (EXECUTE a PUBLIC por defecto) tiene que salir con los dos
    /// incumplimientos. Así el verde de la base real no puede venir de una consulta que no ve las funciones.
    /// </para>
    /// </summary>
    [Fact]
    public async Task Toda_funcion_Inbound_SECURITY_DEFINER_tiene_search_path_fijo_el_propietario_de_las_tablas_y_no_la_ejecuta_PUBLIC()
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();

        var funciones = await LeerFuncionesAsync(conexion);
        funciones.Should().Contain(f => f.Definer, "control positivo: la consulta ve las funciones SECURITY DEFINER de Inbound");
        funciones.Should().Contain(f => !f.Definer, "control positivo: la consulta ve también las auxiliares SECURITY INVOKER");
        IncumplimientosDefiner(funciones).Should().BeEmpty();

        await using var transaccion = await conexion.BeginTransactionAsync();
        await using (var crear = new NpgsqlCommand("""
            CREATE FUNCTION public.app_inbound_sonda_del_detector() RETURNS integer
                LANGUAGE sql SECURITY DEFINER AS 'SELECT 1'
            """, conexion, transaccion))
            await crear.ExecuteNonQueryAsync();

        var conSonda = await LeerFuncionesAsync(conexion, transaccion);
        IncumplimientosDefiner(conSonda).Where(i => i.StartsWith("app_inbound_sonda_del_detector()", StringComparison.Ordinal))
            .Should().HaveCount(2, "el detector tiene que ver el search_path suelto y el EXECUTE de PUBLIC de una función nueva");
        await transaccion.RollbackAsync();
    }

    private enum Acceso
    {
        /// <summary>SECURITY INVOKER; solo la llaman otras funciones Inbound, ningún rol de la aplicación.</summary>
        Auxiliar,
        /// <summary>SECURITY DEFINER sin EXECUTE para ningún rol de la aplicación (la llama otra función o un trigger).</summary>
        SoloPropietario,
        /// <summary>SECURITY DEFINER con EXECUTE solo para <c>cae_app_runtime</c>.</summary>
        Ordinario,
        /// <summary>SECURITY DEFINER con EXECUTE para <c>cae_app_runtime</c> y <c>cae_app_soporte</c>.</summary>
        OrdinarioYSoporte,
    }

    /// <summary>
    /// Matriz de EXECUTE por rol (opción a). Una migración que crea, renombra o cambia la firma de una función Inbound
    /// añade, cambia o retira su línea aquí en el mismo commit: la clase es la decisión de quién puede llamarla.
    /// </summary>
    private static readonly Dictionary<string, Acceso> Matriz = new()
    {
        ["app_inbound_autorizacion_del_contrato(uuid)"] = Acceso.Ordinario,
        ["app_inbound_documentos_autorizados(uuid)"] = Acceso.Ordinario,
        ["app_inbound_archivo_autorizado(uuid, uuid)"] = Acceso.Ordinario,
        ["app_inbound_bloquear_fechas_documento(uuid, uuid, text)"] = Acceso.Ordinario,
        ["app_inbound_tec_contratos_vinculados()"] = Acceso.Ordinario,
        ["app_inbound_tec_decidir_contrato(uuid, boolean)"] = Acceso.Ordinario,
        ["app_inbound_tec_requerimientos()"] = Acceso.Ordinario,
        ["app_inbound_tec_veredictos()"] = Acceso.Ordinario,
        ["app_inbound_tec_credenciales()"] = Acceso.Ordinario,
        ["app_inbound_tec_ingresos(date, date)"] = Acceso.Ordinario,
        ["app_inbound_empresa_por_cif(text)"] = Acceso.Ordinario,
        ["app_inbound_vincular_contrato_por_cif(uuid, uuid)"] = Acceso.Ordinario,
        ["app_inbound_tenant_tec_elegible_para_contrato(uuid)"] = Acceso.Ordinario,
        ["app_inbound_senalar(text, uuid)"] = Acceso.Ordinario,
        ["app_inbound_tec_participacion_vigente()"] = Acceso.Ordinario,
        ["app_inbound_tce_decidir_asignacion(uuid, uuid, boolean, boolean)"] = Acceso.Ordinario,
        ["app_inbound_tce_asignaciones_confirmadas(uuid, uuid, uuid)"] = Acceso.Ordinario,
        ["app_inbound_tce_asignaciones_del_contrato(uuid)"] = Acceso.Ordinario,
        ["app_inbound_tce_asignaciones_del_contrato_v2(uuid, uuid)"] = Acceso.Ordinario,
        ["app_inbound_reservar_lectura(text, uuid, uuid)"] = Acceso.Ordinario,
        ["app_inbound_tec_informacion_centro()"] = Acceso.Ordinario,
        ["app_inbound_tec_archivo_informacion_centro(uuid)"] = Acceso.Ordinario,
        ["app_inbound_tec_acusar_informacion_centro(uuid, text, text)"] = Acceso.Ordinario,
        ["app_operacion_inbound_amparada(uuid)"] = Acceso.OrdinarioYSoporte,
        ["app_inbound_tce_tenants_tec_con_lectura()"] = Acceso.SoloPropietario,
        ["app_inbound_tec_cupo_contrato(uuid)"] = Acceso.SoloPropietario,
        ["app_inbound_perfiles_del_contrato(uuid)"] = Acceso.SoloPropietario,
        ["app_inbound_autorizacion_aplicable(uuid, uuid, date)"] = Acceso.Auxiliar,
        ["app_inbound_documentos_del_alcance(uuid, uuid, boolean)"] = Acceso.Auxiliar,
        ["app_inbound_documentos_del_contrato(uuid, uuid, uuid, uuid)"] = Acceso.Auxiliar,
        ["app_inbound_lectura_del_contrato(uuid, uuid, date)"] = Acceso.Auxiliar,
        ["app_inbound_nuevo_id()"] = Acceso.Auxiliar,
        ["app_inbound_tenant_contratista_del_contrato(uuid, uuid, date)"] = Acceso.Auxiliar,
        ["app_inbound_tenant_tec_elegible(uuid, uuid)"] = Acceso.Auxiliar,
        ["app_inbound_trabajadores_con_perfil_del_contrato(uuid, uuid, uuid, uuid)"] = Acceso.Auxiliar,
        ["app_inbound_trabajadores_del_contrato(uuid, uuid, uuid, uuid)"] = Acceso.Auxiliar,
    };

    /// <summary>
    /// EXECUTE efectivo (<c>has_function_privilege</c>, que sigue la pertenencia a roles y el EXECUTE de PUBLIC), no el
    /// ACL escrito: un <c>GRANT</c> a un rol del que <c>cae_app_runtime</c> sea miembro cuenta igual que uno directo.
    /// <c>cae_app_aprovisionamiento</c> no llama a ninguna función Inbound.
    /// </summary>
    [Fact]
    public async Task Cada_funcion_Inbound_tiene_el_EXECUTE_efectivo_de_su_clase_para_cada_rol_de_la_aplicacion()
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        var funciones = await LeerFuncionesAsync(conexion);

        var sinClasificar = funciones.Select(f => f.Firma).Except(Matriz.Keys).Order(StringComparer.Ordinal).ToList();
        sinClasificar.Should().BeEmpty(
            "toda función Inbound nueva se clasifica en {0}.{1} (Auxiliar, SoloPropietario, Ordinario u OrdinarioYSoporte) " +
            "en el mismo commit que la migración que la crea; la firma es la de oidvectortypes, con los tipos separados por «, »",
            nameof(PrivilegiosFuncionesInboundTests), nameof(Matriz));
        Matriz.Keys.Except(funciones.Select(f => f.Firma)).Should().BeEmpty(
            "una firma de {0}.{1} que ya no existe en la base se retira en el commit de la migración que la borra o la cambia",
            nameof(PrivilegiosFuncionesInboundTests), nameof(Matriz));

        foreach (var f in funciones.Where(f => Matriz.ContainsKey(f.Firma)))
        {
            var acceso = Matriz[f.Firma];
            using var comprobaciones = new AssertionScope($"{f.Firma} ({acceso})");
            f.Definer.Should().Be(acceso != Acceso.Auxiliar, "SECURITY DEFINER");
            f.Configuracion.Should().Be(SearchPathFijo, "search_path fijo también en las auxiliares, que corren dentro de una DEFINER");
            f.Publica.Should().BeFalse("PUBLIC");
            f.Runtime.Should().Be(acceso is Acceso.Ordinario or Acceso.OrdinarioYSoporte, "cae_app_runtime");
            f.Soporte.Should().Be(acceso == Acceso.OrdinarioYSoporte, "cae_app_soporte");
            f.Aprovisionamiento.Should().BeFalse("cae_app_aprovisionamiento");
        }
    }
}
