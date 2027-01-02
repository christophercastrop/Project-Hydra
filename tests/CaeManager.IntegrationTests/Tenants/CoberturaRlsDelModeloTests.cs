using CaeManager.Application.Plataforma;
using CaeManager.Domain.Common;
using CaeManager.Domain.Plataforma;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Tenants;

/// <summary>
/// <b>Matriz de clasificación de seguridad de las tablas.</b> No "toda tabla
/// tiene RLS", que sería falso, ni "toda tabla con <c>TenantId</c> tiene RLS",
/// que era cierto hasta F2b-4 y dejó de bastar en cuanto apareció una segunda
/// clase de aislamiento.
///
/// El origen del problema no ha cambiado: el filtro global de EF Core se aplica
/// <b>por reflexión</b> sobre todo lo que hereda de <see cref="EntidadConTenant"/>,
/// mientras que las políticas de RLS se crean desde <b>listas escritas a mano</b>
/// en las migraciones. Añadir una entidad y olvidar su migración deja la primera
/// línea de defensa puesta y la segunda ausente: no falla nada, no se ve en
/// ninguna revisión, y solo se nota el día en que la primera falla — que es
/// exactamente el día para el que existe la segunda.
///
/// Lo que cambia es que ahora hay <b>tres categorías</b>, y cada una tiene una
/// forma distinta y deliberada:
///
/// <list type="table">
/// <item>
/// <term>Tabla tenantizada</term>
/// <description>
/// Lleva <c>TenantId</c> → RLS + <b>FORCE</b> + política <c>aislamiento_tenant</c>,
/// y ninguna otra política. FORCE incluido porque nadie, ni el propietario,
/// tiene por qué ver filas de varios tenants a la vez.
/// </description>
/// </item>
/// <item>
/// <term>Catálogo global protegido</term>
/// <description>
/// Sin <c>TenantId</c> — la fila enlaza dos tenants — → RLS + <b>sin FORCE, a
/// propósito</b> + política <c>posicion_en_la_asignacion</c>. Sin FORCE porque
/// hay un camino sistémico legítimo (el seeder de backfill, vía
/// <c>FabricaContextoDeBootstrap</c>) que opera como propietario y necesita el
/// grafo completo. El job de expiración no es uno de ellos: conecta como
/// <c>cae_app_runtime</c> y recorre los Tenants propietarios uno a uno. La protección frente a una
/// sesión de usuario la da que los roles restringidos no son propietarios, y
/// eso se comprueba <b>por rol</b> en <c>RlsCatalogosDeAsignacionTests</c>, no
/// por la ausencia de FORCE: si mañana cambiara el propietario de las tablas, el
/// comportamiento podría cambiar sin que <c>relforcerowsecurity</c> se moviera.
/// </description>
/// </item>
/// <item>
/// <term>Catálogo de privilegio (plano 3)</term>
/// <description>
/// <c>ConcesionesPrivilegio</c>, <c>SesionesPrivilegiadas</c> y
/// <c>TenantsAlcanzadosPorConcesion</c>. Sin <c>TenantId</c> —una concesión cruza
/// Tenants por definición— → RLS + <b>FORCE</b> + política
/// <c>privilegio_del_usuario</c>, atada a <c>app.usuario_id</c>. Hasta F2b-5 era
/// la lista de «RLS pendiente por dependencia arquitectónica»; dejó de serlo
/// cuando la política resultó no necesitar una identidad de plataforma en la
/// sesión, sino la coordenada de usuario.
/// </description>
/// </item>
/// </list>
///
/// La distinción importa más de lo que parece: si el test no representara las
/// tres categorías, dentro de seis meses alguien podría "arreglar" el código
/// para satisfacerlo —añadiendo FORCE a un catálogo global, por ejemplo— sin
/// entender que eso rompería el arranque el día en que el rol propietario de las
/// tablas dejara de ser superusuario (ver <c>TablasConRlsSinForce</c>).
///
/// Las categorías nombran sus tablas o parten de <see cref="EntidadConTenant"/>, así que
/// una tabla nueva fuera de esa jerarquía no la veía ninguna. Desde la auditoría RLS del
/// 2026-12-07 hay además un inventario que une el modelo de EF entero y el catálogo vivo de
/// <c>public</c> (columna de Tenant con cualquier nombre, cuenta, raíz <c>Tenants</c> o FK a
/// una tabla con Tenant), así que también ve las tablas creadas solo por SQL en una migración:
/// toda tabla que lleve un Tenant tiene RLS y FORCE o una excepción escrita con su motivo
/// (<c>Toda_tabla_del_modelo_que_lleva_Tenant_tiene_RLS_y_FORCE_o_una_excepcion_con_motivo</c>),
/// y la que no tiene categoría con nombre se aísla con <c>aislamiento_tenant</c> sobre su columna
/// de Tenant o está clasificada con su motivo
/// (<c>Toda_tabla_con_Tenant_sin_categoria_se_aisla_por_su_columna_o_esta_clasificada_con_motivo</c>).
/// Que la política base filtra de verdad, y no solo contiene los fragmentos que se buscan
/// aquí, lo prueba con SQL bajo <c>cae_app_runtime</c> <c>PoliticaAislamientoTenantBajoRuntimeTests</c>,
/// sobre una muestra de cuatro tablas. Para las demás, la equivalencia se fija por forma: toda
/// <c>aislamiento_tenant</c> del catálogo, quitado el nombre de su columna de Tenant, dice
/// exactamente lo mismo que la de la muestra, salvo las formas distintas escritas con su motivo
/// (<c>Toda_politica_aislamiento_tenant_tiene_la_forma_de_la_muestra_probada_bajo_runtime</c>).
///
/// Vive en integración y no en arquitectura porque necesita las dos mitades a
/// la vez: el modelo de EF y el catálogo de una base ya migrada.
/// </summary>
public class CoberturaRlsDelModeloTests : IAsyncLifetime
{
    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Guid _tenant = Guid.NewGuid();

    public async Task InitializeAsync()
    {
        await using var contexto = CrearContexto();
        await contexto.Database.MigrateAsync();
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);

    /// <summary>
    /// Nombre de la política que crean las migraciones de RLS. Comprobarlo por
    /// nombre y no "que haya alguna" es deliberado: una política cualquiera no
    /// es la política correcta.
    /// </summary>
    private const string PoliticaAislamiento = "aislamiento_tenant";

    // Forma propia de solo lectura. El OR solo admite solicitudes sin testigo o con
    // el testigo vigente, siempre dentro del Tenant propietario. Se compara el USING entero.
    private const string LecturaCola = """
        FOR SELECT TO cae_app_runtime USING ("TenantId" = (SELECT public.app_ctx_tenant_id()) AND
            ("TestigoDiferido" IS NULL OR "TestigoDiferido" = public.testigo_revision_diferida("EvidenciaId")))
        """;

    private async Task<string> FiltroRevisadoDeLaColaAsync()
    {
        await using var conexion = new NpgsqlConnection(_cadenaConexion);
        await conexion.OpenAsync();
        await using var transaccion = await conexion.BeginTransactionAsync();
        await using var crear = new NpgsqlCommand(
            $"CREATE POLICY referencia_cola ON public.\"ColaRevisionIdentidad\" {LecturaCola}", conexion, transaccion);
        await crear.ExecuteNonQueryAsync();
        await using var leer = new NpgsqlCommand("""
            SELECT pg_get_expr(polqual, polrelid) FROM pg_policy
            WHERE polrelid = 'public."ColaRevisionIdentidad"'::regclass AND polname = 'referencia_cola'
            """, conexion, transaccion);
        var filtro = (string?)await leer.ExecuteScalarAsync();
        await transaccion.RollbackAsync();
        return filtro ?? throw new InvalidOperationException("Falta el filtro de referencia de la cola.");
    }

    private static bool EsLecturaDeLaCola(string filtro, PoliticaRls politica) =>
        politica is
        {
            Nombre: PoliticaAislamiento, Permisiva: true, Comando: 'r',
            Roles: ["cae_app_runtime"], WithCheck: null
        }
        && InspeccionTextoPoliticaRls.MencionaElAislamiento(politica.Using, "TenantId")
        && politica.Using == filtro;

    [Fact]
    public async Task La_lectura_de_la_cola_exige_el_rol_la_orden_y_la_columna_del_Tenant_propietario()
    {
        var filtro = await FiltroRevisadoDeLaColaAsync();
        var lectura = new PoliticaRls(PoliticaAislamiento, filtro, null, true, 'r', ["cae_app_runtime"]);
        EsLecturaDeLaCola(filtro, lectura).Should().BeTrue();
        EsLecturaDeLaCola(filtro, lectura with { Using = "\"TenantId\" = (SELECT public.app_ctx_tenant_id())" }).Should().BeFalse();
        EsLecturaDeLaCola(filtro, lectura with { Roles = ["public"] }).Should().BeFalse();
        EsLecturaDeLaCola(filtro, lectura with { Comando = '*' }).Should().BeFalse();
        EsLecturaDeLaCola(filtro, lectura with { WithCheck = filtro }).Should().BeFalse();
        EsLecturaDeLaCola(filtro, lectura with { Using = filtro + " OR true" }).Should().BeFalse();
        EsLecturaDeLaCola(filtro, lectura with { Using = filtro.Replace("TenantId", "TenantOrigenId", StringComparison.Ordinal) })
            .Should().BeFalse();
    }

    [Theory]
    [InlineData("ColaRevisionIdentidad")]
    [InlineData("CortesRevisionIdentidad")]
    [InlineData("GeneracionesCarne")]
    [InlineData("GeneracionesIdentidad")]
    public async Task La_revision_de_identidad_solo_expone_al_runtime_su_cola(string tabla)
    {
        var esCola = tabla == "ColaRevisionIdentidad";
        var estado = (await LeerEstadoRlsAsync([tabla]))[tabla];
        estado.Habilitado.Should().BeTrue();
        estado.Forzado.Should().BeTrue();
        if (esCola)
            estado.Politicas.Should().ContainSingle().Which.Nombre.Should().Be(PoliticaAislamiento);
        else
            estado.Politicas.Should().BeEmpty();

        var otro = Guid.NewGuid();
        var propia = Guid.NewGuid();
        var ajena = Guid.NewGuid();
        await using var propietario = new NpgsqlConnection(_cadenaConexion);
        await propietario.OpenAsync();
        if (esCola)
        {
            await using var insertar = new NpgsqlCommand("""
                INSERT INTO public."ColaRevisionIdentidad"
                    ("TenantId","ClienteEmpresarialId","TenantOrigenId","TrabajadorOrigenId","EvidenciaId","Generacion","VersionEvidencia")
                VALUES (@tenant,gen_random_uuid(),@otro,gen_random_uuid(),@propia,1,gen_random_uuid()),
                       (@otro,gen_random_uuid(),@tenant,gen_random_uuid(),@ajena,1,gen_random_uuid())
                """, propietario);
            insertar.Parameters.AddWithValue("tenant", _tenant);
            insertar.Parameters.AddWithValue("otro", otro);
            insertar.Parameters.AddWithValue("propia", propia);
            insertar.Parameters.AddWithValue("ajena", ajena);
            (await insertar.ExecuteNonQueryAsync()).Should().Be(2);
        }

        var columnas = new List<string>();
        await using (var consultar = new NpgsqlCommand("""
            SELECT attname::text FROM pg_attribute
            WHERE attrelid = @tabla::regclass AND attnum > 0 AND NOT attisdropped
            """, propietario))
        {
            consultar.Parameters.AddWithValue("tabla", $"public.\"{tabla}\"");
            await using var lector = await consultar.ExecuteReaderAsync();
            while (await lector.ReadAsync()) columnas.Add(lector.GetString(0));
        }
        columnas.Should().Contain("TenantId");

        async Task ComprobarAsync(string rol, Guid? tenant, Guid? usuario = null)
        {
            await using var conexion = new NpgsqlConnection(_cadenaConexion);
            await conexion.OpenAsync();
            if (tenant.HasValue)
                await ContextoRlsDePruebas.FijarAsync(conexion, tenantId: tenant, usuarioId: usuario);
            await using (var cambiar = new NpgsqlCommand($"SET ROLE {rol}", conexion))
                await cambiar.ExecuteNonQueryAsync();

            async Task DenegadoAsync(string sql)
            {
                await using var comando = new NpgsqlCommand(sql, conexion);
                var error = await Assert.ThrowsAsync<PostgresException>(() => comando.ExecuteNonQueryAsync());
                error.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege, "{0} con {1} ejecuta {2}", rol, tenant, sql);
            }

            var leeCola = esCola && rol == "cae_app_runtime";
            if (leeCola)
            {
                await using var leer = new NpgsqlCommand("""
                    SELECT "TenantId", "EvidenciaId" FROM public."ColaRevisionIdentidad"
                    """, conexion);
                await using var filas = await leer.ExecuteReaderAsync();
                if (tenant.HasValue)
                {
                    (await filas.ReadAsync()).Should().BeTrue();
                    filas.GetGuid(0).Should().Be(tenant.Value);
                    filas.GetGuid(1).Should().Be(tenant == _tenant ? propia : ajena);
                }
                (await filas.ReadAsync()).Should().BeFalse();
            }
            foreach (var columna in columnas)
            {
                if (!leeCola || columna is not ("TenantId" or "EvidenciaId"))
                    await DenegadoAsync($"SELECT \"{columna}\" FROM public.\"{tabla}\"");
                await DenegadoAsync($"INSERT INTO public.\"{tabla}\" (\"{columna}\") VALUES (DEFAULT)");
                await DenegadoAsync($"UPDATE public.\"{tabla}\" SET \"{columna}\" = DEFAULT");
            }
            await DenegadoAsync($"DELETE FROM public.\"{tabla}\"");
        }

