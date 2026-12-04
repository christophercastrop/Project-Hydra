using System.Text.Json;
using CaeManager.Application.Common;
using CaeManager.Domain.Integraciones;
using CaeManager.Domain.Plataforma;
using CaeManager.Domain.Seguridad;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace CaeManager.IntegrationTests.Autenticacion;

/// <summary>
/// ASVS 4.0.3 V4.1.3 y V4.2.1: las resoluciones transversales que se usan antes de conocer el Tenant
/// (cuenta por nombre, correo o Id, estado de la cuenta emisora, Tenant de una clave de API o de integración,
/// sesión vigente, webhooks de Graph y WhatsApp) y la comprobación del Actor de Plataforma TALVEG no responden a
/// quien solo tiene la credencial de <c>cae_app_runtime</c>: exigen el contexto RLS firmado, que la aplicación
/// firma en cada conexión y que no se puede fabricar por SQL. Se mide con conexiones autenticadas como
/// <c>cae_app_runtime</c>, sin <c>SET ROLE</c> desde el propietario, porque la excepción de la guardia mira el
/// rol de la sesión. El contexto firmado sin Tenant ni usuario, el de una petición anónima, sigue resolviendo:
/// es el control positivo de cada comprobación.
/// </summary>
public class OraculosTransversalesBajoRuntimeTests(ITestOutputHelper salida) : IAsyncLifetime
{
    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly TenantPorAmbito _tenantActual = new();
    private CaeManagerDbContext _propietario = null!;
    private Guid _tenantA;
    private Guid _tenantB;
    private Guid _cuentaA;
    private Guid _actor;
    private Guid _actorGlobal;
    private Guid _conexionGraph;
    private Guid _sidA;
    private string _nombreA = null!;
    private string _correoA = null!;
    private string _correoActor = null!;
    private const string Telefono = "phone-oraculo";