        await ComprobarAsync("cae_app_runtime", null);
        await ComprobarAsync("cae_app_runtime", _tenant);
        var usuarioFirmado = Guid.NewGuid();
        await ComprobarAsync("cae_app_runtime", _tenant, usuarioFirmado);
        await ComprobarAsync("cae_app_runtime", otro, Guid.NewGuid());
        await ComprobarAsync("cae_app_soporte", _tenant, usuarioFirmado);
        await ComprobarAsync("cae_app_aprovisionamiento", _tenant);
    }

    [Fact]
    public async Task Las_reclamaciones_de_buzon_aislan_por_Tenant_propietario()
    {
        var estado = await LeerEstadoRlsAsync(["ReclamacionesBuzonIntegracion"]);
        var tabla = estado["ReclamacionesBuzonIntegracion"];
        tabla.Habilitado.Should().BeTrue();
        tabla.Forzado.Should().BeTrue();
        tabla.Politicas.Select(p => p.Nombre).Should().BeEquivalentTo([PoliticaAislamiento]);
        var politica = tabla.Politicas.Single(p => p.Nombre == PoliticaAislamiento);
        politica.Permisiva.Should().BeTrue();
        politica.Comando.Should().Be('*');
        foreach (var expresion in new[] { politica.Using, politica.WithCheck })
        {
            expresion.Should().NotBeNull();
            expresion!.Should().Contain("TenantPropietarioId").And.Contain("app_ctx_tenant_id()").And.NotContain("current_setting(");
            InspeccionTextoPoliticaRls.TieneDisyuncion(expresion).Should().BeFalse();
        }
    }

    [Fact]
    public async Task Los_enlaces_de_version_de_Inbound_estan_cerrados_a_los_roles_de_la_aplicacion()
    {
        const string nombre = "EnlacesVersionInbound";
        var estado = await LeerEstadoRlsAsync([nombre]);
        var tabla = estado[nombre];
        tabla.Habilitado.Should().BeTrue();
        tabla.Forzado.Should().BeTrue();
        tabla.Politicas.Should().BeEmpty("sin política, RLS lo niega todo a quien no la puentea");

        await using var conexion = new NpgsqlConnection(_cadenaConexion);
        await conexion.OpenAsync();
        await using var comando = conexion.CreateCommand();
        comando.CommandText = """
            SELECT coalesce(r.rolname, 'PUBLIC') || ':' || acl.privilege_type
            FROM pg_class c
            CROSS JOIN LATERAL (
                SELECT * FROM aclexplode(c.relacl)
                UNION ALL
                SELECT x.* FROM pg_attribute a CROSS JOIN LATERAL aclexplode(a.attacl) x WHERE a.attrelid = c.oid) acl
            LEFT JOIN pg_roles r ON r.oid = acl.grantee
            WHERE c.oid = 'public."EnlacesVersionInbound"'::regclass AND acl.grantee <> c.relowner
            UNION ALL
            -- Los efectivos: también los que llegan por ser propietario o por pertenecer a otro rol.
            SELECT r.rol || ':' || p.privilegio || ' (efectivo)'
            FROM unnest(ARRAY['cae_app_runtime', 'cae_app_soporte', 'cae_app_aprovisionamiento']) AS r(rol)
            CROSS JOIN unnest(ARRAY['SELECT', 'INSERT', 'UPDATE', 'DELETE', 'TRUNCATE', 'REFERENCES', 'TRIGGER', 'MAINTAIN']) AS p(privilegio)
            WHERE has_table_privilege(r.rol, 'public."EnlacesVersionInbound"', p.privilegio);
            """;
        var concedidos = new List<string>();
        await using var lector = await comando.ExecuteReaderAsync();
        while (await lector.ReadAsync())
            concedidos.Add(lector.GetString(0));
        concedidos.Should().BeEmpty("solo su propietario tiene privilegios, de tabla o de columna, de cualquier tipo");
    }

    /// <summary>
    /// Entidades con <c>TenantId</c> cuya tabla NO debe llevar RLS.
    ///
    /// Vacía hoy, y esa es la afirmación: no hay ninguna excepción. Existe la
    /// lista, y no una rama implícita en el código del test, porque una
    /// excepción legítima que aparezca mañana tiene que quedar escrita, con
    /// nombre y motivo, en el commit que la introduce — y no camuflada dentro de
    /// un <c>if</c> que nadie vuelve a leer. Si se añade una entrada aquí sin
    /// justificación, se ve en la revisión; si se añade una rama al test, no.
    /// </summary>
    private static readonly Dictionary<string, string> ExcepcionesDocumentadas = new();

    /// <summary>
    /// <b>Catálogo base de Plataforma sin RLS</b> (B-13; CA-2, CA-4, CA-7): tablas globales, sin <c>TenantId</c>, que
    /// deliberadamente no llevan RLS, cada una con su motivo. No son entidades con <c>TenantId</c> —el barrido de
    /// <see cref="ExcepcionesDocumentadas"/> no las alcanza— y por eso se nombran aquí: el plano de Plataforma no tiene
    /// Tenant propietario por el que filtrar, el contenido es el mismo para todos los Tenants y lo que las protege es
    /// el privilegio, no la política. <see cref="El_catalogo_base_de_Plataforma_no_tiene_RLS_ni_TenantId_y_el_runtime_solo_lo_lee"/>
    /// comprueba en la base que cada una sigue siendo así: sin RLS, sin <c>TenantId</c> y con <c>cae_app_runtime</c>
    /// solo con SELECT. Una tabla nueva del catálogo base entra aquí en el mismo commit que la crea.
    /// </summary>
    internal static readonly Dictionary<string, string> CatalogoBaseDePlataformaSinRls = new()
    {
        ["CatalogoActividades"] =
            "Actividades del catálogo base (CA-2), las mismas para todos los Tenants; cada Tenant TCE las adopta en su plantilla, que es dato suyo",
        ["CatalogoActividadesCodigosOficiales"] =
            "códigos CNAE-2025, REGCON y CNO-11 de cada Actividad del catálogo base: cuelgan de una fila global",
        ["CatalogoRiesgos"] =
            "catálogo cerrado de riesgos con la opción «otro» (CA-4), el mismo para todos; los riesgos validados de un contrato viven en el Tenant TCE",
        ["CatalogoRequisitosBase"] =
            "requisitos de base con su fundamento y su nivel N1/N2/N3, comunes a todos los Tenants; cada Tenant TCE los liga a sus Tipos de documento",
        ["CatalogoReglasRiesgoRequisito"] =
            "reglas de base «riesgo → requisito» entre dos filas globales; lo que exige cada Tenant TCE lo decide su plantilla",
        ["CatalogoPuestos"] =
            "catálogo de puestos de trabajo de Plataforma (IN-43, D-5), el mismo para todos; el puesto declarado de cada Trabajador vive en el Tenant TEC",
        ["CatalogoReglasPuestoRequisito"] =
            "reglas de base «puesto → requisito» entre dos filas globales; suman requisitos a los del contrato (D-3) y lo que exige cada Tenant TCE lo decide su plantilla",
    };

    /// <summary>
    /// Políticas <c>AS RESTRICTIVE</c> revisadas, además de
    /// <c>aislamiento_tenant</c>, por tabla. Una restrictiva se combina con AND
    /// con la de tenant, así que solo puede estrechar el acceso, nunca
    /// ensancharlo; aun así cada una tiene que quedar escrita aquí, con motivo,
    /// en el commit que la introduce. Una restrictiva que no esté en la lista, o
    /// una de la lista que falte en la base, pone el test en rojo. <c>Menciona</c>
    /// son los fragmentos que su USING y su WITH CHECK tienen que contener: sin
    /// ellos, una restrictiva reescrita a <c>true</c> seguiría contando como revisada.
    /// <c>Comando</c> es el pg_policy.polcmd que la política tiene que tener ('*' todas, 'a' INSERT,
    /// 'w' UPDATE): una restrictiva solo de INSERT no tiene USING y ahí basta con su WITH CHECK, pero eso
    /// solo vale para la que se revisó como de INSERT. <c>SoloUsing</c> y <c>SoloWithCheck</c> son los
    /// fragmentos que solo lleva una de las dos expresiones (el estado de partida y el de llegada).
    /// Una tabla puede tener más de una.
    /// </summary>
    private static readonly (string Tabla, string Politica, char Comando, string Motivo, string[] Menciona, string[] SoloUsing, string[] SoloWithCheck)[] PoliticasRestrictivasRevisadas =
    [
        ("AsignacionesTrabajadorContratoAcceso", "asignada_por_tce_solo_por_funcion", 'a',
            "una asignación hecha por el Tenant TCE solo nace en la función que la comprueba y la registra: la aplicación no la inserta",
            ["NOT \"AsignadaPorTenantTce\""], [], []),
        ("ReglasAvisoCentrosInbound", "alta_vinculo", 'a',
            "solo un usuario firmado del Tenant TCE puede añadir Centros a la regla de aviso",
            ["app_ctx_usuario_id()", "IS NOT NULL"], [], []),
        ("ReglasAvisoCentrosInbound", "baja_vinculo", 'd',
            "el proceso de avisos puede leer la selección de Centros, pero solo un usuario firmado puede quitar vínculos",
            [], ["app_ctx_usuario_id()", "IS NOT NULL"], []),
        ("ObservacionesSombraInbound", "solo_sistema", 'r',
            "la lectura en sombra no se enseña a ningún usuario: solo la lee el sistema, con contexto firmado y sin usuario",
            [], ["app_ctx_valido()", "app_ctx_usuario_id()", "IS NULL"], []),
        ("PublicacionesFormularioCentro", "publicar_con_actor", 'a',
            "un formulario se publica a nombre de quien firma el contexto y nace sin retirar",
            ["app_ctx_valido()", "\"PublicadaPorUsuarioId\"", "app_ctx_usuario_id()", "\"RetiradaEnUtc\" IS NULL", "\"RetiradaPorUsuarioId\" IS NULL"], [], []),
        ("PublicacionesFormularioCentro", "retirar_con_actor", 'w',
            "lo único que se actualiza de una publicación vigente es su retirada, a nombre de quien firma el contexto",
            ["app_ctx_valido()"], ["\"RetiradaEnUtc\" IS NULL"],
            ["\"RetiradaEnUtc\" IS NOT NULL", "\"RetiradaPorUsuarioId\"", "app_ctx_usuario_id()"]),
        ("TareasAsistente", "solo_su_persona", '*',
            "cada Tarea del asistente es de una sola persona dentro del Tenant: ActorRealUsuarioId = app_ctx_usuario_id()",
            ["\"ActorRealUsuarioId\"", "app_ctx_usuario_id()"], [], []),
        ("TurnosTareaAsistente", "solo_su_persona", '*',
            "un turno solo es visible si su Tarea del asistente lo es (EXISTS sobre la raíz)",
            ["EXISTS", "FROM \"TareasAsistente\"", "\"TurnosTareaAsistente\".\"TareaAsistenteId\""], [], []),
        ("PasosTareaAsistente", "solo_su_persona", '*',
            "un paso solo es visible si su Tarea del asistente lo es (EXISTS sobre la raíz)",
            ["EXISTS", "FROM \"TareasAsistente\"", "\"PasosTareaAsistente\".\"TareaAsistenteId\""], [], []),
        ("ContactosSeguridadTenant", "solo_el_administrador_propone", 'a',
            "el Tenant propietario solo da de alta contactos Propuestos, sin resolución, a nombre de quien firma el " +
            "contexto y si es su Administrador (validar y rechazar son de app_resolver_contacto_seguridad)",
            ["app_es_administrador_del_tenant(", "app_ctx_usuario_id()", "'Propuesto'"], [], []),
        ("ContactosSeguridadTenant", "solo_el_administrador_sustituye_la_propuesta", 'w',
            "lo único que el Tenant propietario actualiza es la propuesta pendiente a Sustituida, y solo su Administrador",
            ["app_es_administrador_del_tenant(", "app_ctx_usuario_id()"], ["'Propuesto'"], ["'Sustituido'"]),
        ("UsosConexionPlataformaCae", "solo_se_cierra_una_vez", 'w',
            "un uso de conector solo pasa de EnCurso a cerrado, una vez: el registro no se reescribe",
            [], ["'EnCurso'"], ["'EnCurso'", "\"FinalizadoEnUtc\""]),
        ("UsosConexionPlataformaCae", "solo_nace_abierto_o_denegado", 'a',
            "la aplicación no inserta un uso ya cerrado con éxito o fallo, que fingiría una llamada",
            ["'EnCurso'", "'Denegado'"], [], []),
        ("SesionesUsuario", "solo_la_propia_cuenta_revoca", 'w',
            "solo la cuenta que firma el contexto revoca sus sesiones de cookie, aunque otra cuenta del mismo Tenant " +
            "pudiera escribir en él (el alta llega desde el inicio de sesión, sin usuario en el contexto)",
            ["\"UsuarioId\"", "app_ctx_usuario_id()"], [], []),
        ("ProductosContratados", "aprovisionamiento_solo_contrata_inbound_vigente", 'a',
            "cae_app_aprovisionamiento, que adoptan todos los comandos de aprovisionamiento, solo inserta lo que contrata " +
            "ContratarLineaInboundCommand: la línea Inbound, vigente, sin fin, no eliminada, del Tenant del contexto firmado " +
            "y con la vigencia empezando al contratar, nunca en el futuro (issue #2259)",
            ["\"Linea\"", "'Inbound'", "'Vigente'", "\"VigenteHastaUtc\"", "\"EstaEliminado\"", "\"VigenteDesdeUtc\"", "now()",
             "app_ctx_tenant_id()"], [], []),
        ("ProductosContratados", "aprovisionamiento_solo_finaliza_inbound_vigente", 'w',
            "cae_app_aprovisionamiento solo pasa a Finalizado la fila Inbound vigente y no eliminada del Tenant del contexto " +
            "firmado, con el fin de vigencia entre now() - 5 minutos y now(), nunca en el futuro (DarDeBajaLineaInboundCommand y " +
            "CorregirLineaInboundCommand, issue #2259)",
            ["\"Linea\"", "'Inbound'", "\"EstaEliminado\"", "app_ctx_tenant_id()"],
            ["'Vigente'"], ["'Finalizado'", "\"VigenteHastaUtc\"", "now()"]),
        ("ProductosContratados", "aprovisionamiento_solo_lee_inbound", 'r',
            "de las columnas que el WHERE de la baja necesita, cae_app_aprovisionamiento solo ve las filas Inbound del Tenant " +
            "del contexto firmado",
            [], ["\"Linea\"", "'Inbound'", "app_ctx_tenant_id()"], []),
        ("AvisosCambioSubencargado", "solo_el_actor_de_plataforma_avisa", 'a',
            "el aviso de un subencargado nuevo (#2010, D-7) solo lo da de alta un Actor de Plataforma TALVEG con " +
            "AdminPlataforma global vigente, a su propio nombre, y solo a nombre de un Administrador de su Tenant propietario",
            ["app_es_admin_plataforma_global(", "app_ctx_usuario_id()", "\"AvisadoPorUsuarioId\"",
             "app_es_administrador_del_tenant(", "\"UsuarioDestinatarioId\""], [], []),
        ("ObjecionesSubencargado", "solo_el_administrador_objeta", 'a',
            "la objeción a un subencargado (#2010, D-7) solo la registra el Administrador de ese Tenant propietario, " +
            "a su propio nombre",
            ["app_es_administrador_del_tenant(", "app_ctx_usuario_id()", "\"UsuarioId\""], [], []),
    ];

    /// <summary>
    /// Políticas PERMISSIVE de lectura del plano de Plataforma revisadas, además de
    /// <c>aislamiento_tenant</c>, por tabla. Ensanchan la lectura —por eso cada una va aquí, con motivo, en
    /// el commit que la introduce— y nada más: tienen que ser solo de SELECT, sin WITH CHECK, y su USING
    /// tiene que ser la concesión AdminPlataforma global vigente sobre la identidad del contexto RLS firmado,
    /// sin disyunciones.
    /// </summary>
    private static readonly Dictionary<string, (string Politica, string Motivo)> LecturasDePlataformaRevisadas = new()
    {
        ["ContactosSeguridadTenant"] = ("actor_de_plataforma_lee",
            "el Actor de Plataforma TALVEG valida o rechaza los contactos de seguridad propuestos por los " +
            "Administradores de todos los Tenants (aviso de violaciones de seguridad, incremento 3a)"),
    };

    /// <summary>
    /// <b>Lectura partida por sujeto</b> (el patrón de <c>SesionesPrivilegiadas</c>): tablas con TenantId cuya lectura
    /// no la abre <c>aislamiento_tenant</c>, sino varias políticas PERMISSIVE de SELECT, una por rol y sujeto, sin
    /// disyunciones. En ellas <c>aislamiento_tenant</c> es solo de INSERT, con el WITH CHECK por Tenant de siempre, y
    /// el resto de órdenes que cubría van en políticas propias con la misma expresión (PostgreSQL no admite una
    /// política de «todas las órdenes salvo SELECT»). La lista fija, por tabla, todas las demás políticas: nombre,
    /// orden (pg_policy.polcmd: 'r' SELECT, 'w' UPDATE, 'd' DELETE), roles exactos y los fragmentos que su USING y,
    /// si lo tiene, su WITH CHECK tienen que contener. Una política de más o de menos, un rol distinto, una
    /// RESTRICTIVE o una disyunción ponen el test en rojo. Que cada sujeto ve lo que debe y nada más lo prueban los
    /// tests bajo runtime (<c>ActividadSoporteSoloAdministradorBajoRuntimeTests</c>).
    /// </summary>
    private static readonly Dictionary<string, (string Motivo, (string Politica, char Comando, string[] Roles, string[] Menciona)[] Politicas)> LecturasPartidasPorSujetoRevisadas = new()
    {
        ["RegistrosActividadSoporte"] = (
            "la actividad de Soporte TALVEG (con UsuarioSoporteId) bajo cae_app_runtime solo la leen el Administrador " +
            "del Tenant propietario y la plataforma de esa visita; cae_app_soporte conserva su lectura por Tenant " +
            "(sigue a #2016 / #2303)",
            [
                ("aislamiento_tenant_actualiza", 'w', ["public"], ["\"TenantId\"", "app_ctx_tenant_id()"]),
                ("aislamiento_tenant_borra", 'd', ["public"], ["\"TenantId\"", "app_ctx_tenant_id()"]),
                ("soporte_lee_por_tenant", 'r', ["cae_app_soporte"], ["\"TenantId\"", "app_ctx_tenant_id()"]),
                ("administrador_del_tenant_propietario_lee", 'r', ["cae_app_runtime"],
                    ["\"TenantId\"", "app_ctx_tenant_id()", "app_es_administrador_del_tenant(", "app_ctx_usuario_id()"]),
                ("plataforma_lee_su_visita", 'r', ["cae_app_runtime"],
                    ["\"TenantId\"", "app_ctx_tenant_id()", "\"DelegacionesTenant\"", "\"TenantClienteId\"",
                     "\"TenantConsultoraId\"", "app_ctx_tenant_origen_id()", "\"EsPlataforma\"", "'Soporte'"]),
            ]),
    };

    /// <summary>Política de los catálogos globales de asignación.</summary>
    private const string PoliticaPosicion = "posicion_en_la_asignacion";

    /// <summary>
    /// <c>DelegacionesTenant</c> enlaza dos Tenants: RLS sin FORCE (ver <see cref="TablasConRlsSinForce"/>)
    /// y dos políticas permisivas. La de sus extremos, para todas las órdenes, solo mira el Tenant
    /// activo. La del Tenant de origen es solo SELECT: en una política de todas las órdenes su USING
    /// decidiría también qué filas se borran o se reapuntan, y el Tenant de origen da lectura, nunca
    /// escritura.
    /// </summary>
    [Fact]
    public async Task Las_delegaciones_entre_Tenants_tienen_RLS_y_solo_las_politicas_de_sus_extremos()
    {
        var estado = await LeerEstadoRlsAsync(["DelegacionesTenant"]);
        var tabla = estado["DelegacionesTenant"];
        tabla.Habilitado.Should().BeTrue();
        tabla.Politicas.Select(p => p.Nombre).Should().BeEquivalentTo(
            ["extremos_de_la_delegacion", "organizacion_de_origen_lee_sus_delegaciones"]);

        var extremos = tabla.Politicas.Single(p => p.Nombre == "extremos_de_la_delegacion");
        extremos.Permisiva.Should().BeTrue();
        extremos.Comando.Should().Be('*');
        foreach (var expresion in new[] { extremos.Using, extremos.WithCheck })
        {
            expresion.Should().NotBeNull();
            expresion!.Should().Contain("TenantConsultoraId").And.Contain("TenantClienteId")
                .And.Contain("app_ctx_tenant_id()").And.NotContain("app_ctx_tenant_origen_id()")
                .And.NotContain("current_setting(");
        }

        var origen = tabla.Politicas.Single(p => p.Nombre == "organizacion_de_origen_lee_sus_delegaciones");
        origen.Permisiva.Should().BeTrue();
        origen.Comando.Should().Be('r', "el Tenant de origen solo abre la lectura");
        origen.WithCheck.Should().BeNull();
        origen.Using.Should().NotBeNull();
        origen.Using!.Should().Contain("TenantConsultoraId").And.Contain("TenantClienteId")
            .And.Contain("app_ctx_tenant_origen_id()").And.NotContain("current_setting(");
    }

    /// <summary>
    /// <c>AsignacionesOperadorDelegado</c> no lleva Tenant propio y hereda sus extremos de
    /// <c>DelegacionesTenant</c>: RLS sin FORCE (ver <see cref="TablasConRlsSinForce"/>) y las mismas
    /// dos políticas permisivas, con la misma separación. La de los extremos, para todas las órdenes,
    /// solo mira el Tenant activo; la del Tenant de origen es solo SELECT.
    /// </summary>
    [Fact]
    public async Task Las_asignaciones_de_operador_delegado_tienen_RLS_y_solo_las_politicas_de_los_extremos_de_su_delegacion()
    {
        var estado = await LeerEstadoRlsAsync(["AsignacionesOperadorDelegado"]);
        var tabla = estado["AsignacionesOperadorDelegado"];
        tabla.Habilitado.Should().BeTrue();
        tabla.Politicas.Select(p => p.Nombre).Should().BeEquivalentTo(
            ["extremos_de_la_delegacion", "organizacion_de_origen_lee_sus_asignaciones"]);

        var extremos = tabla.Politicas.Single(p => p.Nombre == "extremos_de_la_delegacion");
        extremos.Permisiva.Should().BeTrue();
        extremos.Comando.Should().Be('*');
        foreach (var expresion in new[] { extremos.Using, extremos.WithCheck })
        {
            expresion.Should().NotBeNull();
            expresion!.Should().Contain("DelegacionesTenant").And.Contain("TenantConsultoraId")
                .And.Contain("TenantClienteId").And.Contain("app_ctx_tenant_id()")
                .And.NotContain("app_ctx_tenant_origen_id()").And.NotContain("current_setting(");
        }

        var origen = tabla.Politicas.Single(p => p.Nombre == "organizacion_de_origen_lee_sus_asignaciones");
        origen.Permisiva.Should().BeTrue();
        origen.Comando.Should().Be('r', "el Tenant de origen solo abre la lectura");
        origen.WithCheck.Should().BeNull();
        origen.Using.Should().NotBeNull();
        origen.Using!.Should().Contain("DelegacionesTenant").And.Contain("TenantConsultoraId")
            .And.Contain("TenantClienteId").And.Contain("app_ctx_tenant_origen_id()")
            .And.NotContain("current_setting(");
    }

    /// <summary>
    /// <c>AspNetUserRoles</c> no lleva Tenant propio y sigue a la cuenta: RLS con FORCE y dos políticas. La
    /// lectura es la visibilidad de <c>AspNetUsers</c> y solo es SELECT; la escritura exige que el Tenant de
    /// la cuenta sea el Tenant activo, con el contexto firmado.
    /// </summary>
    [Fact]
    public async Task Los_roles_de_cuenta_tienen_RLS_forzada_y_solo_se_escriben_en_el_Tenant_de_la_cuenta()
    {
        var estado = await LeerEstadoRlsAsync(["AspNetUserRoles"]);
        var tabla = estado["AspNetUserRoles"];
        tabla.Habilitado.Should().BeTrue();
        tabla.Forzado.Should().BeTrue();
        tabla.Politicas.Select(p => p.Nombre).Should().BeEquivalentTo(["roles_cuenta_lectura", "roles_cuenta_escritura"]);

        var lectura = tabla.Politicas.Single(p => p.Nombre == "roles_cuenta_lectura");
        lectura.Permisiva.Should().BeTrue();
        lectura.Comando.Should().Be('r', "ver la cuenta solo abre la lectura");
        lectura.WithCheck.Should().BeNull();
        lectura.Using.Should().NotBeNull();
        lectura.Using!.Should().Contain("AspNetUsers");

        var escritura = tabla.Politicas.Single(p => p.Nombre == "roles_cuenta_escritura");
        escritura.Permisiva.Should().BeTrue();
        escritura.Comando.Should().Be('*');
        foreach (var expresion in new[] { escritura.Using, escritura.WithCheck })
        {
            expresion.Should().NotBeNull();
            expresion!.Should().Contain("AspNetUsers").And.Contain("TenantId").And.Contain("app_ctx_tenant_id()")
                .And.NotContain("app_ctx_tenant_origen_id()").And.NotContain("current_setting(");
        }
    }

    /// <summary>
    /// Categoría 2: RLS implementado con semántica distinta. No llevan
    /// <c>TenantId</c> —la fila enlaza dos tenants— así que el barrido por el
    /// modelo no las alcanza y hay que nombrarlas.
    /// </summary>
    private static readonly string[] CatalogosGlobalesProtegidos =
    [
        "AsignacionesOperacion", "AsignacionesCartera",
    ];

    /// <summary>Política del plano de privilegio de plataforma.</summary>
    private const string PoliticaPrivilegio = "privilegio_del_usuario";

    /// <summary>
    /// La única política adicional de un catálogo de privilegio (ADR-011 § 8.7,
    /// incremento 2): el Administrador del Tenant propietario lee las Sesiones
    /// Privilegiadas que apuntan a su Tenant. Solo SELECT, sin WITH CHECK.
    /// </summary>
    private const string PoliticaAdministradorTenantObjetivo = "administrador_del_tenant_objetivo";

    /// <summary>
    /// Categoría 3: <b>catálogo de privilegio</b>. Sin <c>TenantId</c> —una
    /// concesión cruza tenants por definición— pero, al contrario que los
    /// catálogos de asignación, <b>con FORCE</b>. La misma pregunta sobre roles
    /// da respuestas contrarias en los dos casos: allí hay lectores sistémicos
    /// legítimos que eximir (el backfill y la retirada de un Tenant de demo; el job
    /// de expiración no, que corre como cae_app_runtime); aquí hay un solo lector,
    /// siempre bajo sesión de usuario, y los únicos escritores son esa misma
    /// sesión con la forma exacta que admite cada política de escritura.
    ///
    /// Esta categoría era, hasta F2b-5, la lista de "RLS pendiente por
    /// dependencia arquitectónica". Dejó de serlo cuando quedó claro que la
    /// política no necesitaba una identidad de plataforma —que habría sido una
    /// afirmación de privilegio en la sesión— sino la coordenada de usuario.
    /// </summary>
    private static readonly string[] CatalogosDePrivilegio =
    [
        "ConcesionesPrivilegio", "SesionesPrivilegiadas", "TenantsAlcanzadosPorConcesion",
    ];

    /// <summary>
    /// <b>Tablas con RLS y deliberadamente sin FORCE</b>, cada una con el camino que lo necesita
    /// (<c>Camino</c>, ruta del repositorio que el test comprueba que existe) y el motivo.
    ///
    /// <para>
    /// FORCE solo cambia algo para el rol propietario de las tablas, y el tráfico ya no lo es:
    /// <c>VerificacionIdentidadDeRuntime</c> detiene el arranque si la conexión de tráfico es
    /// propietaria de alguna tabla con RLS. Los caminos que conectan COMO rol propietario a
    /// propósito son la identidad administrativa del arranque (<c>FabricaContextoDeBootstrap</c>,
    /// cadena <c>CaeManagerDb</c>), las migraciones y las funciones <c>SECURITY DEFINER</c>, que
    /// corren con la identidad de quien las creó, la de las migraciones. Las ocho de abajo tienen
    /// un camino así que necesita ver filas de varios Tenants a la vez; con FORCE, un rol
    /// propietario sometido a RLS las vería vacías sin ningún error — RLS no falla, solo no muestra.
    /// </para>
    ///
    /// <para>
    /// <b>Hoy la ausencia de FORCE es inocua, no protectora.</b> El rol propietario es el
    /// superusuario <c>postgres</c> en todos los entornos (<c>deploy/local/docker-compose.staging.yml</c>,
    /// <c>docker-compose.produccion.yml</c> y CI), y PostgreSQL no somete a RLS al superusuario ni con
    /// FORCE. La invariante real de estos caminos es «el rol propietario evita RLS», y no la
    /// necesitan solo estas ocho: <c>EstadoBootstrapPlataforma</c> lleva FORCE y el arranque lo lee
    /// sin <c>app.usuario_id</c>, y la guarda de <c>ParticionadoMensualEventos</c> aborta si el rol no
    /// evita RLS. Lo que la lista afirma es más estrecho: en estas ocho, añadir FORCE no aporta
    /// nada hoy y es una rotura más el día en que la propiedad pasara a un rol sometido a RLS.
    /// Cualquier otra tabla con RLS lleva FORCE, y una tabla nueva sin él pone en rojo
    /// <see cref="Toda_tabla_con_RLS_lleva_FORCE_salvo_las_excepciones_con_su_camino"/> hasta que se le
    /// añade o se escribe aquí su camino.
    /// </para>
    /// </summary>
    private static readonly Dictionary<string, (string Camino, string Motivo)> TablasConRlsSinForce = new()
    {
        ["AsignacionesOperacion"] = ("src/CaeManager.Infrastructure/Persistence/Seed/AsignacionesOperativasBackfillSeeder.cs",
            "el backfill de asignaciones del arranque (identidad de bootstrap) escribe una fila por Tenant propietario " +
            "en un solo SaveChanges y reconcilia contra el grafo completo; la retirada de un Tenant de demo " +
            "(RetiradaTenantDemoService) las borra también por la posición de Operador CAE; y las migraciones de " +
            "datos las recorren enteras (ConvierteCarterasPorClienteATenantEnteroTests)"),
        ["AsignacionesCartera"] = ("src/CaeManager.Infrastructure/Persistence/Seed/AsignacionesOperativasBackfillSeeder.cs",
            "mismo backfill y misma retirada que AsignacionesOperacion: la cartera cuelga de la operación"),
        ["DelegacionesTenant"] = ("src/CaeManager.Infrastructure/Persistence/Seed/AsignacionesOperativasBackfillSeeder.cs",
            "el backfill de asignaciones del arranque (identidad de bootstrap) recorre las delegaciones comerciales de " +
            "todos los Tenants sin app.tenant_id para trasladarlas a AsignacionesOperacion; y la retirada de un Tenant " +
            "de demo (RetiradaTenantDemoService) las borra con el rol propietario"),
        ["AsignacionesOperadorDelegado"] = ("src/CaeManager.Infrastructure/Persistence/Seed/AsignacionesOperativasBackfillSeeder.cs",
            "el backfill de asignaciones del arranque (identidad de bootstrap) lee los operadores de las delegaciones " +
            "de todos los Tenants sin app.tenant_id, y la retirada de un Tenant de demo (RetiradaTenantDemoService) " +
            "los borra con el rol propietario: mismo tratamiento que DelegacionesTenant, de la que cuelga cada fila"),
        ["SolicitudesIncorporacionCartera"] = ("src/CaeManager.Infrastructure/MultiTenancy/RetiradaTenantDemoService.cs",
            "la retirada de un Tenant de demo corre con el rol propietario de las tablas y con app.tenant_id en el " +
            "Tenant retirado, pero sin app.tenant_origen_id; borra las solicitudes en las que el Tenant retirado es " +
            "Tenant propietario u Operador CAE, y la política operador_de_la_solicitud solo deja ver por " +
            "OperadorTenantId = app.tenant_origen_id: bajo RLS no vería ninguna"),
        ["PropuestasApoyoCartera"] = ("src/CaeManager.Infrastructure/MultiTenancy/RetiradaTenantDemoService.cs",
            "mismo motivo que SolicitudesIncorporacionCartera: operador_de_la_propuesta solo deja ver por " +
            "app.tenant_origen_id, que la retirada no fija"),
        ["EncargosAdministracion"] = ("src/CaeManager.Infrastructure/MultiTenancy/RetiradaTenantDemoService.cs",
            "mismo motivo: la retirada borra los encargos en los que el Tenant retirado es el Operador CAE externo, que " +
            "posicion_en_el_encargo solo deja ver por app.tenant_origen_id"),
        ["AspNetUsers"] = ("src/CaeManager.Infrastructure/Identity/AlmacenUsuarios.cs",
            "las funciones SECURITY DEFINER de RlsAspNetUsers (app_tenant_de_cuenta, app_cuenta_por_nombre_normalizado, " +
            "app_cuentas_por_email_normalizado), que cae_app_runtime invoca en cada inicio de sesión antes de conocer " +
            "el Tenant, corren con el rol propietario de las tablas y buscan la cuenta en todos los Tenants; también " +
            "app_nombre_en_uso_por_otra_cuenta, app_correo_en_uso_por_otra_cuenta (unicidad global de la cuenta), " +
            "app_tenant_tiene_administrador_propio (WITH CHECK de EncargosAdministracion) y " +
            "app_es_administrador_del_tenant, que solo responden por el Tenant del contexto firmado pero leen sus " +
            "cuentas sin pasar por la política de AspNetUsers. El backfill de asignaciones lee además dbContext.Users de todos los " +
            "Tenants con la identidad de bootstrap. Con FORCE y un rol propietario sometido a RLS no encontrarían " +
            "ninguna cuenta y el inicio de sesión fallaría"),
    };

    /// <summary>
    /// Tablas del inventario de <see cref="InventarioDeTablasConTenant"/> que hoy no tienen RLS, cada una con su
    /// motivo. No son excepciones aceptadas, sino deuda conocida: todas salieron de la auditoría RLS estática del
    /// 2026-12-07 y siguen abiertas en sus hallazgos. La lista es exacta en los dos sentidos: una tabla nueva con
    /// Tenant y sin RLS pone en rojo <see cref="Toda_tabla_del_modelo_que_lleva_Tenant_tiene_RLS_y_FORCE_o_una_excepcion_con_motivo"/>,
    /// y una entrada cuya tabla ya tiene RLS, o ha salido del inventario, también, para que se retire en el commit
    /// que la arregla.
    /// </summary>
    private static readonly Dictionary<string, string> TablasConTenantSinRlsPendientes = new()
    {
        // pendiente: auditoría RLS 2026-12-07
        ["Tenants"] =
            "pendiente: auditoría RLS 2026-12-07 (ALTA): raíz de los Tenants propietarios, su Id es el Tenant; sin RLS y " +
            "con CRUD de cae_app_runtime, así que una sentencia de aplicación puede leer o cambiar la fila de otro Tenant",
        // pendiente: auditoría RLS 2026-12-07
        ["AspNetUserClaims"] =
            "pendiente: auditoría RLS 2026-12-07 (ALTA): hija de AspNetUsers por UserId, sin RLS y con CRUD de runtime",
        // pendiente: auditoría RLS 2026-12-07
        ["AspNetUserLogins"] =
            "pendiente: auditoría RLS 2026-12-07 (ALTA): hija de AspNetUsers por UserId, sin RLS y con CRUD de runtime",
        // pendiente: auditoría RLS 2026-12-07
        ["AspNetUserTokens"] =
            "pendiente: auditoría RLS 2026-12-07 (ALTA): hija de AspNetUsers por UserId, sin RLS y con CRUD de runtime",
        // pendiente: auditoría RLS 2026-12-07
        ["AceptacionesTerminos"] =
            "pendiente: auditoría RLS 2026-12-07 (MEDIA): fila de una cuenta por UsuarioId, sin FK declarada ni RLS",
        // pendiente: auditoría RLS 2026-12-07
        ["PreferenciasDashboardUsuario"] =
            "pendiente: auditoría RLS 2026-12-07 (MEDIA): fila de una cuenta por UsuarioId, sin FK declarada ni RLS",
    };

    /// <summary>
    /// <b>Tablas con Tenant y política propia</b>: tablas del inventario de
    /// <see cref="InventarioCompletoDeTablasConTenantAsync"/> que no son de <see cref="EntidadConTenant"/> ni de una
    /// categoría con lista (<see cref="CatalogosGlobalesProtegidos"/>, <see cref="CatalogosDePrivilegio"/>,
    /// <see cref="LecturasPartidasPorSujetoRevisadas"/>) y que no se aíslan con <c>aislamiento_tenant</c> sobre su
    /// columna de Tenant, cada una con el test que fija su política (<c>Test</c>, con <c>nameof</c> para que un
    /// cambio de nombre no deje la referencia colgando) y el motivo. Toda otra tabla del inventario con RLS tiene que
    /// aislarse por su columna (<see cref="Toda_tabla_con_Tenant_sin_categoria_se_aisla_por_su_columna_o_esta_clasificada_con_motivo"/>),
    /// y una entrada cuya tabla ya lo hace, o ha salido del inventario, pone ese test en rojo.
    /// </summary>
    private static readonly Dictionary<string, (string Test, string Motivo)> TablasConTenantDePoliticaPropia = new()
    {
        ["AspNetUsers"] = (nameof(global::CaeManager.IntegrationTests.Autenticacion.RlsAspNetUsersBajoRuntimeTests),
            "la cuenta lleva su TenantId pero se lee y se escribe con cuentas_alta, cuentas_baja, cuentas_lectura y " +
            "cuentas_modificacion: la lectura alcanza también a la plataforma y a Soporte TALVEG por sus concesiones"),
        ["AspNetUserRoles"] = (nameof(Los_roles_de_cuenta_tienen_RLS_forzada_y_solo_se_escriben_en_el_Tenant_de_la_cuenta),
            "sin columna de Tenant: sigue a la cuenta por UserId (roles_cuenta_lectura y roles_cuenta_escritura)"),
        ["DelegacionesTenant"] = (nameof(Las_delegaciones_entre_Tenants_tienen_RLS_y_solo_las_politicas_de_sus_extremos),
            "enlaza dos Tenants (TenantConsultoraId y TenantClienteId): se aísla por sus extremos, no por una sola columna"),
        ["AsignacionesOperadorDelegado"] = (nameof(Las_asignaciones_de_operador_delegado_tienen_RLS_y_solo_las_politicas_de_los_extremos_de_su_delegacion),
            "sin Tenant propio: hereda los extremos de su DelegacionesTenant"),
        ["SolicitudesIncorporacionCartera"] = (nameof(Las_solicitudes_de_incorporacion_se_aislan_por_el_Operador_CAE_de_origen_sin_FORCE),
            "se aísla por OperadorTenantId contra app_ctx_tenant_origen_id(): el Tenant activo es el Tenant propietario al aceptar"),
        ["PropuestasApoyoCartera"] = (nameof(Las_propuestas_de_apoyo_se_aislan_por_el_Operador_CAE_de_origen_sin_FORCE),
            "mismo motivo que SolicitudesIncorporacionCartera: operador_de_la_propuesta, por el Tenant de origen"),
        ["EncargosAdministracion"] = (nameof(Los_encargos_de_administracion_se_leen_desde_las_dos_posiciones_y_no_los_escribe_el_Operador_CAE),
            "enlaza el Tenant propietario que encarga y el Operador CAE externo que recibe: posicion_en_el_encargo lee " +
            "desde las dos posiciones"),
        ["RegistrosAuditoriaPlataforma"] = (nameof(La_auditoria_de_plataforma_solo_la_leen_y_la_registran_las_concesiones_globales),
            "plano de Plataforma: TenantObjetivoId es el Tenant sobre el que actuó el Actor de Plataforma TALVEG, no un " +
            "Tenant propietario; la leen y la registran solo las concesiones AdminPlataforma globales"),
        ["EnviosAvisoIncidenteSeguridad"] = (nameof(global::CaeManager.IntegrationTests.Plataforma.AvisoIncidenteSeguridadBajoRuntimeTests.La_tabla_de_envios_solo_tiene_la_politica_de_lectura_del_Actor_de_Plataforma),
            "plano de Plataforma: TenantAfectadoId es el Tenant al que se avisa de un incidente, y el envío lo lee solo " +
            "el Actor de Plataforma TALVEG (actor_de_plataforma_lee)"),
        ["IncidentesSeguridadSospechados"] = (nameof(global::CaeManager.IntegrationTests.Plataforma.IncidentesSeguridadBajoRuntimeTests.Las_dos_tablas_tienen_RLS_forzado_y_solo_la_politica_de_lectura),
            "plano de Plataforma: TenantsAfectados es un uuid[] con los Tenants afectados por el incidente, que no admite " +
            "aislamiento_tenant; el incidente lo lee solo el Actor de Plataforma TALVEG (actor_de_plataforma_lee)"),
        ["TransicionesIncidenteSeguridad"] = (nameof(global::CaeManager.IntegrationTests.Plataforma.IncidentesSeguridadBajoRuntimeTests.Las_dos_tablas_tienen_RLS_forzado_y_solo_la_politica_de_lectura),
            "sin columna de Tenant: cuelga de IncidentesSeguridadSospechados por FK y la lee solo el Actor de Plataforma " +
            "TALVEG (actor_de_plataforma_lee)"),
        ["SolicitudesAlta"] = (nameof(global::CaeManager.IntegrationTests.AltaAutonoma.SolicitudesAltaYCifPropietarioBajoRolesTests),
            "plano de Plataforma: TenantIdCreado es el Tenant que nace al completar el alta autónoma; cerrada a los roles " +
            "de la aplicación con RLS y FORCE sin ninguna política"),
        ["AceptacionesSolicitudAlta"] = (nameof(global::CaeManager.IntegrationTests.AltaAutonoma.SolicitudesAltaYCifPropietarioBajoRolesTests),
            "cuelga de SolicitudesAlta por FK y está cerrada igual: RLS y FORCE sin ninguna política"),
        ["CifsPropietarioTenant"] = (nameof(global::CaeManager.IntegrationTests.AltaAutonoma.SolicitudesAltaYCifPropietarioBajoRolesTests),
            "CIF del Tenant propietario fuera de Tenants: solo lo declara cae_app_aprovisionamiento " +
            "(aprovisionamiento_declara_cif_del_tenant); ningún otro rol de la aplicación lo lee"),
        ["EnlacesVersionInbound"] = (nameof(Los_enlaces_de_version_de_Inbound_estan_cerrados_a_los_roles_de_la_aplicacion),
            "enlaza la versión nueva de un documento del Tenant TEC con contratos de otros Tenants TCE: ningún rol de la " +
            "aplicación la lee, ni el propio Tenant TEC; RLS y FORCE sin ninguna política y sin privilegios"),
    };

    /// <summary>
    /// Políticas <c>aislamiento_tenant</c> cuya forma, quitado el nombre de la columna de Tenant, no es la de la muestra
    /// de <see cref="PoliticaAislamientoTenantBajoRuntimeTests"/>, cada una con su motivo. No son una excepción en
    /// blanco: <see cref="Las_politicas_fijadas_por_texto_dicen_exactamente_lo_revisado"/> fija su texto entero. Las demás
    /// migraciones crean su política con <c>"columna" = (SELECT app_ctx_tenant_id())</c> o con el GUC suelto que la reescritura P6
    /// (<c>ReescrituraPoliticasContextoRls</c>) pasó a esa misma forma. Las lecturas partidas de
    /// <see cref="LecturasPartidasPorSujetoRevisadas"/>, cuya <c>aislamiento_tenant</c> es solo de INSERT, no van aquí:
    /// su WITH CHECK se compara con el de la muestra. Una entrada cuya política ya tiene la forma de la muestra, o ya
    /// no existe, pone en rojo <see cref="Toda_politica_aislamiento_tenant_tiene_la_forma_de_la_muestra_probada_bajo_runtime"/>.
    /// </summary>
    private static readonly Dictionary<string, (string Motivo, string Sql)> FormasDeAislamientoDistintasRevisadas = new()
    {
        ["GeneracionesFormularioCentroTec"] =
            ("solo se registra una copia del formulario a nombre de quien firma el contexto", AislamientoConAutor("GeneradoPorUsuarioId")),
        ["DevolucionesFormularioCentroTec"] =
            ("solo se devuelve un formulario a nombre de quien firma el contexto", AislamientoConAutor("SubidoPorUsuarioId")),
        ["MatricesConcurrenciaCentro"] =
            ("cada revisión de la matriz queda a nombre de quien firma el contexto", AislamientoConAutor("ConfiguradaPorUsuarioId")),
        ["ZonasTrabajoCentro"] =
            ("crear o cambiar una zona queda a nombre de quien firma el contexto", AislamientoConAutor("ModificadaPorUsuarioId")),
        ["TrabajosProgramadosCentro"] =
            ("programar o cambiar un trabajo queda a nombre de quien firma el contexto", AislamientoConAutor("ModificadoPorUsuarioId")),
        ["MedidasConcurrenciaCentro"] =
            ("una medida de coordinación se acuerda a nombre de quien firma el contexto", AislamientoConAutor("AcordadaPorUsuarioId")),
        ["PropuestasAvisoSuceso"] =
            ("la propuesta de aviso la escribe el sistema, con contexto firmado y sin usuario", """
                USING ("TenantId" = (SELECT public.app_ctx_tenant_id()))
                WITH CHECK ("TenantId" = (SELECT public.app_ctx_tenant_id())
                    AND (SELECT public.app_ctx_usuario_id()) IS NULL AND (SELECT public.app_ctx_valido()))
                """),
        ["PropuestasSubcontratacionTec"] =
            ("solo el Administrador del Tenant TEC lee sus propuestas, y las crea o retira a su nombre", """
                USING ("TenantId" = (SELECT public.app_ctx_tenant_id())
                    AND (SELECT public.app_es_administrador_del_tenant(public.app_ctx_usuario_id(), public.app_ctx_tenant_id())))
                WITH CHECK ("TenantId" = (SELECT public.app_ctx_tenant_id())
                    AND (SELECT public.app_es_administrador_del_tenant(public.app_ctx_usuario_id(), public.app_ctx_tenant_id()))
                    AND coalesce("RetiradaPorUsuarioId", "PropuestaPorUsuarioId") = (SELECT public.app_ctx_usuario_id()))
                """),
        ["ReglasDocumentalesPermisoCentro"] =
            ("cada revisión de la regla queda a nombre de quien firma el contexto", AislamientoConAutor("ConfiguradaPorUsuarioId")),
        ["CuestionariosInduccionCentro"] =
            ("cada revisión del cuestionario queda a nombre de quien firma el contexto", AislamientoConAutor("ConfiguradoPorUsuarioId")),
    };

    private static string AislamientoConAutor(string columna) => $"""
        USING ("TenantId" = (SELECT public.app_ctx_tenant_id()))
        WITH CHECK ("TenantId" = (SELECT public.app_ctx_tenant_id()) AND "{columna}" = (SELECT public.app_ctx_usuario_id()))
        """;

    /// <summary>
    /// Políticas cuyo texto entero se fija, no solo unos fragmentos: las formas distintas de <c>aislamiento_tenant</c> y las
    /// restrictivas de Inbound que exigen un autor o al sistema. <c>Sql</c> es lo que sigue a <c>ON tabla</c> en CREATE POLICY.
    /// </summary>
    private static IEnumerable<(string Tabla, string Politica, string Sql)> PoliticasFijadasPorTexto =>
        FormasDeAislamientoDistintasRevisadas.Select(f => (f.Key, PoliticaAislamiento, f.Value.Sql)).Concat(
        [
            ("ColaRevisionIdentidad", PoliticaAislamiento, LecturaCola),
            ("ObservacionesSombraInbound", "solo_sistema", """
                AS RESTRICTIVE FOR SELECT
                USING ((SELECT public.app_ctx_valido()) AND (SELECT public.app_ctx_usuario_id()) IS NULL)
                """),
            ("PublicacionesFormularioCentro", "publicar_con_actor", """
                AS RESTRICTIVE FOR INSERT TO cae_app_runtime
                WITH CHECK ((SELECT public.app_ctx_valido()) AND "PublicadaPorUsuarioId" = (SELECT public.app_ctx_usuario_id())
                    AND "RetiradaEnUtc" IS NULL AND "RetiradaPorUsuarioId" IS NULL)
                """),
            ("PublicacionesFormularioCentro", "retirar_con_actor", """
                AS RESTRICTIVE FOR UPDATE TO cae_app_runtime
                USING ((SELECT public.app_ctx_valido()) AND "RetiradaEnUtc" IS NULL)
                WITH CHECK ((SELECT public.app_ctx_valido()) AND "RetiradaEnUtc" IS NOT NULL
                    AND "RetiradaPorUsuarioId" = (SELECT public.app_ctx_usuario_id()))
                """),
        ]);

    /// <summary>
    /// Compara cada política de <see cref="PoliticasFijadasPorTexto"/> con la misma política creada de nuevo en una transacción
    /// que se deshace: orden, carácter, roles y las dos expresiones tal como las devuelve esta versión de PostgreSQL. Buscar
    /// fragmentos no basta: cambiar «autor = usuario firmado» por dos IS NOT NULL, o la columna del Tenant propietario por la
    /// de otro Tenant de la misma tabla, los conservaría.
    /// </summary>
    [Fact]
    public async Task Las_politicas_fijadas_por_texto_dicen_exactamente_lo_revisado()
    {
        await using var conexion = new NpgsqlConnection(_cadenaConexion);
        await conexion.OpenAsync();
        await using var transaccion = await conexion.BeginTransactionAsync();

        async Task<List<string>> DiferenciasAsync(IEnumerable<(string Tabla, string Politica, string Sql)> politicas)
        {
            var diferencias = new List<string>();
            foreach (var (tabla, politica, sql) in politicas)
            {
                await using var crear = new NpgsqlCommand($"CREATE POLICY referencia_revisada ON public.\"{tabla}\" {sql}", conexion, transaccion);
                await crear.ExecuteNonQueryAsync();

                async Task<string?> LeerAsync(string nombre)
                {
                    await using var leer = new NpgsqlCommand("""
                        SELECT concat_ws(E'\n', p.polcmd, p.polpermissive, p.polroles::text,
                                         'USING ' || coalesce(pg_get_expr(p.polqual, p.polrelid), '(ninguna)'),
                                         'WITH CHECK ' || coalesce(pg_get_expr(p.polwithcheck, p.polrelid), '(ninguna)'))
                          FROM pg_policy p JOIN pg_class c ON c.oid = p.polrelid
                         WHERE c.relnamespace = 'public'::regnamespace AND c.relname = @tabla AND p.polname = @nombre
                        """, conexion, transaccion);
                    leer.Parameters.AddWithValue("tabla", tabla);
                    leer.Parameters.AddWithValue("nombre", nombre);
                    return (string?)await leer.ExecuteScalarAsync();
                }

                var revisada = await LeerAsync("referencia_revisada");
                var real = await LeerAsync(politica);
                revisada.Should().NotBeNull("control: la referencia se crea y se lee");
                if (real != revisada)
                    diferencias.Add($"{tabla}.{politica}: revisada [{revisada}], en la base [{real ?? "no existe"}]");

                await using var quitar = new NpgsqlCommand($"DROP POLICY referencia_revisada ON public.\"{tabla}\"", conexion, transaccion);
                await quitar.ExecuteNonQueryAsync();
            }

            return diferencias;
        }

        (await DiferenciasAsync(PoliticasFijadasPorTexto)).Should().BeEmpty(
            "el texto revisado y el de la base tienen que ser el mismo: o se corrige la política en una migración, o se revisa " +
            "aquí el texto nuevo en el mismo commit");

        // Control del instrumento: las dos relajaciones que una búsqueda de fragmentos dejaría pasar salen como diferencia.
        (await DiferenciasAsync(
        [
            ("GeneracionesFormularioCentroTec", PoliticaAislamiento, """
                USING ("TenantId" = (SELECT public.app_ctx_tenant_id()))
                WITH CHECK ("TenantId" = (SELECT public.app_ctx_tenant_id())
                    AND "GeneradoPorUsuarioId" IS NOT NULL AND (SELECT public.app_ctx_usuario_id()) IS NOT NULL)
                """),
            ("GeneracionesFormularioCentroTec", PoliticaAislamiento,
                AislamientoConAutor("GeneradoPorUsuarioId").Replace("\"TenantId\"", "\"TenantTceId\"", StringComparison.Ordinal)),
        ])).Should().HaveCount(2);

        await transaccion.RollbackAsync();
    }

    /// <summary>
    /// <b>Inventario desde el modelo de EF entero</b>, no desde <see cref="EntidadConTenant"/>: toda tabla que lleva
    /// un Tenant, con el porqué. Una tabla entra si cumple una de estas condiciones:
    /// <list type="bullet">
    /// <item>es la raíz <c>Tenants</c>, cuyo <c>Id</c> es el Tenant propietario;</item>
    /// <item>su entidad hereda de <see cref="EntidadConTenant"/>;</item>
    /// <item>tiene una columna <c>uuid</c> cuyo nombre contiene <c>Tenant</c> (<c>TenantId</c>,
    /// <c>TenantPropietarioId</c>, <c>PropietarioTenantId</c>, <c>OperadorTenantId</c>, <c>TenantClienteId</c>,
    /// <c>TenantObjetivoId</c>...), que es como el modelo nombra cualquier referencia a un Tenant, o una columna
    /// <c>uuid[]</c> con <c>Tenant</c> en el nombre (<c>TenantsAfectados</c>), que enlaza varios a la vez;</item>
    /// <item>tiene una columna <c>uuid</c> llamada exactamente <c>UsuarioId</c>: la fila es de una cuenta, y la cuenta
    /// es de un Tenant propietario aunque la FK no esté declarada;</item>
    /// <item>tiene una FK a una tabla que ya está en el inventario, de forma transitiva: una hija sin columna de
    /// Tenant hereda el Tenant de su madre.</item>
    /// </list>
    /// La heurística por nombre es deliberadamente amplia: un falso positivo cuesta una línea de excepción con motivo;
    /// un falso negativo, una tabla sin RLS que nadie ve.
    ///
    /// <para>
    /// El modelo de EF solo ve las tablas que tienen entidad. Las que una migración crea solo por SQL
    /// (<c>ReservasAcuseBuzon</c>, <c>ContadoresTicketConversacion</c>) las añade
    /// <see cref="InventarioCompletoDeTablasConTenantAsync"/> desde el catálogo vivo, con las mismas reglas.
    /// </para>
    /// </summary>
    private static SortedDictionary<string, string> InventarioDeTablasConTenant(CaeManagerDbContext contexto)
    {
        static bool EsUuid(Microsoft.EntityFrameworkCore.Metadata.IProperty p) =>
            p.ClrType == typeof(Guid) || p.ClrType == typeof(Guid?);

        // Una colección primitiva de Guid se guarda como uuid[] (IncidentesSeguridadSospechados."TenantsAfectados").
        static bool EsListaDeUuid(Microsoft.EntityFrameworkCore.Metadata.IProperty p) =>
            p.ClrType != typeof(string) && typeof(IEnumerable<Guid>).IsAssignableFrom(p.ClrType);

        var tipos = contexto.Model.GetEntityTypes().Where(t => t.GetTableName() is not null).ToList();
        var inventario = new SortedDictionary<string, string>(StringComparer.Ordinal);

        foreach (var tipo in tipos)
        {
            var tabla = tipo.GetTableName()!;
            if (inventario.ContainsKey(tabla))
                continue;

            var columnaTenant = tipo.GetProperties()
                .Where(p => EsUuid(p) || EsListaDeUuid(p))
                .OrderBy(EsListaDeUuid)
                .Select(p => (Columna: p.GetColumnName(), EsLista: EsListaDeUuid(p)))
                .FirstOrDefault(c => c.Columna.Contains("Tenant", StringComparison.Ordinal));

            if (tipo.ClrType == typeof(global::CaeManager.Domain.Tenants.Tenant))
                inventario[tabla] = "raíz: su Id es el Tenant propietario";
            else if (typeof(EntidadConTenant).IsAssignableFrom(tipo.ClrType))
                inventario[tabla] = "hereda de EntidadConTenant";
            else if (columnaTenant.Columna is not null)
                inventario[tabla] = columnaTenant.EsLista ? $"columna {columnaTenant.Columna} (uuid[])" : $"columna {columnaTenant.Columna}";
            else if (tipo.GetProperties().Any(p => EsUuid(p) && p.GetColumnName() == "UsuarioId"))
                inventario[tabla] = "columna UsuarioId: la fila es de una cuenta";
        }

        // Cierre transitivo por FK: hasta que una vuelta no añada ninguna tabla.
        bool anadida;
        do
        {
            anadida = false;
            foreach (var tipo in tipos)
            {
                var tabla = tipo.GetTableName()!;
                if (inventario.ContainsKey(tabla))
                    continue;

                var madre = tipo.GetForeignKeys()
                    .Select(fk => fk.PrincipalEntityType.GetTableName())
                    .FirstOrDefault(principal => principal is not null && principal != tabla && inventario.ContainsKey(principal));
                if (madre is null)
                    continue;

                inventario[tabla] = $"FK a {madre}";
                anadida = true;
            }
        } while (anadida);

        return inventario;
    }

    /// <summary>
    /// <see cref="InventarioDeTablasConTenant"/> unido al <b>catálogo vivo</b> de <c>public</c>, con las mismas reglas:
    /// la raíz <c>Tenants</c>, toda tabla con una columna <c>uuid</c> o <c>uuid[]</c> cuyo nombre contiene <c>Tenant</c>, o una <c>uuid</c> que se llama
    /// exactamente <c>UsuarioId</c> (<c>information_schema.columns</c>), y el cierre transitivo por las FK que declara
    /// la base (<c>pg_constraint</c>, <c>contype = 'f'</c>), que parte ya de la unión: una tabla creada por SQL que
    /// cuelga de una entidad de EF entra igual que una que cuelga de otra tabla SQL. Las particiones quedan fuera: la
    /// RLS que cuenta es la de su tabla madre, que sí entra, y los roles de la aplicación no tienen privilegios sobre
    /// ellas (<c>app_particion_eventos_proteger</c>).
    ///
    /// <para>
    /// <c>ColumnaTenant</c> es, por tabla, la columna de Tenant que detecta el catálogo: <c>TenantId</c> si la tiene y,
    /// si no, la primera <c>uuid</c> cuyo nombre contiene <c>Tenant</c>. No la tienen las tablas que entran solo por
    /// <c>UsuarioId</c>, por FK o por ser la raíz, ni las que solo tienen una columna de Tenant <c>uuid[]</c>:
    /// <c>"col" = app_ctx_tenant_id()</c> no aísla un array, así que esas van en
    /// <see cref="TablasConTenantDePoliticaPropia"/> con el test que fija su política.
    /// </para>
    /// </summary>
    private async Task<(SortedDictionary<string, string> Inventario, Dictionary<string, string> ColumnaTenant)> InventarioCompletoDeTablasConTenantAsync(
        CaeManagerDbContext contexto)
    {
        var inventario = InventarioDeTablasConTenant(contexto);
        var columnaTenant = new Dictionary<string, string>(StringComparer.Ordinal);
        var madres = new List<(string Hija, string Madre)>();

        await using var conexion = new NpgsqlConnection(_cadenaConexion);
        await conexion.OpenAsync();

        await using (var comando = conexion.CreateCommand())
        {
            comando.CommandText = @"
SELECT c.relname,
       tenant.columna,
       tenant.es_lista,
       EXISTS (SELECT 1
                 FROM information_schema.columns col
                WHERE col.table_schema = 'public' AND col.table_name = c.relname AND col.data_type = 'uuid'
                  AND col.column_name = 'UsuarioId')
FROM pg_class c
JOIN pg_namespace n ON n.oid = c.relnamespace
LEFT JOIN LATERAL (
    SELECT col.column_name::text AS columna, col.udt_name::text = '_uuid' AS es_lista
      FROM information_schema.columns col
     WHERE col.table_schema = 'public' AND col.table_name = c.relname
       AND (col.data_type = 'uuid' OR col.udt_name::text = '_uuid')
       AND strpos(col.column_name, 'Tenant') > 0
     ORDER BY col.udt_name::text = '_uuid', col.column_name <> 'TenantId', col.ordinal_position
     LIMIT 1) tenant ON true
WHERE n.nspname = 'public' AND c.relkind IN ('r', 'p') AND NOT c.relispartition;";

            await using var lector = await comando.ExecuteReaderAsync();
            while (await lector.ReadAsync())
            {
                var tabla = lector.GetString(0);
                var columna = lector.IsDBNull(1) ? null : lector.GetString(1);
                var esLista = !lector.IsDBNull(2) && lector.GetBoolean(2);

                // Una columna uuid[] enlaza Tenants, pero "col" = app_ctx_tenant_id() no la aísla: la tabla entra en el
                // inventario y su política la fija TablasConTenantDePoliticaPropia, no aislamiento_tenant.
                if (columna is not null && !esLista)
                    columnaTenant[tabla] = columna;

                if (inventario.ContainsKey(tabla))
                    continue;

                if (tabla == "Tenants")
                    inventario[tabla] = "raíz: su Id es el Tenant propietario (visto en el catálogo)";
                else if (columna is not null)
                    inventario[tabla] = esLista
                        ? $"columna {columna} uuid[] (vista solo en el catálogo)"
                        : $"columna {columna} (vista solo en el catálogo)";
                else if (lector.GetBoolean(3))
                    inventario[tabla] = "columna UsuarioId: la fila es de una cuenta (vista solo en el catálogo)";
            }
        }

        await using (var comando = conexion.CreateCommand())
        {
            comando.CommandText = @"
SELECT hija.relname, madre.relname
FROM pg_constraint k
JOIN pg_class hija ON hija.oid = k.conrelid
JOIN pg_namespace nh ON nh.oid = hija.relnamespace
JOIN pg_class madre ON madre.oid = k.confrelid
JOIN pg_namespace nm ON nm.oid = madre.relnamespace
WHERE k.contype = 'f' AND nh.nspname = 'public' AND nm.nspname = 'public'
  AND hija.relkind IN ('r', 'p') AND NOT hija.relispartition;";

            await using var lector = await comando.ExecuteReaderAsync();
            while (await lector.ReadAsync())
                madres.Add((lector.GetString(0), lector.GetString(1)));
        }

        // Cierre transitivo por las FK de la base: hasta que una vuelta no añada ninguna tabla.
        bool anadida;
        do
        {
            anadida = false;
            foreach (var (hija, madre) in madres)
            {
                if (hija == madre || inventario.ContainsKey(hija) || !inventario.ContainsKey(madre))
                    continue;

                inventario[hija] = $"FK a {madre} (vista solo en el catálogo)";
                anadida = true;
            }
        } while (anadida);

        return (inventario, columnaTenant);
    }

    /// <summary>
    /// Una tabla creada fuera del modelo en la base desechable tiene que aparecer en el mismo diagnóstico
    /// que se usa en el barrido completo. El segundo pase distingue la falta de RLS de la falta de una política.
    /// </summary>
    [Fact]
    public async Task El_barrido_detecta_una_tabla_nueva_con_Tenant_sin_RLS()
    {
        await using var contexto = CrearContexto();
        await contexto.Database.ExecuteSqlRawAsync("""CREATE TABLE public."PruebaSinRls" ("TenantId" uuid NOT NULL)""");
        var (inventario, _) = await InventarioCompletoDeTablasConTenantAsync(contexto);
        var estado = await LeerEstadoRlsAsync(inventario.Keys);
        estado.Should().ContainKey("PruebaSinRls");
        TablasSinRls(inventario, estado).Should().Contain(t => t.StartsWith("PruebaSinRls (", StringComparison.Ordinal));

        await contexto.Database.ExecuteSqlRawAsync("""ALTER TABLE public."PruebaSinRls" ENABLE ROW LEVEL SECURITY""");
        estado = await LeerEstadoRlsAsync(inventario.Keys);
        TablasSinRls(inventario, estado).Should().NotContain(t => t.StartsWith("PruebaSinRls (", StringComparison.Ordinal));
    }

    private static List<string> TablasSinRls(
        SortedDictionary<string, string> inventario,
        Dictionary<string, (bool Habilitado, bool Forzado, List<PoliticaRls> Politicas)> estado) =>
        inventario.Keys
            .Where(t => (!estado.TryGetValue(t, out var e) || !e.Habilitado) && !TablasConTenantSinRlsPendientes.ContainsKey(t))
            .Select(t => $"{t} ({inventario[t]})")
            .ToList();

    /// <summary>
    /// El barrido que cierra el hueco de los dos de arriba y del de abajo: <see cref="Toda_entidad_con_TenantId_del_modelo_tiene_RLS_activo_forzado_y_con_la_politica_de_aislamiento"/>
    /// parte de <see cref="EntidadConTenant"/>, y <see cref="Toda_tabla_con_RLS_lleva_FORCE_salvo_las_excepciones_con_su_camino"/>
    /// parte de las tablas que ya tienen RLS, así que una tabla nueva fuera de esa jerarquía y sin RLS no la veía
    /// ninguno. Este parte del modelo entero y del catálogo vivo (<see cref="InventarioCompletoDeTablasConTenantAsync"/>):
    /// toda tabla que lleva un Tenant tiene RLS y FORCE, o RLS sin FORCE con su camino en <see cref="TablasConRlsSinForce"/>,
    /// o está en <see cref="TablasConTenantSinRlsPendientes"/> con su motivo. Aquí solo se exige que exista la segunda
    /// línea de defensa; qué política tiene cada tabla lo fijan
    /// <see cref="Toda_tabla_con_Tenant_sin_categoria_se_aisla_por_su_columna_o_esta_clasificada_con_motivo"/> y los
    /// tests de cada categoría.
    /// </summary>
    [Fact]
    public async Task Toda_tabla_del_modelo_que_lleva_Tenant_tiene_RLS_y_FORCE_o_una_excepcion_con_motivo()
    {
        await using var contexto = CrearContexto();
        var deEf = InventarioDeTablasConTenant(contexto);
        var inventario = (await InventarioCompletoDeTablasConTenantAsync(contexto)).Inventario;

        var deEntidadConTenant = contexto.Model.GetEntityTypes()
            .Where(t => typeof(EntidadConTenant).IsAssignableFrom(t.ClrType))
            .Select(t => t.GetTableName())
            .Where(nombre => nombre is not null)
            .Select(nombre => nombre!)
            .ToList();

        var estado = await LeerEstadoRlsAsync(inventario.Keys);

        var sinRls = TablasSinRls(inventario, estado);

        var sinForce = inventario.Keys
            .Where(t => estado.TryGetValue(t, out var e) && e.Habilitado && !e.Forzado && !TablasConRlsSinForce.ContainsKey(t))
            .Select(t => $"{t} ({inventario[t]})")
            .ToList();

        var pendientesQueYaNoAplican = TablasConTenantSinRlsPendientes.Keys
            .Where(t => !inventario.ContainsKey(t) || (estado.TryGetValue(t, out var e) && e.Habilitado))
            .OrderBy(t => t, StringComparer.Ordinal)
            .ToList();

        using var _ = new AssertionScope();

        // Control del instrumento: el inventario contiene todo lo que ya cubría el barrido por EntidadConTenant y, además,
        // tablas que solo alcanzan la columna equivalente, la FK o la raíz. Si dejara de verlas, compararía contra menos.
        inventario.Keys.Should().Contain(deEntidadConTenant).And.Contain(
            ["Tenants", "AspNetUsers", "AspNetUserClaims", "ReclamacionesBuzonIntegracion", "DelegacionesTenant",
             "AsignacionesOperadorDelegado", "TenantsAlcanzadosPorConcesion"],
            "el inventario parte del modelo entero: raíz, columnas equivalentes a TenantId y FK a tablas con Tenant");
        inventario.Count.Should().BeGreaterThan(deEntidadConTenant.Distinct().Count());
        deEf.Keys.Should().Contain(["IncidentesSeguridadSospechados", "TransicionesIncidenteSeguridad"],
            "TenantsAfectados es una columna de Tenant uuid[] y la transición cuelga de su incidente por FK: si el modelo " +
            "dejara de verla, una tabla que enlaza Tenants por un array saldría del inventario");

        // Y del catálogo: lo que ve el modelo lo ve también la unión, y además las tablas que una migración crea solo
        // por SQL, sin entidad de EF. Si la consulta al catálogo dejara de verlas, el inventario volvería a ser solo EF.
        inventario.Keys.Should().Contain(deEf.Keys);
        deEf.Keys.Should().NotContain(["ReservasAcuseBuzon", "ContadoresTicketConversacion"],
            "son tablas creadas solo por SQL: si el modelo las viera, este control dejaría de probar la mitad del catálogo");
        inventario.Keys.Should().Contain(["ReservasAcuseBuzon", "ContadoresTicketConversacion"],
            "tablas con TenantId creadas solo por SQL en una migración: las ve el catálogo, no el modelo");

        inventario.Keys.Should().NotIntersectWith(CatalogoBaseDePlataformaSinRls.Keys,
            "una tabla del catálogo base es global: si un día enlaza un Tenant, deja de serlo y necesita RLS");

        string.Join(", ", sinRls).Should().BeEmpty(
            "estas tablas llevan un Tenant (columna, FK o raíz) y no tienen RLS: falta su ENABLE y FORCE ROW LEVEL " +
            "SECURITY con su política en una migración, o, si es deuda conocida, su entrada en " +
            "TablasConTenantSinRlsPendientes con el motivo, en el mismo commit");

        string.Join(", ", sinForce).Should().BeEmpty(
            "estas tablas llevan un Tenant y tienen RLS sin FORCE: o les falta el FORCE, o tienen un camino que conecta " +
            "como propietario y entonces van en TablasConRlsSinForce con ese camino");

        string.Join(", ", pendientesQueYaNoAplican).Should().BeEmpty(
            "estas entradas de TablasConTenantSinRlsPendientes ya no describen la base (la tabla tiene RLS o ha salido " +
            "del inventario): retíralas en el commit que lo arregla");

        TablasConTenantSinRlsPendientes.Should().NotContain(
            e => string.IsNullOrWhiteSpace(e.Value),
            "una tabla con Tenant sin RLS es una decisión de seguridad, y sin motivo escrito nadie podrá revisarla");
    }

    /// <summary>
    /// El test de arriba solo exige RLS y FORCE: una tabla del inventario con RLS y una política <c>USING (true)</c>
    /// lo pasaría. Este fija la política de las que no tienen categoría con nombre. Toda tabla del inventario que no
    /// sea de <see cref="EntidadConTenant"/> (la fija
    /// <see cref="Toda_entidad_con_TenantId_del_modelo_tiene_RLS_activo_forzado_y_con_la_politica_de_aislamiento"/>),
    /// ni de <see cref="CatalogosGlobalesProtegidos"/>, <see cref="CatalogosDePrivilegio"/> o
    /// <see cref="LecturasPartidasPorSujetoRevisadas"/>, ni esté en <see cref="TablasConTenantSinRlsPendientes"/>, tiene
    /// <c>aislamiento_tenant</c> PERMISSIVE para todas las órdenes sobre la columna de Tenant que detecta el catálogo, con
    /// USING y WITH CHECK sin disyunciones y que mencionan esa columna y <c>app_ctx_tenant_id()</c>, y ninguna otra
    /// política que no esté revisada en <see cref="PoliticasRestrictivasRevisadas"/> o
    /// <see cref="LecturasDePlataformaRevisadas"/>; o está en <see cref="TablasConTenantDePoliticaPropia"/> con el test
    /// que fija su política y el motivo. Que la expresión dice lo mismo que la probada bajo runtime lo fija
    /// <see cref="Toda_politica_aislamiento_tenant_tiene_la_forma_de_la_muestra_probada_bajo_runtime"/>.
    /// </summary>
    [Fact]
    public async Task Toda_tabla_con_Tenant_sin_categoria_se_aisla_por_su_columna_o_esta_clasificada_con_motivo()
    {
        await using var contexto = CrearContexto();
        var (inventario, columnaTenant) = await InventarioCompletoDeTablasConTenantAsync(contexto);

        var deEntidadConTenant = contexto.Model.GetEntityTypes()
            .Where(t => typeof(EntidadConTenant).IsAssignableFrom(t.ClrType))
            .Select(t => t.GetTableName())
            .Where(nombre => nombre is not null)
            .Select(nombre => nombre!)
            .ToHashSet(StringComparer.Ordinal);

        var conCategoria = CatalogosGlobalesProtegidos
            .Concat(CatalogosDePrivilegio)
            .Concat(LecturasPartidasPorSujetoRevisadas.Keys)
            .ToHashSet(StringComparer.Ordinal);

        var estado = await LeerEstadoRlsAsync(inventario.Keys);

        var filtro = await FiltroRevisadoDeLaColaAsync();
        string? Discrepancia(string tabla)
        {
            if (!estado.TryGetValue(tabla, out var e) || !e.Habilitado)
                return "sin RLS";
            if (!columnaTenant.TryGetValue(tabla, out var columna))
                return "sin columna de Tenant propia (entra por FK, por UsuarioId, por una columna uuid[] o es la raíz)";

            // Los disparadores mantienen los contadores y cortes sin conceder acceso directo.
            // Una sola política en una de esas tablas o la pérdida de FORCE es una discrepancia.
            if (tabla is "CortesRevisionIdentidad" or "GeneracionesCarne" or "GeneracionesIdentidad")
                return columna == "TenantId" && e.Forzado && e.Politicas.Count == 0
                    ? null : "la tabla interna de identidad exige RLS forzada sin políticas";
            if (tabla == "ColaRevisionIdentidad")
                return columna == "TenantId" && e.Forzado && e.Politicas is [var lectura] && EsLecturaDeLaCola(filtro, lectura)
                    ? null : "la cola exige RLS forzada y solo SELECT de cae_app_runtime sobre el Tenant propietario";

            var aislamiento = e.Politicas.FirstOrDefault(p => p.Nombre == PoliticaAislamiento);
            if (aislamiento is null)
                return $"sin {PoliticaAislamiento}";
            if (!aislamiento.Permisiva || aislamiento.Comando != '*')
                return $"{PoliticaAislamiento} {(aislamiento.Permisiva ? "PERMISSIVE" : "RESTRICTIVE")} con comando {aislamiento.Comando}";
            if (!InspeccionTextoPoliticaRls.MencionaElAislamiento(aislamiento.Using, columna)
                || !InspeccionTextoPoliticaRls.MencionaElAislamiento(aislamiento.WithCheck, columna)
                || InspeccionTextoPoliticaRls.TieneDisyuncion(aislamiento.Using)
                || InspeccionTextoPoliticaRls.TieneDisyuncion(aislamiento.WithCheck))
                return $"{PoliticaAislamiento} no aísla por \"{columna}\" → USING {aislamiento.Using ?? "(ninguna)"} / " +
                       $"WITH CHECK {aislamiento.WithCheck ?? "(ninguna)"}";

            // Una PERMISSIVE de más se combina con OR: un USING (true) al lado de aislamiento_tenant abriría la tabla.
            var deMas = e.Politicas
                .Where(p => p.Nombre != PoliticaAislamiento && !EsRestrictivaRevisada(tabla, p) && !EsLecturaDePlataformaRevisada(tabla, p))
                .Select(p => p.Permisiva ? p.Nombre : $"{p.Nombre} RESTRICTIVE")
                .ToList();
            return deMas.Count == 0 ? null : $"políticas sin revisar: {string.Join(", ", deMas)}";
        }

        var sinAislamiento = inventario.Keys
            .Where(t => !deEntidadConTenant.Contains(t)
                        && !conCategoria.Contains(t)
                        && !TablasConTenantSinRlsPendientes.ContainsKey(t)
                        && !TablasConTenantDePoliticaPropia.ContainsKey(t))
            .Select(t => (Tabla: t, Discrepancia: Discrepancia(t)))
            .Where(x => x.Discrepancia is not null)
            .Select(x => $"{x.Tabla} ({inventario[x.Tabla]}): {x.Discrepancia}")
            .ToList();

        var clasificacionesQueYaNoAplican = TablasConTenantDePoliticaPropia.Keys
            .Where(t => !inventario.ContainsKey(t) || Discrepancia(t) is null)
            .OrderBy(t => t, StringComparer.Ordinal)
            .ToList();

        using var _ = new AssertionScope();

        // Control del instrumento: el catálogo detecta la columna de Tenant aunque no se llame TenantId, y prefiere
        // TenantId cuando hay varias. Si no la viera, todas las tablas caerían en «sin columna de Tenant propia».
        columnaTenant.Should().Contain("ReclamacionesBuzonIntegracion", "TenantPropietarioId")
            .And.Contain("ReservasAcuseBuzon", "TenantId")
            .And.Contain("MacrosRespuesta", "TenantId");
        inventario.Should().ContainKey("IncidentesSeguridadSospechados",
            "el catálogo ve también la columna de Tenant uuid[] TenantsAfectados");
        columnaTenant.Should().NotContainKey("IncidentesSeguridadSospechados",
            "una columna uuid[] no admite \"col\" = app_ctx_tenant_id(): no es la columna por la que se exige aislamiento_tenant");

        string.Join(" | ", sinAislamiento).Should().BeEmpty(
            "estas tablas llevan un Tenant, tienen RLS y no son de ninguna categoría con nombre, pero su política no es " +
            $"'{PoliticaAislamiento}' sobre su columna de Tenant (PERMISSIVE, todas las órdenes, USING y WITH CHECK sin " +
            "disyunciones) o tienen otra política sin revisar: o se corrige la política en una migración, o la tabla va " +
            "en TablasConTenantDePoliticaPropia con el test que fija su política y el motivo, en el mismo commit");

        string.Join(", ", clasificacionesQueYaNoAplican).Should().BeEmpty(
            "estas entradas de TablasConTenantDePoliticaPropia ya no describen la base (la tabla se aísla por su columna " +
            "de Tenant o ha salido del inventario): retíralas en el commit que lo cambia");

        TablasConTenantDePoliticaPropia.Keys.Should().NotIntersectWith(deEntidadConTenant,
            "una entidad con TenantId la fija el test de EntidadConTenant, que exige aislamiento_tenant: no puede tener " +
            "política propia a la vez");
        TablasConTenantDePoliticaPropia.Keys.Should().NotIntersectWith(conCategoria);
        TablasConTenantDePoliticaPropia.Keys.Should().NotIntersectWith(TablasConTenantSinRlsPendientes.Keys);
        TablasConTenantDePoliticaPropia.Should().NotContain(
            e => string.IsNullOrWhiteSpace(e.Value.Motivo) || string.IsNullOrWhiteSpace(e.Value.Test),
            "una tabla con Tenant que no se aísla por su columna es una decisión de seguridad: sin el test que la fija " +
            "y sin motivo escrito nadie podrá revisarla");
    }

    /// <summary>
    /// <see cref="PoliticaAislamientoTenantBajoRuntimeTests"/> prueba con SQL real bajo <c>cae_app_runtime</c> que
    /// <c>aislamiento_tenant</c> filtra, pero solo sobre su muestra de cuatro tablas; las demás solo pasaban por
    /// <c>InspeccionTextoPoliticaRls.MencionaElAislamiento</c>, que una expresión relajada que conserve
    /// los fragmentos también cumple (<c>COALESCE(app_ctx_tenant_id(), "TenantId")</c>, por ejemplo). Aquí se fija la
    /// equivalencia por forma: para <b>toda</b> política <c>aislamiento_tenant</c> de <c>public</c>, con
    /// <c>pg_get_expr</c> de su USING y su WITH CHECK y el nombre de la columna de Tenant sustituido por un marcador
    /// (<see cref="InspeccionTextoPoliticaRls.NormalizarColumnaDeTenant"/>), el carácter permisivo, la orden, los roles y
    /// las dos expresiones coinciden con los de una tabla de la muestra. Las lecturas partidas de
    /// <see cref="LecturasPartidasPorSujetoRevisadas"/> tienen <c>aislamiento_tenant</c> solo de INSERT, sin USING, y su
    /// WITH CHECK coincide con el de la muestra. Las formas distintas van en <see cref="FormasDeAislamientoDistintasRevisadas"/>.
    /// No se compara contra un texto escrito aquí, sino contra lo que PostgreSQL devuelve para la muestra: una versión
    /// mayor que reescriba el texto lo reescribe igual en las dos mitades.
    /// </summary>
    [Fact]
    public async Task Toda_politica_aislamiento_tenant_tiene_la_forma_de_la_muestra_probada_bajo_runtime()
    {
        var tablasConAislamiento = new List<string>();
        // El inventario no lista las particiones: su columna de Tenant propietario es la de su tabla madre.
        var madre = new Dictionary<string, string>(StringComparer.Ordinal);
        await using (var conexion = new NpgsqlConnection(_cadenaConexion))
        {
            await conexion.OpenAsync();
            await using var comando = conexion.CreateCommand();
            comando.CommandText = @"
SELECT DISTINCT c.relname, raiz.relname
FROM pg_policy p
JOIN pg_class c ON c.oid = p.polrelid
JOIN pg_namespace n ON n.oid = c.relnamespace
JOIN pg_class raiz ON raiz.oid = coalesce(pg_partition_root(c.oid)::oid, c.oid)
WHERE n.nspname = 'public' AND p.polname = @politica;";
            comando.Parameters.AddWithValue("politica", PoliticaAislamiento);
            await using var lector = await comando.ExecuteReaderAsync();
            while (await lector.ReadAsync())
            {
                tablasConAislamiento.Add(lector.GetString(0));
                madre[lector.GetString(0)] = lector.GetString(1);
            }
        }

        var muestra = PoliticaAislamientoTenantBajoRuntimeTests.Muestra.Keys.ToList();
        var estado = await LeerEstadoRlsAsync(tablasConAislamiento.Union(muestra).ToList());

        static (bool Permisiva, char Comando, string Roles, string? Using, string? WithCheck) Forma(PoliticaRls p) =>
            (p.Permisiva, p.Comando, string.Join(",", p.Roles ?? []),
             InspeccionTextoPoliticaRls.NormalizarColumnaDeTenant(p.Using),
             InspeccionTextoPoliticaRls.NormalizarColumnaDeTenant(p.WithCheck));

        PoliticaRls? AislamientoDe(string tabla) =>
            estado.TryGetValue(tabla, out var e) ? e.Politicas.FirstOrDefault(p => p.Nombre == PoliticaAislamiento) : null;

        var canonicas = muestra
            .Select(AislamientoDe)
            .Where(p => p is not null)
            .Select(p => Forma(p!))
            .ToHashSet();

        var filtro = await FiltroRevisadoDeLaColaAsync();
        bool TieneLaForma(string tabla, PoliticaRls politica)
        {
            var forma = Forma(politica);
            if (tabla == "ColaRevisionIdentidad")
                return EsLecturaDeLaCola(filtro, politica);
            return LecturasPartidasPorSujetoRevisadas.ContainsKey(tabla)
                ? forma.Permisiva && forma.Comando == 'a' && forma.Using is null
                  && canonicas.Any(c => c.Roles == forma.Roles && c.WithCheck == forma.WithCheck)
                : canonicas.Contains(forma);
        }

        var distintas = tablasConAislamiento
            .Where(t => !FormasDeAislamientoDistintasRevisadas.ContainsKey(t))
            .Select(t => (Tabla: t, Politica: AislamientoDe(t)!))
            .Where(x => !TieneLaForma(x.Tabla, x.Politica))
            .OrderBy(x => x.Tabla, StringComparer.Ordinal)
            .Select(x => $"{x.Tabla} → {Forma(x.Politica)}")
            .ToList();

        var revisadasQueYaNoAplican = FormasDeAislamientoDistintasRevisadas.Keys
            .Where(t => AislamientoDe(t) is not { } p || TieneLaForma(t, p))
            .OrderBy(t => t, StringComparer.Ordinal)
            .ToList();

        // NormalizarColumnaDeTenant borra el nombre de la columna: hay que exigir aparte que sea la del Tenant propietario y no
        // la de otro Tenant de la misma tabla (TenantTceId, TenantOrigenId...).
        await using var contexto = CrearContexto();
        var (_, columnaTenant) = await InventarioCompletoDeTablasConTenantAsync(contexto);
        var porOtraColumna = tablasConAislamiento
            .Where(t => !columnaTenant.TryGetValue(madre[t], out var columna)
                        || new[] { AislamientoDe(t)!.Using, AislamientoDe(t)!.WithCheck }
                            .Any(e => e is not null && !InspeccionTextoPoliticaRls.MencionaElAislamiento(e, columna)))
            .OrderBy(t => t, StringComparer.Ordinal)
            .ToList();

        using var _ = new AssertionScope();

        string.Join(", ", porOtraColumna).Should().BeEmpty(
            $"'{PoliticaAislamiento}' tiene que comparar la columna del Tenant propietario, no la de otro Tenant de la tabla");
        // Control del instrumento: la muestra tiene su política y cada forma canónica es la que la prueba de runtime da
        // por buena — PERMISSIVE, todas las órdenes, USING y WITH CHECK sobre la columna de Tenant contra
        // app_ctx_tenant_id(), sin disyunciones. Si la muestra se relajara, este test compararía contra la relajación;
        // la prueba de runtime se pondría roja, y esto también.
        muestra.Where(t => AislamientoDe(t) is null).Should().BeEmpty(
            $"toda tabla de la muestra de runtime tiene que tener '{PoliticaAislamiento}'");
        canonicas.Should().NotBeEmpty();
        foreach (var canonica in canonicas)
        {
            canonica.Permisiva.Should().BeTrue();
            canonica.Comando.Should().Be('*');
            foreach (var expresion in new[] { canonica.Using, canonica.WithCheck })
            {
                expresion.Should().NotBeNull();
                expresion!.Should().Contain(InspeccionTextoPoliticaRls.MarcadorColumnaTenant).And.Contain("app_ctx_tenant_id()")
                    .And.NotContain("current_setting(");
                InspeccionTextoPoliticaRls.TieneDisyuncion(expresion).Should().BeFalse();
            }
        }

        tablasConAislamiento.Should().Contain(muestra).And.HaveCountGreaterThan(muestra.Count,
            "si el barrido no encontrara más políticas que las de la muestra, compararía contra nada");

        string.Join(" | ", distintas).Should().BeEmpty(
            $"estas políticas '{PoliticaAislamiento}' no tienen la forma de la muestra probada bajo cae_app_runtime " +
            $"(PoliticaAislamientoTenantBajoRuntimeTests), con la columna de Tenant sustituida: formas canónicas " +
            $"[{string.Join(" ; ", canonicas)}]. O se corrige la política en una migración, o la forma distinta va en " +
            "FormasDeAislamientoDistintasRevisadas con su motivo, en el mismo commit");

        string.Join(", ", revisadasQueYaNoAplican).Should().BeEmpty(
            "estas entradas de FormasDeAislamientoDistintasRevisadas ya no describen la base (la política tiene la forma " +
            "de la muestra o no existe): retíralas en el commit que lo cambia");

        FormasDeAislamientoDistintasRevisadas.Should().NotContain(
            e => string.IsNullOrWhiteSpace(e.Value.Motivo),
            "una forma de aislamiento distinta de la probada bajo runtime es una decisión de seguridad, y sin motivo " +
            "escrito nadie podrá revisarla");
    }

    [Fact]
    public async Task Toda_entidad_con_TenantId_del_modelo_tiene_RLS_activo_forzado_y_con_la_politica_de_aislamiento()
    {
        await using var contexto = CrearContexto();

        var tablasDelModelo = contexto.Model.GetEntityTypes()
            .Where(t => typeof(EntidadConTenant).IsAssignableFrom(t.ClrType))
            .Select(t => t.GetTableName())
            .Where(nombre => nombre is not null)
            .Select(nombre => nombre!)
            .Distinct()
            .OrderBy(nombre => nombre)
            .ToList();

        tablasDelModelo.Should().NotBeEmpty(
            "si el modelo dejara de exponer entidades con TenantId, este test estaría comparando dos listas vacías");

        var exigidas = tablasDelModelo.Where(t => !ExcepcionesDocumentadas.ContainsKey(t)).ToList();
        var estado = await LeerEstadoRlsAsync(exigidas);

        var sinRls = exigidas.Where(t => !estado.TryGetValue(t, out var e) || !e.Habilitado).ToList();
        var conRls = exigidas.Where(t => estado.TryGetValue(t, out var e) && e.Habilitado).ToList();

        var sinForzar = conRls.Where(t => !estado[t].Forzado).ToList();
        var sinLaPolitica = conRls.Where(t => !estado[t].Politicas.Any(p => p.Nombre == PoliticaAislamiento)).ToList();

        // Una política PERMISSIVE de más no restringe: se combina con OR con las
        // demás, así que ensancha el acceso. Es exactamente el "accidentalmente
        // demasiado permisiva" que un recuento de políticas no vería.
        var conPoliticasDeMas = conRls
            .Where(t => estado[t].Politicas.Any(p => p.Nombre != PoliticaAislamiento && !EsRestrictivaRevisada(t, p) && !EsLecturaDePlataformaRevisada(t, p) && !EsLecturaPartidaRevisada(t, p)))
            .Select(t => $"{t} ({string.Join("+", estado[t].Politicas.Where(p => p.Nombre != PoliticaAislamiento && !EsRestrictivaRevisada(t, p) && !EsLecturaDePlataformaRevisada(t, p) && !EsLecturaPartidaRevisada(t, p)).Select(p => p.Permisiva ? p.Nombre : $"{p.Nombre} RESTRICTIVE sin revisar"))})")
            .ToList();

        // Cada lectura partida revisada tiene en la base exactamente las políticas que la lista fija, todas
        // PERMISSIVE, con su orden, sus roles y su expresión, y aislamiento_tenant solo de INSERT.
        var lecturasPartidasQueNoDicenLoQueToca = LecturasPartidasPorSujetoRevisadas
            .SelectMany(r => DiscrepanciasDeLecturaPartida(
                r.Key, r.Value.Politicas, estado.TryGetValue(r.Key, out var e) ? e.Politicas : []))
            .ToList();

        // La lista de revisadas no es solo una lista blanca: cada entrada
        // afirma que la política existe, es restrictiva y sigue ahí.
        var restrictivasAusentes = PoliticasRestrictivasRevisadas
            .Where(r => !estado.TryGetValue(r.Tabla, out var e)
                        || !e.Politicas.Any(p => p.Nombre == r.Politica && !p.Permisiva))
            .Select(r => $"{r.Tabla}.{r.Politica}")
            .ToList();

        var restrictivasQueNoDicenLoQueToca = PoliticasRestrictivasRevisadas
            .Select(r => (Revisada: r, Politica: estado.TryGetValue(r.Tabla, out var e)
                ? e.Politicas.FirstOrDefault(p => p.Nombre == r.Politica)
                : null))
            .Where(x => x.Politica is not null
                        && (x.Politica.Comando != x.Revisada.Comando
                            || !x.Revisada.Menciona.All(m => (x.Revisada.Comando == 'a' || (x.Politica.Using ?? "").Contains(m, StringComparison.Ordinal))
                                                          && (x.Politica.WithCheck ?? "").Contains(m, StringComparison.Ordinal))
                            || !x.Revisada.SoloUsing.All(m => (x.Politica.Using ?? "").Contains(m, StringComparison.Ordinal))
                            || !x.Revisada.SoloWithCheck.All(m => (x.Politica.WithCheck ?? "").Contains(m, StringComparison.Ordinal))
                            // Ninguna lleva disyunciones: un "... OR true" conservaría
                            // los fragmentos y dejaría de restringir. Que restringe de verdad lo
                            // prueban los tests de runtime (TareasAsistenteRlsRuntimeTests,
                            // ContactosSeguridadTenantBajoRuntimeTests); esto solo cierra la
                            // reescritura más barata.
                            || InspeccionTextoPoliticaRls.TieneDisyuncion(x.Politica.Using) || InspeccionTextoPoliticaRls.TieneDisyuncion(x.Politica.WithCheck)))
            .Select(x => $"{x.Revisada.Tabla}.{x.Revisada.Politica} → USING {x.Politica!.Using ?? "(ninguna)"} / WITH CHECK {x.Politica.WithCheck ?? "(ninguna)"}")
            .ToList();

        // Cada lectura de Plataforma revisada existe y solo abre la lectura, con la concesión
        // AdminPlataforma global sobre el contexto firmado.
        var lecturasDePlataformaQueNoDicenLoQueToca = LecturasDePlataformaRevisadas
            .Select(r => (r.Key, r.Value.Politica, Politica: estado.TryGetValue(r.Key, out var e)
                ? e.Politicas.FirstOrDefault(p => p.Nombre == r.Value.Politica)
                : null))
            .Where(x => x.Politica is null
                        || !x.Politica.Permisiva
                        || x.Politica.Comando != 'r'
                        || x.Politica.WithCheck is not null
                        || x.Politica.Using is null
                        || !x.Politica.Using.Contains("app_es_admin_plataforma_global(", StringComparison.Ordinal)
                        || !x.Politica.Using.Contains("app_ctx_usuario_id()", StringComparison.Ordinal)
                        || x.Politica.Using.Contains("current_setting(", StringComparison.Ordinal)
                        || InspeccionTextoPoliticaRls.TieneDisyuncion(x.Politica.Using))
            .Select(x => $"{x.Key}.{x.Item2} → {(x.Politica is null ? "(no existe)" : $"USING {x.Politica.Using ?? "(ninguna)"} / WITH CHECK {x.Politica.WithCheck ?? "(ninguna)"} / comando {x.Politica.Comando}")}")
            .ToList();

        // La de tenant tiene que ser PERMISSIVE: una tabla con solo políticas
        // restrictivas no deja ver nada, y una aislamiento_tenant restrictiva
        // dejaría de ser la que abre el acceso por tenant.
        var aislamientoNoPermisivo = conRls
            .Where(t => estado[t].Politicas.Any(p => p.Nombre == PoliticaAislamiento && !p.Permisiva))
            .ToList();

        // La política existe y se llama como toca, pero ¿dice lo que toca? Se
        // comprueba que su expresión menciona las dos mitades del contrato: la
        // columna que discrimina y la variable de sesión que la alimenta. No se
        // compara el texto completo a propósito — Postgres lo normaliza y
        // reescribe casts, y un test que dependa de esa forma exacta se romperá
        // con la próxima versión mayor sin que nada esté mal. Esto solo cierra
        // la reescritura más barata: una expresión relajada que conserve los
        // fragmentos pasaría aquí. La detecta la comparación de forma con la
        // muestra (Toda_politica_aislamiento_tenant_tiene_la_forma_de_la_muestra_probada_bajo_runtime),
        // y la muestra la prueba con SQL real bajo cae_app_runtime
        // (PoliticaAislamientoTenantBajoRuntimeTests).
        var conExpresionSospechosa = conRls
            .Select(t => (Tabla: t, Politica: estado[t].Politicas.FirstOrDefault(p => p.Nombre == PoliticaAislamiento)))
            .Where(x => x.Politica is not null)
            // En una lectura partida aislamiento_tenant es solo de INSERT y no tiene USING: su lectura la fijan las
            // políticas de LecturasPartidasPorSujetoRevisadas, y su forma la comprueba DiscrepanciasDeLecturaPartida.
            .Where(x => LecturasPartidasPorSujetoRevisadas.ContainsKey(x.Tabla)
                ? !InspeccionTextoPoliticaRls.MencionaElAislamiento(x.Politica!.WithCheck)
                : !InspeccionTextoPoliticaRls.MencionaElAislamiento(x.Politica!.Using) || !InspeccionTextoPoliticaRls.MencionaElAislamiento(x.Politica.WithCheck))
            .Select(x => $"{x.Tabla} → USING {x.Politica!.Using ?? "(ninguna)"} / WITH CHECK {x.Politica.WithCheck ?? "(ninguna)"}")
            .ToList();

        using var _ = new AssertionScope();

        string.Join(", ", sinRls).Should().BeEmpty(
            "estas tablas llevan TenantId y el filtro de EF las cubre por reflexión, pero no tienen RLS: falta su " +
            "ALTER TABLE ... ENABLE ROW LEVEL SECURITY en una migración, igual que lo tienen sus hermanas");

        string.Join(", ", sinForzar).Should().BeEmpty(
            "sin FORCE, RLS no restringe al rol propietario de la tabla — el de las migraciones y la identidad de " +
            "bootstrap, y el del tráfico en un entorno sin CaeManagerDbRuntime — y la política queda decorativa para él");

        string.Join(", ", sinLaPolitica).Should().BeEmpty(
            $"RLS habilitado sin la política '{PoliticaAislamiento}' no filtra por tenant: para un rol restringido " +
            "lo niega todo, y para el propietario no protege nada");

        string.Join(", ", conPoliticasDeMas).Should().BeEmpty(
            "una política PERMISSIVE adicional se combina con OR, así que ENSANCHA el acceso en vez de acotarlo; " +
            "si hace falta una política nueva sobre una tabla con TenantId, tiene que revisarse aquí en el mismo " +
            "commit que la introduce (las RESTRICTIVE, en PoliticasRestrictivasRevisadas)");

        string.Join(", ", restrictivasAusentes).Should().BeEmpty(
            "PoliticasRestrictivasRevisadas afirma que estas políticas restrictivas existen; si una desaparece o " +
            "pasa a PERMISSIVE, la tabla pierde la barrera que la lista documenta");

        string.Join(", ", restrictivasQueNoDicenLoQueToca).Should().BeEmpty(
            "una restrictiva revisada tiene que seguir diciendo, en USING y en WITH CHECK, lo que la lista documenta");

        string.Join(" | ", lecturasDePlataformaQueNoDicenLoQueToca).Should().BeEmpty(
            "una lectura de Plataforma revisada tiene que existir, ser PERMISSIVE solo de SELECT y sin WITH CHECK, y " +
            "pedir la concesión AdminPlataforma global sobre app_ctx_usuario_id(): si escribiera o se abriera a " +
            "otra condición, ensancharía el acceso entre Tenants");

        string.Join(" | ", lecturasPartidasQueNoDicenLoQueToca).Should().BeEmpty(
            "una lectura partida por sujeto revisada tiene que tener en la base exactamente las políticas PERMISSIVE " +
            "que la lista fija, con su orden, sus roles y su expresión, sin disyunciones, y aislamiento_tenant solo de " +
            "INSERT: una política de lectura de más, o para otro rol, volvería a abrir la tabla a todo el Tenant");

        string.Join(", ", aislamientoNoPermisivo).Should().BeEmpty(
            $"'{PoliticaAislamiento}' tiene que ser PERMISSIVE: es la que concede el acceso por tenant");

        string.Join(" | ", conExpresionSospechosa).Should().BeEmpty(
            $"la política '{PoliticaAislamiento}' tiene que comparar la columna TenantId contra la variable de " +
            "sesión firmado (app_ctx_tenant_id(), P6), en USING y también en WITH CHECK — sin WITH CHECK, un INSERT o UPDATE podría " +
            "escribir filas de otro tenant aunque no pudiera leerlas");
    }

    [Fact]
    public void Las_excepciones_a_RLS_estan_documentadas_una_a_una()
    {
        // Guarda de la lista de excepciones: hoy afirma que no hay ninguna.
        // El día que haya una, este test obliga a que traiga su motivo escrito.
        // NotContain y no OnlyContain: la lista está vacía hoy, y OnlyContain
        // trata la colección vacía como fallo. Aquí vacío es el caso bueno —
        // significa que no hay ninguna excepción que justificar.
        ExcepcionesDocumentadas.Should().NotContain(
            e => string.IsNullOrWhiteSpace(e.Value),
            "una tabla con TenantId exenta de RLS es una decisión de seguridad, y una decisión de seguridad sin " +
            "motivo escrito es un descuido que nadie podrá revisar después");

        // Las tablas globales del catálogo base de Plataforma, sin TenantId y sin RLS: cada una con su motivo, y
        // ninguna puede aparecer a la vez como excepción de una tabla con TenantId.
        CatalogoBaseDePlataformaSinRls.Should().NotBeEmpty().And.NotContain(
            e => string.IsNullOrWhiteSpace(e.Value),
            "una tabla global sin RLS es una decisión de seguridad, y sin motivo escrito nadie podrá revisarla");
        CatalogoBaseDePlataformaSinRls.Keys.Should().NotIntersectWith(ExcepcionesDocumentadas.Keys);

        // La deuda conocida de la auditoría de 2026-12-07 no es un catálogo global: son tablas con Tenant.
        CatalogoBaseDePlataformaSinRls.Keys.Should().NotIntersectWith(TablasConTenantSinRlsPendientes.Keys);
    }

    [Fact]
    public async Task El_catalogo_base_de_Plataforma_no_tiene_RLS_ni_TenantId_y_el_runtime_solo_lo_lee()
    {
        await using var contexto = CrearContexto();
        var tablasDelModelo = contexto.Model.GetEntityTypes().Select(t => t.GetTableName()).ToHashSet();

        await using var conexion = new NpgsqlConnection(_cadenaConexion);
        await conexion.OpenAsync();

        using var _ = new AssertionScope();

        // Y al revés: toda tabla del catálogo base que el modelo tenga está escrita aquí con su motivo. La lista es
        // literal a propósito (cada excepción a RLS con nombre y motivo); el modelo solo impide que una se quede fuera.
        contexto.Model.GetEntityTypes()
            .Where(t => t.ClrType.Namespace == typeof(global::CaeManager.Domain.Inbound.CatalogoBase.ActividadCatalogo).Namespace)
            .Select(t => t.GetTableName()).Should().NotBeEmpty()
            .And.BeSubsetOf(CatalogoBaseDePlataformaSinRls.Keys, "una tabla nueva del catálogo base entra en la lista en el commit que la crea");

        foreach (var tabla in CatalogoBaseDePlataformaSinRls.Keys)
        {
            tablasDelModelo.Should().Contain(tabla, "la excepción tiene que describir una tabla que existe en el modelo");

            await using var comando = conexion.CreateCommand();
            comando.CommandText = """
                SELECT c.relrowsecurity,
                       (SELECT count(*) FROM information_schema.columns
                         WHERE table_schema = 'public' AND table_name = c.relname AND column_name = 'TenantId'),
                       has_table_privilege('cae_app_runtime', c.oid, 'SELECT'),
                       has_table_privilege('cae_app_runtime', c.oid, 'INSERT, UPDATE, DELETE, TRUNCATE')
                FROM pg_class c
                JOIN pg_namespace n ON n.oid = c.relnamespace
                WHERE n.nspname = 'public' AND c.relname = @tabla;
                """;
            comando.Parameters.AddWithValue("tabla", tabla);
            await using var lector = await comando.ExecuteReaderAsync();
            if (!await lector.ReadAsync())
            {
                tabla.Should().BeNull("la tabla de la excepción tiene que existir en la base migrada");
                continue;
            }

            lector.GetBoolean(0).Should().BeFalse(
                $"{tabla} es global: si un día lleva RLS, sale de CatalogoBaseDePlataformaSinRls en el mismo commit");
            lector.GetInt64(1).Should().Be(0, $"{tabla} no tiene Tenant propietario");
            lector.GetBoolean(2).Should().BeTrue($"el runtime lee {tabla}");
            lector.GetBoolean(3).Should().BeFalse(
                $"sin RLS lo único que protege {tabla} es el privilegio: el runtime no la escribe");
        }
    }

    /// <summary>
    /// El barrido que no depende del modelo de EF: <b>toda</b> tabla del esquema con RLS
    /// activado, tenga o no <c>TenantId</c> y sea de la categoría que sea, lleva FORCE, salvo
    /// las de <see cref="TablasConRlsSinForce"/>. Las categorías de arriba nombran sus tablas a
    /// mano, así que una tabla nueva sin <c>TenantId</c> con ENABLE y sin FORCE no la veía
    /// ninguna; así se juntaron las seis de la lista sin que nada se pusiera rojo.
    ///
    /// <para>
    /// La lista es exacta en los dos sentidos: una excepción cuya tabla ya lleva FORCE, ha
    /// perdido RLS o ya no existe también pone el test en rojo, para que no quede una
    /// exención escrita que nadie ejerce. Y su <c>Camino</c> tiene que seguir existiendo: si el
    /// fichero que justificaba la excepción desaparece, el motivo hay que revisarlo.
    /// </para>
    ///
    /// <para>
    /// Parte de las tablas que <b>ya</b> tienen RLS: una tabla sin RLS no la ve. Esa mitad la cubre
    /// <see cref="Toda_tabla_del_modelo_que_lleva_Tenant_tiene_RLS_y_FORCE_o_una_excepcion_con_motivo"/>,
    /// que parte del modelo.
    /// </para>
    /// </summary>
    [Fact]
    public async Task Toda_tabla_con_RLS_lleva_FORCE_salvo_las_excepciones_con_su_camino()
    {
        await using var conexion = new NpgsqlConnection(_cadenaConexion);
        await conexion.OpenAsync();

        await using var comando = conexion.CreateCommand();
        comando.CommandText = @"
SELECT c.relname, c.relforcerowsecurity
FROM pg_class c
JOIN pg_namespace n ON n.oid = c.relnamespace
WHERE n.nspname = 'public' AND c.relkind IN ('r', 'p') AND c.relrowsecurity;";

        var conRls = new Dictionary<string, bool>();
        await using (var lector = await comando.ExecuteReaderAsync())
        {
            while (await lector.ReadAsync())
                conRls[lector.GetString(0)] = lector.GetBoolean(1);
        }

        conRls.Should().ContainKeys(["AspNetUsers", "AsignacionesOperacion", "EstadoBootstrapPlataforma"],
            "si el barrido no encontrara las tablas con RLS que se sabe que existen, compararía contra un vacío");

        var sinForceNiExcepcion = conRls
            .Where(t => !t.Value && !TablasConRlsSinForce.ContainsKey(t.Key))
            .Select(t => t.Key).OrderBy(t => t).ToList();

        var excepcionesQueYaNoAplican = TablasConRlsSinForce.Keys
            .Where(t => !conRls.TryGetValue(t, out var forzada) || forzada)
            .OrderBy(t => t).ToList();

        var raiz = RaizDelRepositorio();
        var caminosQueNoExisten = TablasConRlsSinForce
            .Where(e => !File.Exists(Path.Combine(raiz, e.Value.Camino.Replace('/', Path.DirectorySeparatorChar))))
            .Select(e => $"{e.Key} → {e.Value.Camino}").ToList();

        using var _ = new AssertionScope();

        string.Join(", ", sinForceNiExcepcion).Should().BeEmpty(
            "estas tablas tienen RLS sin FORCE: o les falta su ALTER TABLE ... FORCE ROW LEVEL SECURITY en una " +
            "migración, o tienen un camino que conecta como propietario y necesita ver varios Tenants, y entonces " +
            "va en TablasConRlsSinForce con ese camino y su motivo, en el mismo commit");

        string.Join(", ", excepcionesQueYaNoAplican).Should().BeEmpty(
            "estas excepciones ya no describen la base (la tabla lleva FORCE, no tiene RLS o no existe): retíralas " +
            "de TablasConRlsSinForce");

        string.Join(", ", caminosQueNoExisten).Should().BeEmpty(
            "el camino que justifica la excepción ya no está en el repositorio: revisa si la tabla sigue necesitándola");

        TablasConRlsSinForce.Should().NotContain(
            e => string.IsNullOrWhiteSpace(e.Value.Motivo),
            "una tabla con RLS exenta de FORCE es una decisión de seguridad, y sin motivo escrito nadie podrá revisarla");
    }

    /// <summary>
    /// Categoría 2. La forma que se exige aquí es <b>distinta</b> a la de la
    /// categoría 1, y la diferencia está afirmada, no tolerada: se comprueba que
    /// <c>FORCE</c> está <b>ausente</b>. Si alguien lo añadiera "por coherencia"
    /// con las tablas tenantizadas, este test se pondría rojo — que es
    /// exactamente lo que hace falta, porque con FORCE y un rol propietario
    /// sometido a RLS (hoy es superusuario, ver <c>TablasConRlsSinForce</c>) el
    /// seeder de backfill leería cero filas al arrancar y reconciliaría contra un vacío.
    /// </summary>
    [Fact]
    public async Task Los_catalogos_globales_tienen_RLS_con_su_politica_y_deliberadamente_sin_FORCE()
    {
        var estado = await LeerEstadoRlsAsync(CatalogosGlobalesProtegidos);

        using var _ = new AssertionScope();

        foreach (var tabla in CatalogosGlobalesProtegidos)
        {
            estado.Should().ContainKey(tabla);
            if (!estado.TryGetValue(tabla, out var e)) continue;

            e.Habilitado.Should().BeTrue(
                $"{tabla} es un catálogo global protegido: sin RLS, un rol restringido leería el grafo entero de " +
                "quién opera para quién");

            e.Forzado.Should().BeFalse(
                $"{tabla} NO debe llevar FORCE, y no por descuido: el seeder de backfill opera como " +
                "propietario y necesita ver todos los tenants a la vez. Quien protege frente a una sesión de " +
                "usuario es que los roles restringidos no son propietarios, y eso se comprueba por rol en " +
                "RlsCatalogosDeAsignacionTests");

            e.Politicas.Select(p => p.Nombre).Should().BeEquivalentTo([PoliticaPosicion],
                $"{tabla} tiene que llevar exactamente '{PoliticaPosicion}' y ninguna otra: una política PERMISSIVE " +
                "adicional se combinaría con OR y ensancharía el acceso");

            var politica = e.Politicas.FirstOrDefault(p => p.Nombre == PoliticaPosicion);
            if (politica is null) continue;

            politica.Using.Should().NotBeNull()
                .And.Subject.As<string>().Should().Contain("app_ctx_tenant_origen_id()",
                    "sin la segunda variable de sesión, un operador no vería las asignaciones que opera — su propio " +
                    "tenant no es el que está firmado en app_ctx_tenant_id() dentro de un workspace delegado");

            politica.WithCheck.Should().NotBeNull();
            politica.WithCheck!.Should().NotContain("app_ctx_tenant_origen_id()",
                "el WITH CHECK es asimétrico a propósito: si el operador pudiera escribir por su posición, se " +
                "concedería a sí mismo asignaciones sobre propietarios ajenos sin necesitar ver nada de ellos");
            politica.WithCheck.Should().Contain("PropietarioTenantId",
                "solo se escribe sobre el tenant en cuyo contexto se está");
        }
    }

    /// <summary>
    /// Categoría 4: <b>el estado de bootstrap</b>. Es la única tabla del modelo
    /// cuya forma no cabe en las tres anteriores, y por eso se quedó sin vigilar
    /// hasta 2026-08-23: las tres categorías exigen <i>exactamente una</i>
    /// política, y esta tiene <b>tres</b> —una por verbo—. No era un olvido: era
    /// una categoría que el instrumento no podía representar.
    ///
    /// <para>
    /// Que quedara fuera importa más que en cualquier otra tabla: es la que decide
    /// <b>quién puede acuñar la autoridad fundacional de la plataforma</b>. Sin
    /// esto, una migración que retirase una de sus tres políticas no habría puesto
    /// nada en rojo.
    /// </para>
    /// </summary>
    private static readonly string[] PoliticasDelBootstrap =
    [
        "estado_bootstrap_consumo_por_la_raiz",
        "estado_bootstrap_designacion_al_arrancar",
        "estado_bootstrap_lectura_de_la_raiz",
    ];

    /// <summary>
    /// La forma de la categoría 4, afirmada verbo a verbo.
    ///
    /// <para>
    /// <b>La ausencia de política de DELETE es una aserción</b>, no un descuido del
    /// test: sin política permisiva, ningún rol sujeto a RLS puede borrar la fila,
    /// y así la monotonía del bootstrap no depende solo del dominio. Añadir una
    /// política de borrado "por simetría" tiene que ponerse rojo.
    /// </para>
    /// </summary>
    [Fact]
    public async Task El_estado_de_bootstrap_tiene_sus_tres_politicas_y_ninguna_de_borrado()
    {
        var estado = await LeerEstadoRlsAsync(["EstadoBootstrapPlataforma"]);

        estado.Should().ContainKey("EstadoBootstrapPlataforma");
        var e = estado["EstadoBootstrapPlataforma"];

        using var _ = new AssertionScope();

        e.Habilitado.Should().BeTrue("decide quién puede acuñar la autoridad fundacional de la plataforma");
        e.Forzado.Should().BeTrue(
            "SÍ lleva FORCE: sin él la política no ataría al propietario de la tabla, que es el rol con el " +
            "que migran todos los entornos");

        e.Politicas.Select(p => p.Nombre).OrderBy(n => n).Should().BeEquivalentTo(PoliticasDelBootstrap,
            "tres políticas, una por verbo, y NINGUNA de DELETE: sin política permisiva de borrado ningún " +
            "rol sujeto a RLS puede eliminar la fila, y la monotonía del bootstrap deja de depender solo " +
            "del dominio");

        var lectura = e.Politicas.FirstOrDefault(p => p.Nombre == "estado_bootstrap_lectura_de_la_raiz");
        lectura.Should().NotBeNull();
        lectura!.Using.Should().NotBeNull()
            .And.Subject.As<string>().Should().Contain("UsuarioRaizId").And.Contain("app_ctx_usuario_id()",
                "solo la identidad raíz ve la fila: para cualquier otro usuario la tabla está vacía");

        var designacion = e.Politicas.FirstOrDefault(p => p.Nombre == "estado_bootstrap_designacion_al_arrancar");
        designacion.Should().NotBeNull();
        designacion!.WithCheck.Should().NotBeNull()
            .And.Subject.As<string>().Should().Contain("app_ctx_valido()").And.Contain("app_ctx_usuario_id()",
                "la designación la escribe el ARRANQUE, que no es una sesión de usuario: " +
                "un contexto firmado sin usuario es el discriminante (sin token no hay excepción), y es una coordenada del modelo, no una propiedad del rol");

        var consumo = e.Politicas.FirstOrDefault(p => p.Nombre == "estado_bootstrap_consumo_por_la_raiz");
        consumo.Should().NotBeNull();
        consumo!.Using.Should().NotBeNull()
            .And.Subject.As<string>().Should().Contain("app_ctx_usuario_id()");
        consumo.WithCheck.Should().NotBeNull()
            .And.Subject.As<string>().Should().Contain("UsuarioRaizId",
                "el WITH CHECK repite el predicado a propósito: sin él, la fila podría actualizarse para " +
                "apuntar a otro usuario raíz y saldría del alcance de quien la está tocando");
    }

    /// <summary>
    /// Categoría 5: <b>configuración de plataforma de lectura universal</b>
    /// (<c>OrdenMenuLateral</c>, decisión del 2026-09-23). Como el bootstrap, fila única del
    /// sistema sin TenantId y con FORCE; al contrario que él, la LEE todo el mundo —el orden del
    /// menú no es ni secreto ni autoridad— y la ESCRIBE solo una concesión AdminPlataforma
    /// <b>global</b>. Tres políticas, una por verbo, y ninguna de DELETE.
    /// </summary>
    private static readonly string[] PoliticasDelOrdenDelMenu =
    [
        "orden_menu_alta_por_admin_plataforma_global",
        "orden_menu_cambio_por_admin_plataforma_global",
        "orden_menu_lectura_de_todos",
    ];

    [Fact]
    public async Task El_orden_del_menu_lo_lee_todo_el_mundo_y_solo_lo_escribe_una_concesion_global()
    {
        var estado = await LeerEstadoRlsAsync(["OrdenMenuLateral"]);

        estado.Should().ContainKey("OrdenMenuLateral");
        var e = estado["OrdenMenuLateral"];

        using var _ = new AssertionScope();

        e.Habilitado.Should().BeTrue();
        e.Forzado.Should().BeTrue("sin FORCE la política no ataría al propietario de la tabla");

        e.Politicas.Select(p => p.Nombre).OrderBy(n => n).Should().BeEquivalentTo(PoliticasDelOrdenDelMenu,
            "una por verbo y NINGUNA de DELETE: una política PERMISSIVE más se combinaría con OR y abriría " +
            "la escritura; una de borrado dejaría vaciar la configuración de todos los Tenants");

        foreach (var nombre in new[] { "orden_menu_alta_por_admin_plataforma_global", "orden_menu_cambio_por_admin_plataforma_global" })
        {
            var escritura = e.Politicas.FirstOrDefault(p => p.Nombre == nombre);
            escritura.Should().NotBeNull();
            escritura!.WithCheck.Should().NotBeNull()
                .And.Subject.As<string>().Should().Contain("app_es_admin_plataforma_global(").And.Contain("app_ctx_usuario_id()",
                    "la escritura se ata a la concesión GLOBAL del usuario de la sesión, no a app_es_admin_plataforma, " +
                    "que admitiría una concesión acotada a un solo Tenant");
        }

        var cambio = e.Politicas.First(p => p.Nombre == "orden_menu_cambio_por_admin_plataforma_global");
        cambio.Using.Should().NotBeNull()
            .And.Subject.As<string>().Should().Contain("app_es_admin_plataforma_global(",
                "el USING del UPDATE también: sin él, cualquiera podría seleccionar la fila para cambiarla");
    }

    /// <summary>
    /// Categoría 6: <b>auditoría de plataforma</b> (<c>RegistrosAuditoriaPlataforma</c>, O0-2). Plano de
    /// Plataforma sin TenantId, con FORCE, como los incidentes de seguridad: la lee solo una concesión
    /// AdminPlataforma <b>global</b> vigente, y la escribe esa misma concesión a su propio nombre. Dos
    /// políticas, las dos de <c>cae_app_runtime</c>, y ninguna de UPDATE ni de DELETE: sin política, ni un
    /// GRANT posterior sobre todas las tablas abriría la reescritura del rastro.
    /// </summary>
    [Fact]
    public async Task La_auditoria_de_plataforma_solo_la_leen_y_la_registran_las_concesiones_globales()
    {
        var estado = await LeerEstadoRlsAsync(["RegistrosAuditoriaPlataforma"]);

        estado.Should().ContainKey("RegistrosAuditoriaPlataforma");
        var e = estado["RegistrosAuditoriaPlataforma"];

        using var _ = new AssertionScope();

        e.Habilitado.Should().BeTrue();
        e.Forzado.Should().BeTrue("sin FORCE la política no ataría al propietario de la tabla");
        e.Politicas.Select(p => p.Nombre).Should().BeEquivalentTo(
            ["actor_de_plataforma_lee", "actor_de_plataforma_registra"],
            "una de lectura y una de alta, y NINGUNA de UPDATE ni de DELETE: el rastro solo se añade");

        foreach (var politica in e.Politicas)
        {
            politica.Permisiva.Should().BeTrue();
            (politica.Roles ?? []).Should().BeEquivalentTo(["cae_app_runtime"],
                $"{politica.Nombre} es solo del runtime: Soporte TALVEG y Aprovisionamiento no tocan el plano de Plataforma");
        }

        var lectura = e.Politicas.FirstOrDefault(p => p.Nombre == "actor_de_plataforma_lee");
        lectura.Should().NotBeNull();
        lectura!.Comando.Should().Be('r');
        lectura.WithCheck.Should().BeNull();
        lectura.Using.Should().NotBeNull();
        lectura.Using!.Should().Contain("app_es_admin_plataforma_global(").And.Contain("app_ctx_usuario_id()")
            .And.NotContain("current_setting(");
        InspeccionTextoPoliticaRls.TieneDisyuncion(lectura.Using).Should().BeFalse();

        var alta = e.Politicas.FirstOrDefault(p => p.Nombre == "actor_de_plataforma_registra");
        alta.Should().NotBeNull();
        alta!.Comando.Should().Be('a');
        alta.Using.Should().BeNull();
        alta.WithCheck.Should().NotBeNull();
        alta.WithCheck!.Should().Contain("app_es_admin_plataforma_global(").And.Contain("app_ctx_usuario_id()")
            .And.Contain("\"ActorUsuarioId\"", "el alta es a nombre del Actor real que firma el contexto, no de otro")
            .And.Contain("\"FechaUtc\"", "el rastro no admite filas antedatadas ni postdatadas")
            .And.NotContain("current_setting(");
        InspeccionTextoPoliticaRls.TieneDisyuncion(alta.WithCheck).Should().BeFalse();
    }

    /// <summary>
    /// Categoría 3. Hasta F2b-5 esta lista afirmaba un hueco —"todavía sin RLS,
    /// y este es el motivo"— para que un pendiente no se quedara pendiente para
    /// siempre. Ese test cumplió su función: al implementarse la política se
    /// puso rojo y obligó a mover las tablas de categoría, que es exactamente lo
    /// que tenía que pasar. Ahora afirma la forma nueva.
    ///
    /// Con <c>FORCE</c>, al contrario que los catálogos de asignación. No es
    /// incoherencia: es la misma pregunta sobre roles con respuesta contraria
    /// porque la población de lectores es otra.
    /// </summary>
    [Fact]
    public async Task Los_catalogos_de_privilegio_tienen_RLS_forzado_y_su_politica_propia()
    {
        var estado = await LeerEstadoRlsAsync(CatalogosDePrivilegio);

        using var _ = new AssertionScope();

        foreach (var tabla in CatalogosDePrivilegio)
        {
            estado.Should().ContainKey(tabla);
            if (!estado.TryGetValue(tabla, out var e)) continue;

            e.Habilitado.Should().BeTrue(
                $"{tabla} dice qué usuario de TALVEG puede abrir los datos de qué cliente y hasta cuándo");

            e.Forzado.Should().BeTrue(
                $"{tabla} SÍ lleva FORCE: no hay ningún lector sistémico que eximir — un solo lector, siempre " +
                "bajo sesión de usuario, y ningún escritor. Sin FORCE la política no ataría al rol propietario de " +
                "la tabla, el de las migraciones y la identidad de bootstrap");

            string[] esperadas = tabla switch
            {
                "SesionesPrivilegiadas" =>
                [
                    PoliticaPrivilegio, PoliticaAdministradorTenantObjetivo,
                    .. PoliticasDeEscrituraDeTablasHijas.Where(p => p.Tabla == tabla).Select(p => p.Nombre),
                ],
                "ConcesionesPrivilegio" => [PoliticaPrivilegio, .. PoliticasDeEscrituraDeConcesiones.Select(p => p.Nombre)],
                _ => [PoliticaPrivilegio, .. PoliticasDeEscrituraDeTablasHijas.Where(p => p.Tabla == tabla).Select(p => p.Nombre)],
            };
            e.Politicas.Select(p => p.Nombre).Should().BeEquivalentTo(esperadas,
                $"{tabla} tiene que llevar exactamente esas políticas y ninguna otra");

            var transparencia = e.Politicas.FirstOrDefault(p => p.Nombre == PoliticaAdministradorTenantObjetivo);
            if (transparencia is not null)
            {
                transparencia.Comando.Should().Be('r',
                    "la transparencia para el Tenant propietario es solo lectura: una política permisiva FOR ALL " +
                    "dejaría a su Administrador crear o cerrar Sesiones Privilegiadas de Soporte TALVEG");
                transparencia.WithCheck.Should().BeNull();
                transparencia.Permisiva.Should().BeTrue();
                transparencia.Using.Should().NotBeNull()
                    .And.Subject.As<string>().Should().Contain("app_ctx_tenant_id()")
                    .And.Contain("app_es_administrador_del_tenant(",
                        "por Tenant a secas cualquier usuario del Tenant leería el historial de accesos de soporte: " +
                        "la autoridad (Administrador) se exige en la misma frontera que el aislamiento");
            }

            var politica = e.Politicas.FirstOrDefault(p => p.Nombre == PoliticaPrivilegio);
            if (politica is null) continue;

            politica.Using.Should().NotBeNull()
                .And.Subject.As<string>().Should().Contain("app_ctx_usuario_id()",
                    "la autoridad vive en la fila: se ven las que te nombran. Y la coordenada es la identidad " +
                    "autenticada — no existe ni debe existir app.usuario_plataforma_id, que incrustaría una " +
                    "afirmación de privilegio en la sesión");

            // Desde PartePoliticaConcesionesPorOperacion (ConcesionesPrivilegio) y
            // PartePoliticasHijasDeConcesionPorOperacion (las dos tablas hijas) la de lectura es solo eso:
            // cada escritura tiene su política, afirmada en Las_concesiones_de_privilegio_tienen_una_politica_por_escritura
            // y Las_tablas_hijas_de_la_concesion_tienen_una_politica_por_escritura.
            politica.Comando.Should().Be('r', $"privilegio_del_usuario de {tabla} solo lee");
            politica.WithCheck.Should().BeNull();
        }
    }

    /// <summary>
    /// Las escrituras de <c>TenantsAlcanzadosPorConcesion</c> y <c>SesionesPrivilegiadas</c>, una
    /// política por operación (<c>PartePoliticasHijasDeConcesionPorOperacion</c>, OWASP ASVS 4.0.3
    /// V4.1.3 y V4.2.1). Mismo formato que <see cref="PoliticasDeEscrituraDeConcesiones"/>.
    /// </summary>
    private static readonly (string Tabla, string Nombre, char Comando, string[] Menciona, string[] SoloUsing)[] PoliticasDeEscrituraDeTablasHijas =
    [
        ("TenantsAlcanzadosPorConcesion", "alcance_por_quien_concede", 'a',
            ["app_ctx_usuario_id()", "ConcedidaPorUsuarioId", "app_es_admin_plataforma_sobre(", "EsAlcanceGlobal", "Vigente",
             "c.\"TransaccionDeAlta\" = pg_current_xact_id()", "c.\"InicioTransaccionDeAlta\" = now()"], []),
        ("SesionesPrivilegiadas", "sesion_privilegiada_apertura", 'a',
            ["app_ctx_usuario_id()", "UsuarioPlataformaId", "TenantsAlcanzadosPorConcesion", "TenantObjetivoId", "Vigente",
             "VigenciaHasta", "UsuarioSimuladoId", "04:00:00", "00:05:00"], []),
        ("SesionesPrivilegiadas", "sesion_privilegiada_cierre", 'w',
            ["app_ctx_usuario_id()", "\"CerradaEnUtc\" IS NOT NULL", "00:05:00"], ["\"CerradaEnUtc\" IS NULL"]),
    ];

    /// <summary>
    /// <b>Ninguna política de DELETE ni FOR ALL en las tablas hijas, y es una aserción</b>: la fila de
    /// alcance la escribe solo quien concede, en la misma transacción que crea la concesión
    /// (<c>AlcanceDeConcesionSoloEnSuCreacion</c>), y una Sesión Privilegiada es el rastro de quién entró
    /// en qué Tenant. Una permisiva FOR ALL se combinaría con OR con las de escritura y devolvería al
    /// titular la ampliación de su propia concesión a cualquier Tenant. Y la apertura de sesión
    /// nombra cada capacidad que <see cref="CapacidadesQuePuedenAbrirSesion"/> admite, para que la lista
    /// de C# y la de la base no diverjan en silencio.
    /// </summary>
    [Fact]
    public async Task Las_tablas_hijas_de_la_concesion_tienen_una_politica_por_escritura()
    {
        var estado = await LeerEstadoRlsAsync(["TenantsAlcanzadosPorConcesion", "SesionesPrivilegiadas"]);

        using var _ = new AssertionScope();

        foreach (var tabla in new[] { "TenantsAlcanzadosPorConcesion", "SesionesPrivilegiadas" })
        {
            estado.Should().ContainKey(tabla);
            if (!estado.TryGetValue(tabla, out var e)) continue;

            e.Politicas.Should().NotContain(p => p.Comando == 'd' || p.Comando == '*',
                $"{tabla} sin DELETE ni FOR ALL: una FOR ALL reabriría la escritura del titular");
            if (tabla == "TenantsAlcanzadosPorConcesion")
                e.Politicas.Should().NotContain(p => p.Comando == 'w',
                    "ninguna fila de alcance cambia de Tenant después de concederse");
        }

        foreach (var (tabla, nombre, comando, menciona, soloUsing) in PoliticasDeEscrituraDeTablasHijas)
        {
            if (!estado.TryGetValue(tabla, out var e)) continue;
            var politica = e.Politicas.FirstOrDefault(p => p.Nombre == nombre);
            politica.Should().NotBeNull($"{nombre} tiene que existir en {tabla}");
            if (politica is null) continue;

            politica.Comando.Should().Be(comando, $"{nombre} cubre una sola operación");
            politica.Permisiva.Should().BeTrue();

            foreach (var fragmento in menciona)
                politica.WithCheck.Should().NotBeNull()
                    .And.Subject.As<string>().Should().Contain(fragmento, $"el WITH CHECK de {nombre} acota la fila de llegada");

            foreach (var fragmento in soloUsing)
                politica.Using.Should().NotBeNull()
                    .And.Subject.As<string>().Should().Contain(fragmento, $"el USING de {nombre} acota la fila de partida");
        }

        var apertura = estado.TryGetValue("SesionesPrivilegiadas", out var sesiones)
            ? sesiones.Politicas.FirstOrDefault(p => p.Nombre == "sesion_privilegiada_apertura")
            : null;
        foreach (var capacidad in Enum.GetValues<CapacidadPrivilegio>())
        {
            var nombrada = apertura?.WithCheck?.Contains($"'{capacidad}'", StringComparison.Ordinal) ?? false;
            nombrada.Should().Be(CapacidadesQuePuedenAbrirSesion.Admite(capacidad),
                $"la apertura de sesión en la base admite {capacidad} si y solo si CapacidadesQuePuedenAbrirSesion lo admite");
        }
    }

    /// <summary>
    /// <see cref="ConcesionPrivilegio.MaximoDiasDeVigencia"/> en horas y la ventana del inicio: 2160
    /// horas exactas, no <c>'90 days'</c>, que en un <c>timestamptz</c> es aritmética de calendario y
    /// depende de la zona horaria de la sesión (<c>TopeVigenciaConcesionEnPoliticasDeAlta</c>). Se
    /// calcula de la constante: subir el tope del dominio sin migrar las políticas se pone rojo aquí.
    /// Va antes de la lista que lo usa porque los campos estáticos se inicializan en orden de texto.
    /// </summary>
    private static readonly string[] TopeDeVigenciaEnElAlta =
    [
        $"'{ConcesionPrivilegio.MaximoDiasDeVigencia * 24}:00:00'::interval",
        "VigenciaDesde",
        "'00:05:00'::interval",
    ];

    /// <summary>
    /// Las escrituras de <c>ConcesionesPrivilegio</c>, una política por operación
    /// (<c>PartePoliticaConcesionesPorOperacion</c>, OWASP ASVS 4.0.3 V4.1.1 y V4.1.3). <c>Menciona</c>
    /// son fragmentos que su <c>WITH CHECK</c> tiene que contener; <c>SoloUsing</c>, los de su
    /// <c>USING</c> (la fila de partida de un <c>UPDATE</c>).
    /// </summary>
    private static readonly (string Nombre, char Comando, string[] Menciona, string[] SoloUsing)[] PoliticasDeEscrituraDeConcesiones =
    [
        ("privilegio_autoconcesion", 'a',
            ["app_ctx_usuario_id()", "app_es_admin_plataforma(", "EstadoBootstrapPlataforma", "BootstrapPlataforma", "SoporteLectura",
                .. TopeDeVigenciaEnElAlta], []),
        ("privilegio_cierre_de_vigente", 'w', ["app_ctx_usuario_id()", "Revocada", "Expirada"], ["Vigente"]),
        ("privilegio_concesion_a_tercero", 'a',
            ["app_ctx_usuario_id()", "app_es_admin_plataforma(", "RevocacionOperadorCaeExterno", "ConcesionAdministrador", "AjusteSegundoFactorTenant", "VigenciaHasta",
                .. TopeDeVigenciaEnElAlta], []),
    ];

    /// <summary>
    /// <b>Ninguna política de DELETE ni FOR ALL, y es una aserción</b>: una concesión es el rastro de
    /// quién tuvo autoridad, se cierra y no se borra; y una política permisiva FOR ALL se combinaría con
    /// OR con las de escritura y devolvería la rama de fila propia sin límites que la auditoría del
    /// 2026-10-29 encontró.
    /// </summary>
    [Fact]
    public async Task Las_concesiones_de_privilegio_tienen_una_politica_por_escritura()
    {
        var estado = await LeerEstadoRlsAsync(["ConcesionesPrivilegio"]);

        estado.Should().ContainKey("ConcesionesPrivilegio");
        var e = estado["ConcesionesPrivilegio"];

        using var _ = new AssertionScope();

        e.Politicas.Should().NotContain(p => p.Comando == 'd' || p.Comando == '*',
            "sin DELETE ni FOR ALL: retirar autoridad es cerrarla, y FOR ALL reabriría la fila propia sin límites");

        foreach (var (nombre, comando, menciona, soloUsing) in PoliticasDeEscrituraDeConcesiones)
        {
            var politica = e.Politicas.FirstOrDefault(p => p.Nombre == nombre);
            politica.Should().NotBeNull($"{nombre} tiene que existir");
            if (politica is null) continue;

            politica.Comando.Should().Be(comando, $"{nombre} cubre una sola operación");
            politica.Permisiva.Should().BeTrue();

            foreach (var fragmento in menciona)
                politica.WithCheck.Should().NotBeNull()
                    .And.Subject.As<string>().Should().Contain(fragmento, $"el WITH CHECK de {nombre} acota la fila de llegada");

            foreach (var fragmento in soloUsing)
                politica.Using.Should().NotBeNull()
                    .And.Subject.As<string>().Should().Contain(fragmento, $"el USING de {nombre} acota la fila de partida");
        }
    }

    /// <summary>
    /// <c>alcance_por_quien_concede</c> se apoya en <c>TransaccionDeAlta</c> e
    /// <c>InicioTransaccionDeAlta</c> (<c>AlcanceDeConcesionSoloEnSuCreacion</c>): el identificador tiene
    /// que ser <c>xid8</c>, que no da la vuelta, las dos sin <c>DEFAULT</c> que aparente sellarlas, y con
    /// el trigger <c>BEFORE INSERT</c> activo, que es lo que impide elegirlas en el <c>INSERT</c>.
    /// </summary>
    [Theory]
    [InlineData("TransaccionDeAlta", "xid8")]
    [InlineData("InicioTransaccionDeAlta", "timestamp with time zone")]
    public async Task La_identidad_de_alta_de_una_concesion_la_sella_un_trigger(string columna, string tipo)
    {
        await using var conexion = new NpgsqlConnection(_cadenaConexion);
        await conexion.OpenAsync();
        await using var comando = conexion.CreateCommand();
        comando.CommandText = """
            SELECT a.atttypid::regtype::text, a.atthasdef, a.attnotnull,
                   (SELECT count(*) FROM pg_catalog.pg_trigger t
                     WHERE t.tgrelid = a.attrelid AND NOT t.tgisinternal
                       AND t.tgname = 'concesion_privilegio_sella_su_alta'
                       AND t.tgenabled = 'O'
                       AND (t.tgtype & 2) <> 0   -- BEFORE
                       AND (t.tgtype & 1) <> 0   -- FOR EACH ROW
                       AND (t.tgtype & 4) <> 0)  -- INSERT
            FROM pg_catalog.pg_attribute a
            WHERE a.attrelid = 'public."ConcesionesPrivilegio"'::regclass
              AND a.attname = @columna AND NOT a.attisdropped;
            """;
        comando.Parameters.AddWithValue("columna", columna);

        await using var lector = await comando.ExecuteReaderAsync();
        (await lector.ReadAsync()).Should().BeTrue("la migración tiene que haber creado la columna");

        using var _ = new AssertionScope();
        lector.GetString(0).Should().Be(tipo, "xid truncaría a 32 bits y daría la vuelta");
        lector.GetBoolean(1).Should().BeFalse("un DEFAULT dejaría filas antiguas con valor y se podría falsificar");
        lector.GetBoolean(2).Should().BeFalse("las concesiones anteriores conservan NULL y no admiten alcance");
        lector.GetInt64(3).Should().Be(1, "sin el trigger, cae_app_runtime elegiría el valor en el INSERT");
    }

    /// <summary>
    /// Categoría 5: <b>catálogo del Operador CAE</b>. Las solicitudes de
    /// incorporación a cartera no llevan <c>TenantId</c>: nacen en el Operador
    /// CAE del Gestor CAE que las pide, pero se aceptan en la misma transacción
    /// que escribe la cartera, con <c>app_ctx_tenant_id()</c> puesto en el Tenant
    /// propietario (lo exige <c>posicion_en_la_asignacion</c>). Por eso su
    /// política no mira <c>app_ctx_tenant_id()</c> sino <c>app_ctx_tenant_origen_id()</c>,
    /// la organización de la cuenta, que no cambia al abrir un ámbito
    /// explícito. Sin FORCE por el mismo motivo que los catálogos de
    /// asignación: la retirada de un Tenant de demo corre como propietario.
    /// </summary>
    [Fact]
    public async Task Las_solicitudes_de_incorporacion_se_aislan_por_el_Operador_CAE_de_origen_sin_FORCE()
    {
        const string tabla = "SolicitudesIncorporacionCartera";
        var estado = await LeerEstadoRlsAsync([tabla]);

        estado.Should().ContainKey(tabla, "la migración de la solicitud tiene que haber creado la tabla");
        var (habilitado, forzado, politicas) = estado[tabla];

        using var _ = new AssertionScope();
        habilitado.Should().BeTrue("sin RLS, un Gestor CAE de otro Operador CAE leería las solicitudes ajenas");
        forzado.Should().BeFalse("con FORCE, la retirada de un Tenant de demo no vería las solicitudes que tiene que borrar");
        politicas.Select(p => p.Nombre).Should().Equal(["operador_de_la_solicitud"],
            "una política PERMISSIVE adicional se combina con OR y ensancharía el acceso");

        var politica = politicas.Single();
        foreach (var expresion in new[] { politica.Using, politica.WithCheck })
        {
            expresion.Should().NotBeNull("USING protege la lectura y WITH CHECK la escritura; hacen falta las dos")
                .And.Subject.As<string>().Should().Contain("OperadorTenantId")
                .And.Contain("app_ctx_tenant_origen_id()")
                .And.NotContain("app_ctx_tenant_id()",
                    "el Tenant activo es el propietario al aceptar; aislar por él rompería la aceptación");
        }
    }

    /// <summary>
    /// Categoría 6: <b>catálogo del Tenant propietario que el Operador CAE
    /// externo solo lee</b>. El Encargo de administración (D-8, 2026-10-08) no
    /// lleva <c>TenantId</c>: enlaza el Tenant propietario que encarga con el
    /// Operador CAE externo que recibe. Se LEE desde las dos posiciones, como
    /// las asignaciones; se ESCRIBE solo con el Tenant propietario como Tenant
    /// activo y nunca desde una conexión cuyo Tenant de origen sea el Operador
    /// CAE que lo recibe — «nadie del Operador CAE registra su propio encargo»,
    /// llevado a la base. Única excepción (2026-10-15): con encargo pleno, el
    /// Operador CAE renuncia a él, y solo escribe la fila ya retirada. Sin FORCE por el mismo motivo que los
    /// catálogos de asignación.
    /// </summary>
    [Fact]
    public async Task Los_encargos_de_administracion_se_leen_desde_las_dos_posiciones_y_no_los_escribe_el_Operador_CAE()
    {
        const string tabla = "EncargosAdministracion";
        var estado = await LeerEstadoRlsAsync([tabla]);

        estado.Should().ContainKey(tabla, "la migración del encargo tiene que haber creado la tabla");
        var (habilitado, forzado, politicas) = estado[tabla];

        using var _ = new AssertionScope();
        habilitado.Should().BeTrue("sin RLS, cualquier Tenant leería qué organizaciones han encargado su administración a quién");
        forzado.Should().BeFalse("con FORCE, la retirada de un Tenant de demo no vería los encargos que tiene que borrar");
        politicas.Select(p => p.Nombre).Should().Equal(["posicion_en_el_encargo"],
            "una política PERMISSIVE adicional se combina con OR y ensancharía el acceso");

        var politica = politicas.Single();
        politica.Permisiva.Should().BeTrue();

        politica.Using.Should().NotBeNull("USING protege la lectura")
            .And.Subject.As<string>().Should().Contain("PropietarioTenantId").And.Contain("app_ctx_tenant_id()")
            .And.Contain("OperadorTenantId").And.Contain("app_ctx_tenant_origen_id()")
            .And.Contain(" OR ", "las dos posiciones leen: el Operador CAE necesita el encargo para calcular su techo");

        politica.WithCheck.Should().NotBeNull("sin WITH CHECK, cualquiera que lo lea podría escribirlo")
            .And.Subject.As<string>().Should().Contain("PropietarioTenantId").And.Contain("app_ctx_tenant_id()")
            .And.Contain("OperadorTenantId").And.Contain("app_ctx_tenant_origen_id()")
            .And.Contain("IS DISTINCT FROM",
                "la escritura exige que el Tenant de origen de la conexión NO sea el Operador CAE del encargo")
            .And.Contain(" AND ", "las dos condiciones de escritura hacen falta a la vez");

        // Decisión del 2026-10-15 (encargo pleno): la única escritura desde la posición del Operador
        // CAE es la renuncia, una fila que queda retirada en un Tenant propietario sin Administrador
        // propio. Es la única disyunción admitida.
        var withCheck = politica.WithCheck!;
        System.Text.RegularExpressions.Regex.Matches(withCheck, " OR ").Should().HaveCount(1,
            "una disyunción más en la escritura dejaría escribir desde la posición del Operador CAE");
        withCheck[withCheck.IndexOf(" OR ", StringComparison.Ordinal)..].Should()
            .Contain("\"RetiradoEnUtc\" IS NOT NULL", "el Operador CAE solo escribe la fila si queda retirada")
            .And.MatchRegex(@"NOT (public\.)?app_tenant_tiene_administrador_propio\(""PropietarioTenantId""\)",
                "y solo con encargo pleno: en un Tenant con Administrador propio no renuncia");
    }

    /// <summary>
    /// El registro del encargo solo añade, también en los privilegios: runtime y
    /// aprovisionamiento insertan y solo actualizan las columnas de la retirada;
    /// ninguno borra ni reescribe la cláusula, la vigencia, la operación o los
    /// dos Tenants.
    /// </summary>
    [Theory]
    [InlineData("cae_app_runtime")]
    [InlineData("cae_app_aprovisionamiento")]
    public async Task El_encargo_de_administracion_no_se_borra_ni_se_reescribe_con_los_roles_de_la_aplicacion(string rol)
    {
        await using var conexion = new NpgsqlConnection(_cadenaConexion);
        await conexion.OpenAsync();

        async Task<bool> TieneAsync(string privilegio)
        {
            await using var comando = conexion.CreateCommand();
            comando.CommandText = "SELECT has_table_privilege(@rol, 'public.\"EncargosAdministracion\"', @privilegio);";
            comando.Parameters.AddWithValue("rol", rol);
            comando.Parameters.AddWithValue("privilegio", privilegio);
            return (bool)(await comando.ExecuteScalarAsync())!;
        }

        async Task<List<string>> ColumnasActualizablesAsync()
        {
            await using var comando = conexion.CreateCommand();
            comando.CommandText =
                """
                SELECT column_name FROM information_schema.columns
                WHERE table_schema = 'public' AND table_name = 'EncargosAdministracion'
                  AND has_column_privilege(@rol, 'public."EncargosAdministracion"', column_name, 'UPDATE')
                ORDER BY column_name;
                """;
            comando.Parameters.AddWithValue("rol", rol);
            var columnas = new List<string>();
            await using var lector = await comando.ExecuteReaderAsync();
            while (await lector.ReadAsync()) columnas.Add(lector.GetString(0));
            return columnas;
        }

        using var _ = new AssertionScope();
        (await TieneAsync("SELECT")).Should().BeTrue();
        (await TieneAsync("INSERT")).Should().BeTrue();
        (await TieneAsync("DELETE")).Should().BeFalse("un encargo no se borra: se retira");
        (await TieneAsync("TRUNCATE")).Should().BeFalse();
        (await TieneAsync("UPDATE")).Should().BeFalse("UPDATE de tabla dejaría reescribir la cláusula o la vigencia");
        (await ColumnasActualizablesAsync()).Should().Equal(["RetiradoEnUtc", "RetiradoPorUsuarioId", "Version"],
            "la única transición es retirar");
    }

    /// <summary>
    /// Categoría 5 también: las <b>propuestas de apoyo</b> entre Gestores CAE de un mismo
    /// Operador CAE. Mismo motivo que la solicitud de incorporación: se aceptan en la transacción
    /// que escribe la cartera, con <c>app_ctx_tenant_id()</c> en el Tenant propietario, así que se
    /// aíslan por <c>app_ctx_tenant_origen_id()</c>. Lo que la política NO decide es quién, dentro del
    /// Operador CAE, puede aceptar cada una: eso es del Command (solo el destinatario).
    /// </summary>
    [Fact]
    public async Task Las_propuestas_de_apoyo_se_aislan_por_el_Operador_CAE_de_origen_sin_FORCE()
    {
        const string tabla = "PropuestasApoyoCartera";
        var estado = await LeerEstadoRlsAsync([tabla]);

        estado.Should().ContainKey(tabla, "la migración de la propuesta tiene que haber creado la tabla");
        var (habilitado, forzado, politicas) = estado[tabla];

        using var _ = new AssertionScope();
        habilitado.Should().BeTrue("sin RLS, un Gestor CAE de otro Operador CAE leería y aceptaría las propuestas ajenas");
        forzado.Should().BeFalse("con FORCE, la retirada de un Tenant de demo no vería las propuestas que tiene que borrar");
        politicas.Select(p => p.Nombre).Should().Equal(["operador_de_la_propuesta"],
            "una política PERMISSIVE adicional se combina con OR y ensancharía el acceso");

        var politica = politicas.Single();
        foreach (var expresion in new[] { politica.Using, politica.WithCheck })
        {
            expresion.Should().NotBeNull("USING protege la lectura y WITH CHECK la escritura; hacen falta las dos")
                .And.Subject.As<string>().Should().Contain("OperadorTenantId")
                .And.Contain("app_ctx_tenant_origen_id()")
                .And.NotContain("app_ctx_tenant_id()",
                    "el Tenant activo es el propietario al aceptar; aislar por él rompería la aceptación");
        }
    }

    [Fact]
    public void No_existe_ninguna_variable_de_sesion_que_afirme_privilegio_de_plataforma()
    {
        // Guarda del contrato, por texto sobre el interceptor: las coordenadas
        // de sesión describen QUIÉN y DÓNDE, nunca QUÉ PUEDE. Una variable
        // llamada app.usuario_plataforma_id sería una afirmación de privilegio
        // hecha por el proceso que abre la conexión, en vez de una consecuencia
        // de las filas de concesión — y quien la introdujera probablemente no
        // vería que está cambiando el modelo, no solo añadiendo un dato.
        var raiz = RaizDelRepositorio();
        var interceptor = Path.Combine(
            raiz, "src", "CaeManager.Infrastructure", "Persistence", "Interceptors",
            "TenantRlsConnectionInterceptor.cs");

        var texto = File.ReadAllText(interceptor);

        texto.Should().Contain("ContextoSesionRls(tenantContexto, tenantOrigenId, usuarioId", "la coordenada de identidad tiene que seguir firmándose");
        texto.Should().NotContain("set_config('app.usuario_plataforma_id",
            "la pertenencia a plataforma se deriva de las filas de concesión, no se declara en la sesión");
    }

    private static string RaizDelRepositorio()
    {
        var actual = new DirectoryInfo(AppContext.BaseDirectory);

        while (actual is not null && !File.Exists(Path.Combine(actual.FullName, "CaeManager.slnx")))
            actual = actual.Parent;

        if (actual is null)
            throw new InvalidOperationException(
                "No se encontró CaeManager.slnx subiendo desde " + AppContext.BaseDirectory);

        return actual.FullName;
    }

    private sealed record PoliticaRls(
        string Nombre, string? Using, string? WithCheck, bool Permisiva = true, char Comando = '*', string[]? Roles = null);

    private static bool EsLecturaPartidaRevisada(string tabla, PoliticaRls politica) =>
        politica.Permisiva
        && LecturasPartidasPorSujetoRevisadas.TryGetValue(tabla, out var revisada)
        && revisada.Politicas.Any(r => r.Politica == politica.Nombre);

    private static IEnumerable<string> DiscrepanciasDeLecturaPartida(
        string tabla, (string Politica, char Comando, string[] Roles, string[] Menciona)[] revisadas, List<PoliticaRls> enBase)
    {
        var esperadas = revisadas.Select(r => r.Politica).Append(PoliticaAislamiento).OrderBy(n => n, StringComparer.Ordinal);
        var presentes = enBase.Select(p => p.Nombre).OrderBy(n => n, StringComparer.Ordinal);
        if (!esperadas.SequenceEqual(presentes))
            yield return $"{tabla}: políticas [{string.Join(", ", presentes)}], se esperaban [{string.Join(", ", esperadas)}]";

        var aislamiento = enBase.FirstOrDefault(p => p.Nombre == PoliticaAislamiento);
        if (aislamiento is not null
            && (!aislamiento.Permisiva || aislamiento.Comando != 'a' || aislamiento.Using is not null
                || !(aislamiento.Roles ?? []).SequenceEqual(["public"])
                || InspeccionTextoPoliticaRls.TieneDisyuncion(aislamiento.WithCheck)))
            yield return $"{tabla}.{PoliticaAislamiento}: tiene que ser PERMISSIVE, solo de INSERT y para PUBLIC → " +
                         $"comando {aislamiento.Comando} / roles {string.Join(",", aislamiento.Roles ?? [])} / USING {aislamiento.Using ?? "(ninguna)"}";

        foreach (var revisada in revisadas)
        {
            var politica = enBase.FirstOrDefault(p => p.Nombre == revisada.Politica);
            if (politica is null)
                continue;

            // UPDATE lleva USING y WITH CHECK; SELECT y DELETE, solo USING.
            var conWithCheck = revisada.Comando == 'w';
            var mal = !politica.Permisiva
                      || politica.Comando != revisada.Comando
                      || !(politica.Roles ?? []).OrderBy(r => r, StringComparer.Ordinal).SequenceEqual(revisada.Roles.OrderBy(r => r, StringComparer.Ordinal))
                      || politica.Using is null
                      || !revisada.Menciona.All(m => politica.Using.Contains(m, StringComparison.Ordinal))
                      || (conWithCheck
                          ? politica.WithCheck is null || !revisada.Menciona.All(m => politica.WithCheck.Contains(m, StringComparison.Ordinal))
                          : politica.WithCheck is not null)
                      || (politica.Using + politica.WithCheck).Contains("current_setting(", StringComparison.Ordinal)
                      || InspeccionTextoPoliticaRls.TieneDisyuncion(politica.Using)
                      || InspeccionTextoPoliticaRls.TieneDisyuncion(politica.WithCheck);
            if (mal)
                yield return $"{tabla}.{revisada.Politica} → {(politica.Permisiva ? "PERMISSIVE" : "RESTRICTIVE")} / comando " +
                             $"{politica.Comando} / roles {string.Join(",", politica.Roles ?? [])} / USING {politica.Using ?? "(ninguna)"} / " +
                             $"WITH CHECK {politica.WithCheck ?? "(ninguna)"}";
        }
    }

    private static bool EsRestrictivaRevisada(string tabla, PoliticaRls politica) =>
        !politica.Permisiva
        && PoliticasRestrictivasRevisadas.Any(r => r.Tabla == tabla && r.Politica == politica.Nombre);

    private static bool EsLecturaDePlataformaRevisada(string tabla, PoliticaRls politica) =>
        politica.Permisiva
        && LecturasDePlataformaRevisadas.TryGetValue(tabla, out var revisada)
        && revisada.Politica == politica.Nombre;

    private async Task<Dictionary<string, (bool Habilitado, bool Forzado, List<PoliticaRls> Politicas)>> LeerEstadoRlsAsync(
        IReadOnlyCollection<string> tablas)
    {
        await using var conexion = new NpgsqlConnection(_cadenaConexion);
        await conexion.OpenAsync();

        await using var comando = conexion.CreateCommand();
        comando.CommandText = @"
SELECT c.relname,
       c.relrowsecurity,
       c.relforcerowsecurity,
       p.polname,
       pg_get_expr(p.polqual, p.polrelid),
       pg_get_expr(p.polwithcheck, p.polrelid),
       p.polpermissive,
       p.polcmd,
       ARRAY(SELECT CASE WHEN r.rol = 0 THEN 'public' ELSE pg_get_userbyid(r.rol)::text END
               FROM unnest(p.polroles) AS r(rol)
              ORDER BY 1)
FROM pg_class c
JOIN pg_namespace n ON n.oid = c.relnamespace
LEFT JOIN pg_policy p ON p.polrelid = c.oid
WHERE n.nspname = 'public' AND c.relkind IN ('r', 'p') AND c.relname = ANY(@tablas);";
        comando.Parameters.AddWithValue("tablas", tablas.ToArray());

        var estado = new Dictionary<string, (bool, bool, List<PoliticaRls>)>();
        await using var lector = await comando.ExecuteReaderAsync();
        while (await lector.ReadAsync())
        {
            var tabla = lector.GetString(0);
            if (!estado.TryGetValue(tabla, out var actual))
                estado[tabla] = actual = (lector.GetBoolean(1), lector.GetBoolean(2), []);

            if (!lector.IsDBNull(3))
                actual.Item3.Add(new PoliticaRls(
                    lector.GetString(3),
                    lector.IsDBNull(4) ? null : lector.GetString(4),
                    lector.IsDBNull(5) ? null : lector.GetString(5),
                    lector.GetBoolean(6),
                    lector.GetChar(7),
                    lector.GetFieldValue<string[]>(8)));
        }

        return estado;
    }

    private CaeManagerDbContext CrearContexto()
    {
        var tenantActual = new TenantActualAmbiental { TenantId = _tenant };
        var options = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .Options;

        return new CaeManagerDbContext(options, new EphemeralDataProtectionProvider(), tenantActual);
    }
}