    public async Task InitializeAsync()
    {
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(_tenantActual))
            .Options;
        _propietario = new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), _tenantActual);
        await _propietario.Database.MigrateAsync();

        var tenantA = new Tenant("Tenant propietario A");
        var tenantB = new Tenant("Tenant propietario B");
        var plataforma = new Tenant("TALVEG", esPlataforma: true);
        _propietario.Tenants.AddRange(tenantA, tenantB, plataforma);
        await _propietario.SaveChangesAsync();
        (_tenantA, _tenantB) = (tenantA.Id, tenantB.Id);

        (_cuentaA, _nombreA, _correoA) = await SembrarCuentaAsync(_tenantA);
        (_actor, _, _correoActor) = await SembrarCuentaAsync(plataforma.Id);
        _propietario.ConcesionesPrivilegio.Add(ConcesionPrivilegio.SobreTenants(
            _actor, CapacidadPrivilegio.AdminPlataforma, [_tenantA], DateTime.UtcNow.AddMinutes(-10), null));
        (_actorGlobal, _, _) = await SembrarCuentaAsync(plataforma.Id);
        _propietario.ConcesionesPrivilegio.Add(ConcesionPrivilegio.Global(_actorGlobal, DateTime.UtcNow.AddMinutes(-10), null));
        await _propietario.SaveChangesAsync();

        using (AmbitoTenantExplicito.Establecer(_tenantA))
        {
            var buzon = new ConexionIntegracion("buzon@ejemplo.test", "Buzón");
            _conexionGraph = buzon.Id;
            var linea = new ConexionIntegracion($"{Telefono}@ejemplo.test", "Línea");
            _propietario.ConexionesIntegracion.AddRange(buzon, linea);
            _propietario.SuscripcionesWebhook.Add(new SuscripcionWebhook(buzon.Id, "sub", "secreto", DateTime.UtcNow.AddDays(3)));
            _propietario.LineasWhatsApp.Add(new LineaWhatsApp(linea.Id, Telefono, "waba", "+34123456789", "token", ModoAsignacionLinea.PoolInbound));
            _sidA = Guid.NewGuid();
            _propietario.SesionesUsuario.Add(new SesionUsuario(_cuentaA, _sidA, DateTime.UtcNow));
            await _propietario.SaveChangesAsync();
        }
    }

    public async Task DisposeAsync()
    {
        await _propietario.DisposeAsync();
        await BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);
    }

    /// <summary>Cada resolución como consulta booleana: «¿ha respondido con el dato?».</summary>
    private IReadOnlyList<(string Funcion, string Sql)> Resoluciones =>
    [
        ("app_cuenta_por_nombre_normalizado", $"SELECT EXISTS (SELECT 1 FROM app_cuenta_por_nombre_normalizado('{_nombreA}'))"),
        ("app_cuentas_por_email_normalizado", $"SELECT EXISTS (SELECT 1 FROM app_cuentas_por_email_normalizado('{_correoA}'))"),
        ("app_tenant_de_cuenta", $"SELECT app_tenant_de_cuenta('{_cuentaA}') IS NOT NULL"),
        ("app_estado_cuenta_emisora", $"SELECT EXISTS (SELECT 1 FROM app_estado_cuenta_emisora('{_cuentaA}'))"),
        ("app_sesion_vigente", $"SELECT app_sesion_vigente('{_sidA}', '{_cuentaA}')"),
        ("app_tenant_de_clave_api", "SELECT app_tenant_de_clave_api('sin-clave') IS NULL"),
        ("app_tenant_de_clave_integracion", "SELECT app_tenant_de_clave_integracion('sin-clave') IS NULL"),
        ("app_tenant_de_webhook_graph", $"SELECT app_tenant_de_webhook_graph('{_conexionGraph}') IS NOT NULL"),
        ("app_tenant_de_webhook_whatsapp", $"SELECT app_tenant_de_webhook_whatsapp('{Telefono}') IS NOT NULL"),
        ("app_nombre_en_uso_por_otra_cuenta", $"SELECT app_nombre_en_uso_por_otra_cuenta('{_nombreA}', '{Guid.NewGuid()}')"),
        ("app_correo_en_uso_por_otra_cuenta", $"SELECT app_correo_en_uso_por_otra_cuenta('{_correoA}', '{Guid.NewGuid()}')"),
    ];

    [Fact]
    public async Task Sin_contexto_firmado_ninguna_resolucion_responde_y_con_el_contexto_anonimo_si()
    {
        await using var conexion = await AbrirComoRuntimeAsync();

        foreach (var (funcion, sql) in Resoluciones)
            await ExigeContextoFirmadoAsync(conexion, sql, funcion);

        await ContextoRlsDePruebas.FijarAsync(conexion);
        foreach (var (funcion, sql) in Resoluciones)
            (await ConsultarAsync(conexion, sql)).Should().BeTrue(funcion);
    }

    [Fact]
    public async Task Las_variables_de_sesion_sueltas_no_sustituyen_al_contexto_firmado()
    {
        await using var conexion = await AbrirComoRuntimeAsync();
        await using (var variables = new NpgsqlCommand(
            "SELECT set_config('app.tenant_id', @tenant, false), set_config('app.usuario_id', @usuario, false)", conexion))
        {
            variables.Parameters.AddWithValue("tenant", _tenantA.ToString());
            variables.Parameters.AddWithValue("usuario", _cuentaA.ToString());
            await variables.ExecuteNonQueryAsync();
        }

        foreach (var (funcion, sql) in Resoluciones)
            await ExigeContextoFirmadoAsync(conexion, sql, funcion);
    }

    [Fact]
    public async Task La_identidad_que_ya_evita_RLS_conserva_la_resolucion_sin_firmar()
    {
        // La siembra y el backfill del arranque conectan como propietario: la guardia no les quita nada que
        // la propia tabla no les dé ya, y no la limita ningún Tenant de contexto porque no llevan ninguno.
        await using var conexion = new NpgsqlConnection(_cadenaConexion);
        await conexion.OpenAsync();

        foreach (var (funcion, sql) in Resoluciones)
            (await ConsultarAsync(conexion, sql)).Should().BeTrue(funcion);
    }

    /// <summary>
    /// El respaldo de una clave corre bajo el ámbito del Tenant de la clave y pregunta por una cuenta de otra
    /// organización, y el listado del Actor de Plataforma TALVEG evalúa lo mismo en Sesión Privilegiada, con
    /// <c>SET ROLE cae_app_soporte</c>. Aquí la sesión es la real, <c>cae_app_runtime</c>: las pruebas de soporte que
    /// conectan como propietario y adoptan el rol quedan eximidas por la guardia y no medirían nada.
    /// </summary>
    [Fact]
    public async Task El_estado_de_la_cuenta_y_la_sesion_responden_firmados_con_Tenant_y_bajo_soporte_y_sin_firma_no()
    {
        var estado = $"SELECT EXISTS (SELECT 1 FROM app_estado_cuenta_emisora('{_cuentaA}'))";
        var sesion = $"SELECT app_sesion_vigente('{_sidA}', '{_cuentaA}')";

        await using (var conTenant = await AbrirComoRuntimeAsync())
        {
            await ContextoRlsDePruebas.FijarAsync(conTenant, tenantId: _tenantB);
            (await ConsultarAsync(conTenant, estado)).Should().BeTrue("la cuenta emisora es de otro Tenant que la clave");
            (await ConsultarAsync(conTenant, sesion)).Should().BeTrue();
        }

        await using (var soporteFirmado = await AbrirComoRuntimeAsync())
        {
            await ContextoRlsDePruebas.FijarAsync(soporteFirmado, tenantId: _tenantB);
            await AdoptarSoporteAsync(soporteFirmado);
            (await ConsultarAsync(soporteFirmado, estado)).Should().BeTrue("el listado del Actor en Sesión Privilegiada");
            (await ConsultarAsync(soporteFirmado, sesion)).Should().BeTrue("la revalidación de una Sesión Privilegiada");
        }

        await using var soporteSinFirma = await AbrirComoRuntimeAsync();
        await AdoptarSoporteAsync(soporteSinFirma);
        await ExigeContextoFirmadoAsync(soporteSinFirma, estado, "app_estado_cuenta_emisora bajo cae_app_soporte");
        await ExigeContextoFirmadoAsync(soporteSinFirma, sesion, "app_sesion_vigente bajo cae_app_soporte");
    }

    [Fact]
    public async Task Los_webhooks_no_se_resuelven_desde_una_conexion_con_Tenant()
    {
        await using var conexion = await AbrirComoRuntimeAsync();

        await ContextoRlsDePruebas.FijarAsync(conexion, tenantId: _tenantB);
        (await ConsultarAsync(conexion, $"SELECT app_tenant_de_webhook_graph('{_conexionGraph}') IS NULL")).Should().BeTrue();
        (await ConsultarAsync(conexion, $"SELECT app_tenant_de_webhook_whatsapp('{Telefono}') IS NULL")).Should().BeTrue();

        // Ni siquiera el propio: la entrada de un webhook es anónima.
        await ContextoRlsDePruebas.FijarAsync(conexion, tenantId: _tenantA);
        (await ConsultarAsync(conexion, $"SELECT app_tenant_de_webhook_graph('{_conexionGraph}') IS NULL")).Should().BeTrue();

        await ContextoRlsDePruebas.FijarAsync(conexion);
        (await ConsultarAsync(conexion, $"SELECT app_tenant_de_webhook_graph('{_conexionGraph}') = '{_tenantA}'")).Should().BeTrue();
    }

    [Fact]
    public async Task Las_busquedas_conservan_lo_que_lee_la_version_anterior_durante_el_relevo()
    {
        // El ValidadorUnicidadGlobalCuenta de la versión que sigue sirviendo mientras corre el migrador pregunta con
        // el Tenant del alta en el contexto y lee cuenta_id de otro Tenant. Se retira con la migración que quite
        // cuenta_id y filtre por Tenant, después de que esta versión esté en producción.
        await using var conexion = await AbrirComoRuntimeAsync();
        await ContextoRlsDePruebas.FijarAsync(conexion, tenantId: _tenantB);

        (await ConsultarAsync(conexion,
                $"SELECT cuenta_id = '{_cuentaA}' AND tenant_id = '{_tenantA}' FROM app_cuenta_por_nombre_normalizado('{_nombreA}')"))
            .Should().BeTrue();
        (await ConsultarAsync(conexion,
                $"SELECT cuenta_id = '{_cuentaA}' AND tenant_id = '{_tenantA}' FROM app_cuentas_por_email_normalizado('{_correoA}')"))
            .Should().BeTrue();
    }

    [Fact]
    public async Task La_unicidad_solo_dice_si_el_valor_lo_usa_otra_cuenta()
    {
        await using var conexion = await AbrirComoRuntimeAsync();
        await ContextoRlsDePruebas.FijarAsync(conexion, tenantId: _tenantB);

        (await ConsultarAsync(conexion, $"SELECT app_nombre_en_uso_por_otra_cuenta('{_nombreA}', '{Guid.NewGuid()}')")).Should().BeTrue();
        (await ConsultarAsync(conexion, $"SELECT app_nombre_en_uso_por_otra_cuenta('{_nombreA}', '{_cuentaA}')")).Should().BeFalse();
        (await ConsultarAsync(conexion, $"SELECT app_nombre_en_uso_por_otra_cuenta('NADIE', '{Guid.NewGuid()}')")).Should().BeFalse();
        (await ConsultarAsync(conexion, $"SELECT app_correo_en_uso_por_otra_cuenta('{_correoA}', '{Guid.NewGuid()}')")).Should().BeTrue();
        (await ConsultarAsync(conexion, $"SELECT app_correo_en_uso_por_otra_cuenta('{_correoA}', '{_cuentaA}')")).Should().BeFalse();
        (await ConsultarAsync(conexion, $"SELECT app_correo_en_uso_por_otra_cuenta('NADIE', '{Guid.NewGuid()}')")).Should().BeFalse();
    }

    [Fact]
    public async Task El_Actor_que_exporta_solo_se_comprueba_en_el_contexto_sin_usuario_del_Tenant_exportado()
    {
        var sql = $"SELECT EXISTS (SELECT 1 FROM app_actor_plataforma_que_exporta('{_correoActor}', '{_tenantA}'))";
        await using var conexion = await AbrirComoRuntimeAsync();

        await ExigeContextoFirmadoAsync(conexion, sql, "sin contexto");

        // Como la CLI: firmado, con el Tenant exportado y sin usuario.
        await ContextoRlsDePruebas.FijarAsync(conexion, tenantId: _tenantA);
        (await ConsultarAsync(conexion, sql)).Should().BeTrue();

        await ContextoRlsDePruebas.FijarAsync(conexion, tenantId: _tenantB);
        (await RechazoAsync(conexion, sql)).SqlState.Should().Be("42501", "preguntar por otro Tenant es el oráculo que se cierra");

        await ContextoRlsDePruebas.FijarAsync(conexion);
        (await RechazoAsync(conexion, sql)).SqlState.Should().Be("42501");

        // Una conexión de una petición autenticada lleva usuario, aunque el Tenant coincida.
        await ContextoRlsDePruebas.FijarAsync(conexion, tenantId: _tenantA, usuarioId: _cuentaA);
        (await RechazoAsync(conexion, sql)).SqlState.Should().Be("42501");
    }

    /// <summary>
    /// Los tres predicados del Actor de Plataforma TALVEG, cada uno con la respuesta que da con contexto firmado.
    /// Los <c>true</c> son el control positivo: sin firma, el mismo SQL tiene que dar <c>false</c>.
    /// </summary>
    private IReadOnlyList<(string Pregunta, string Sql, bool ConFirma)> PredicadosAdminPlataforma =>
    [
        ("admin de plataforma con alcance sobre A", $"SELECT app_es_admin_plataforma('{_actor}')", true),
        ("admin de plataforma global", $"SELECT app_es_admin_plataforma('{_actorGlobal}')", true),
        ("cuenta de Tenant sin concesión", $"SELECT app_es_admin_plataforma('{_cuentaA}')", false),
        ("global, con concesión global", $"SELECT app_es_admin_plataforma_global('{_actorGlobal}')", true),
        ("global, con concesión sobre A", $"SELECT app_es_admin_plataforma_global('{_actor}')", false),
        ("sobre A, con concesión sobre A", $"SELECT app_es_admin_plataforma_sobre('{_actor}', '{_tenantA}')", true),
        ("sobre B, con concesión sobre A", $"SELECT app_es_admin_plataforma_sobre('{_actor}', '{_tenantB}')", false),
        ("sobre B, con concesión global", $"SELECT app_es_admin_plataforma_sobre('{_actorGlobal}', '{_tenantB}')", true),
    ];

    /// <summary>
    /// Migración <c>PredicadosAdminPlataformaExigenContextoFirmado</c> (decisión 1 de la auditoría Codex 2026-11-02,
    /// opción b): sin contexto firmado, ni con las variables de sesión sueltas, los predicados no dicen quién administra
    /// la plataforma; con el contexto firmado responden lo que respondían, aunque pregunten por otra cuenta, que es como
    /// los usa <c>app_actor_plataforma_que_exporta</c>; y la sesión que ya evita RLS sigue exenta.
    /// </summary>
    [Fact]
    public async Task Los_predicados_de_Admin_de_Plataforma_responden_false_sin_contexto_firmado()
    {
        await using (var sinFirma = await AbrirComoRuntimeAsync())
        {
            foreach (var (pregunta, sql, _) in PredicadosAdminPlataforma)
                (await ConsultarAsync(sinFirma, sql)).Should().BeFalse($"{pregunta}: sin contexto firmado no responde");

            await using (var variables = new NpgsqlCommand(
                "SELECT set_config('app.tenant_id', @tenant, false), set_config('app.usuario_id', @usuario, false)", sinFirma))
            {
                variables.Parameters.AddWithValue("tenant", _tenantA.ToString());
                variables.Parameters.AddWithValue("usuario", _actor.ToString());
                await variables.ExecuteNonQueryAsync();
            }
            foreach (var (pregunta, sql, _) in PredicadosAdminPlataforma)
                (await ConsultarAsync(sinFirma, sql)).Should().BeFalse($"{pregunta}: las variables sueltas no son el contexto firmado");

            // Un token presente pero inválido no da false: app_contexto_validado lanza, como en toda política.
            await using (var corrupto = new NpgsqlCommand("SELECT set_config('app.contexto', 'x', false)", sinFirma))
                await corrupto.ExecuteNonQueryAsync();
            (await RechazoAsync(sinFirma, PredicadosAdminPlataforma[0].Sql)).SqlState.Should().Be("42501");
        }

        await using (var firmada = await AbrirComoRuntimeAsync())
        {
            await ContextoRlsDePruebas.FijarAsync(firmada);
            foreach (var (pregunta, sql, conFirma) in PredicadosAdminPlataforma)
                (await ConsultarAsync(firmada, sql)).Should().Be(conFirma, $"{pregunta}: contexto firmado anónimo");

            await ContextoRlsDePruebas.FijarAsync(firmada, tenantId: _tenantB, usuarioId: _cuentaA);
            foreach (var (pregunta, sql, conFirma) in PredicadosAdminPlataforma)
                (await ConsultarAsync(firmada, sql)).Should().Be(conFirma, $"{pregunta}: firmado con otro Tenant y otro usuario");
        }

        await using var propietario = new NpgsqlConnection(_cadenaConexion);
        await propietario.OpenAsync();
        foreach (var (pregunta, sql, conFirma) in PredicadosAdminPlataforma)
            (await ConsultarAsync(propietario, sql)).Should().Be(conFirma, $"{pregunta}: la sesión que ya evita RLS queda exenta");
    }

    /// <summary>
    /// Coste de la guardia (decisión 1, «midiendo el coste»): cada evaluación por fila de un predicado paga una consulta
    /// a <c>pg_roles</c> y un <c>app_contexto_validado()</c> completo. Se mide como el runtime firmado, con llamadas que
    /// dependen de la fila: con argumentos constantes el planificador haría un One-Time Filter y la evaluaría una vez.
    /// La cota es holgada a propósito (5 ms por llamada); el valor medido sale en el mensaje si la supera.
    /// </summary>
    [Fact]
    public async Task La_guardia_de_los_predicados_cuesta_poco_por_llamada_bajo_el_runtime_firmado()
    {
        const int llamadas = 500;
        var consulta = $"""
            SELECT count(*) FROM generate_series(1, {llamadas}) g
            WHERE app_es_admin_plataforma_sobre(CASE WHEN g > 0 THEN '{_actor}'::uuid END, '{_tenantA}')
            """;
        await using var conexion = await AbrirComoRuntimeAsync();
        await ContextoRlsDePruebas.FijarAsync(conexion, tenantId: _tenantA, usuarioId: _actor);

        await using (var cuenta = new NpgsqlCommand(consulta, conexion))
            ((long)(await cuenta.ExecuteScalarAsync())!).Should().Be(llamadas, "cada fila toma la rama firmada y responde true");

        await using var plan = new NpgsqlCommand("EXPLAIN (ANALYZE, FORMAT JSON) " + consulta, conexion);
        using var json = JsonDocument.Parse((string)(await plan.ExecuteScalarAsync())!);
        var milisegundos = json.RootElement[0].GetProperty("Execution Time").GetDouble();
        salida.WriteLine(FormattableString.Invariant(
            $"MEDIDO predicados AdminPlataforma: {llamadas} llamadas en {milisegundos:F1} ms, {milisegundos / llamadas:F3} ms por llamada"));
        (milisegundos / llamadas).Should().BeLessThan(5, $"{llamadas} llamadas tardaron {milisegundos:F1} ms");
    }

    [Fact]
    public async Task Contrato_de_catalogo_de_las_resoluciones_y_de_la_guardia()
    {
        await using var propietario = new NpgsqlConnection(_cadenaConexion);
        await propietario.OpenAsync();
        var definidoras = Resoluciones.Select(r => r.Funcion)
            .Append("app_actor_plataforma_que_exporta")
            .Concat(new[] { "app_es_admin_plataforma", "app_es_admin_plataforma_global", "app_es_admin_plataforma_sobre" })
            .ToArray();
        string[] tambienSoporte = ["app_estado_cuenta_emisora", "app_sesion_vigente"];

        await using var orden = new NpgsqlCommand(
            """
            SELECT p.proname,
                   p.prosecdef,
                   array_to_string(p.proconfig, ';'),
                   has_function_privilege('cae_app_runtime', p.oid, 'EXECUTE'),
                   has_function_privilege('cae_app_soporte', p.oid, 'EXECUTE'),
                   has_function_privilege('cae_app_aprovisionamiento', p.oid, 'EXECUTE'),
                   p.proacl IS NULL OR EXISTS (SELECT 1 FROM aclexplode(p.proacl) a WHERE a.grantee = 0),
                   p.provolatile::text
            FROM pg_proc p
            WHERE p.proname = ANY(@nombres) AND p.pronamespace = 'public'::regnamespace
            """, propietario);
        orden.Parameters.AddWithValue("nombres", definidoras.Append("app_exigir_contexto_firmado").ToArray());

        var vistas = new HashSet<string>();
        await using var lector = await orden.ExecuteReaderAsync();
        while (await lector.ReadAsync())
        {
            var nombre = lector.GetString(0);
            vistas.Add(nombre);
            var esGuardia = nombre == "app_exigir_contexto_firmado";

            lector.GetBoolean(1).Should().Be(!esGuardia, $"{nombre}: la guardia corre con la identidad de la definidora que la llama");
            lector.GetString(2).Should().Be("search_path=pg_catalog, pg_temp", nombre);
            lector.GetBoolean(3).Should().Be(!esGuardia, $"{nombre}: cae_app_runtime");
            lector.GetBoolean(4).Should().Be(tambienSoporte.Contains(nombre), $"{nombre}: cae_app_soporte");
            lector.GetBoolean(5).Should().BeFalse($"{nombre}: cae_app_aprovisionamiento");
            lector.GetBoolean(6).Should().BeFalse($"{nombre}: REVOKE ALL ... FROM PUBLIC");
            lector.GetString(7).Should().Be("s", $"{nombre}: STABLE, solo lee");
        }

        vistas.Should().HaveCount(definidoras.Length + 1, "todas las funciones existen, con una sola sobrecarga");
    }

    private async Task<(Guid Id, string Nombre, string Correo)> SembrarCuentaAsync(Guid tenantId)
    {
        var id = Guid.NewGuid();
        var nombre = id.ToString("N").ToUpperInvariant();
        var correo = $"{nombre}@ORACULO.TEST";
        using var ambito = AmbitoTenantExplicito.Establecer(tenantId);
        _propietario.Users.Add(new ApplicationUser
        {
            Id = id,
            TenantId = tenantId,
            UserName = nombre,
            NormalizedUserName = nombre,
            Email = correo,
            NormalizedEmail = correo,
            NombreCompleto = "Usuario",
            EmailConfirmed = true,
            PasswordHash = "hash",
            SecurityStamp = Guid.NewGuid().ToString(),
            ConcurrencyStamp = Guid.NewGuid().ToString(),
        });
        await _propietario.SaveChangesAsync();
        return (id, nombre, correo);
    }

    private async Task<NpgsqlConnection> AbrirComoRuntimeAsync()
    {
        var conexion = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadenaConexion));
        await conexion.OpenAsync();

        await using var identidad = new NpgsqlCommand("SELECT session_user::text", conexion);
        ((string)(await identidad.ExecuteScalarAsync())!).Should().Be("cae_app_runtime");
        return conexion;
    }

    /// <summary>Lo que hace el interceptor en una Sesión Privilegiada: <c>session_user</c> sigue siendo el runtime.</summary>
    private static async Task AdoptarSoporteAsync(NpgsqlConnection conexion)
    {
        await using (var rol = new NpgsqlCommand("SET ROLE cae_app_soporte", conexion))
            await rol.ExecuteNonQueryAsync();

        await using var identidad = new NpgsqlCommand("SELECT session_user::text || '/' || current_user::text", conexion);
        ((string)(await identidad.ExecuteScalarAsync())!).Should().Be("cae_app_runtime/cae_app_soporte");
    }

    private static async Task<bool> ConsultarAsync(NpgsqlConnection conexion, string sql)
    {
        await using var orden = new NpgsqlCommand(sql, conexion);
        return (bool)(await orden.ExecuteScalarAsync())!;
    }

    private static async Task<PostgresException> RechazoAsync(NpgsqlConnection conexion, string sql)
    {
        var consultar = () => ConsultarAsync(conexion, sql);
        return (await consultar.Should().ThrowAsync<PostgresException>()).Which;
    }

    private static async Task ExigeContextoFirmadoAsync(NpgsqlConnection conexion, string sql, string funcion)
    {
        var rechazo = await RechazoAsync(conexion, sql);
        rechazo.SqlState.Should().Be("42501", funcion);
        rechazo.MessageText.Should().Contain("contexto RLS firmado", funcion);
    }

    private sealed class TenantPorAmbito : ITenantActual
    {
        public Guid? TenantId => AmbitoTenantExplicito.TenantIdActual;
    }
}
