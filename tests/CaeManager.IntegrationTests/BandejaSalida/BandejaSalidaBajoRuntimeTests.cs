using CaeManager.Application.Common;
using CaeManager.Domain.Common;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.BandejaSalida;

/// <summary>
/// Bandeja de salida transaccional (IN-41, esquema) bajo <c>cae_app_runtime</c> con contexto firmado. X e Y son dos Tenants
/// propietarios. Lo que prueba la base, sin el filtro de EF: las dos tablas tienen RLS forzada con la política de
/// aislamiento; cada Tenant ve y despacha solo sus eventos; sin Tenant fijado no se ve ninguno (falla cerrado); el runtime
/// inserta y cambia solo las columnas del despacho, nunca borra ni reasigna el Tenant; aprovisionamiento solo registra
/// eventos (las altas de una Sesión Privilegiada los escriben en su transacción) y Soporte no toca ninguna de las dos; un
/// mismo hecho no se registra dos veces y un suscriptor no procesa dos veces el mismo evento.
/// </summary>
public class BandejaSalidaBajoRuntimeTests : IAsyncLifetime
{
    private const string Eventos = "EventosBandejaSalida";
    private const string Procesamientos = "ProcesamientosEventoBandejaSalida";

    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Tenant _tenantX = new("Tenant propietario X");
    private readonly Tenant _tenantY = new("Tenant propietario Y");
    private readonly Guid _usuarioX = Guid.NewGuid();
    private readonly Guid _usuarioY = Guid.NewGuid();

    public async Task InitializeAsync()
    {
        await using var contexto = Contexto(_tenantX.Id);
        await contexto.Database.MigrateAsync();
        contexto.Tenants.AddRange(_tenantX, _tenantY);
        var roles = await contexto.Roles.ToDictionaryAsync(r => r.Name!, r => r.Id);
        Cuenta(contexto, _usuarioX, _tenantX.Id, roles[Roles.GestorCae]);
        Cuenta(contexto, _usuarioY, _tenantY.Id, roles[Roles.GestorCae]);
        await contexto.SaveChangesAsync();
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    [Theory]
    [InlineData(Eventos)]
    [InlineData(Procesamientos)]
    public async Task Las_dos_tablas_tienen_RLS_forzada_con_la_politica_de_aislamiento(string tabla)
    {
        await using var propietario = new NpgsqlConnection(_cadena);
        await propietario.OpenAsync();
        await using var orden = new NpgsqlCommand(
            $"""
            SELECT c.relrowsecurity, c.relforcerowsecurity,
                   (SELECT array_agg(p.polname::text ORDER BY p.polname) FROM pg_policy p WHERE p.polrelid = c.oid)
            FROM pg_class c WHERE c.oid = 'public."{tabla}"'::regclass;
            """, propietario);
        await using var lector = await orden.ExecuteReaderAsync();
        (await lector.ReadAsync()).Should().BeTrue();

        lector.GetBoolean(0).Should().BeTrue("ENABLE ROW LEVEL SECURITY");
        lector.GetBoolean(1).Should().BeTrue("FORCE ROW LEVEL SECURITY");
        lector.GetFieldValue<string[]>(2).Should().Equal("aislamiento_tenant");
    }

    [Fact]
    public async Task Los_privilegios_de_cada_rol_son_los_minimos_del_registro_y_del_despacho()
    {
        await using var propietario = new NpgsqlConnection(_cadena);
        await propietario.OpenAsync();

        async Task<bool> Tabla(string rol, string tabla, string privilegio)
        {
            await using var orden = new NpgsqlCommand(
                $"SELECT has_table_privilege(@rol, 'public.\"{tabla}\"', @privilegio)", propietario);
            orden.Parameters.AddWithValue("rol", rol);
            orden.Parameters.AddWithValue("privilegio", privilegio);
            return (bool)(await orden.ExecuteScalarAsync())!;
        }

        async Task<bool> Columna(string rol, string tabla, string columna)
        {
            await using var orden = new NpgsqlCommand(
                $"SELECT has_column_privilege(@rol, 'public.\"{tabla}\"', @columna, 'UPDATE')", propietario);
            orden.Parameters.AddWithValue("rol", rol);
            orden.Parameters.AddWithValue("columna", columna);
            return (bool)(await orden.ExecuteScalarAsync())!;
        }

        // Runtime: registra y despacha. Solo cambian las columnas del despacho; el hecho es inmutable.
        (await Tabla("cae_app_runtime", Eventos, "SELECT")).Should().BeTrue();
        (await Tabla("cae_app_runtime", Eventos, "INSERT")).Should().BeTrue();
        (await Tabla("cae_app_runtime", Eventos, "DELETE")).Should().BeFalse("la retención es un incremento propio");
        (await Tabla("cae_app_runtime", Eventos, "TRUNCATE")).Should().BeFalse();
        foreach (var columna in new[] { "Estado", "Intentos", "SiguienteIntentoEnUtc", "ReclamadoHastaUtc", "DespachadoEnUtc", "UltimoError" })
            (await Columna("cae_app_runtime", Eventos, columna)).Should().BeTrue(columna);
        foreach (var columna in new[] { "Id", "TenantId", "Tipo", "VersionEsquema", "AgregadoId", "Payload", "ClaveIdempotencia", "OcurridoEnUtc" })
            (await Columna("cae_app_runtime", Eventos, columna)).Should().BeFalse($"{columna}: el hecho registrado no se reescribe");

        (await Tabla("cae_app_runtime", Procesamientos, "SELECT")).Should().BeTrue();
        (await Tabla("cae_app_runtime", Procesamientos, "INSERT")).Should().BeTrue();
        foreach (var privilegio in new[] { "UPDATE", "DELETE", "TRUNCATE" })
            (await Tabla("cae_app_runtime", Procesamientos, privilegio)).Should().BeFalse($"una marca de procesado no cambia: {privilegio}");

        // Aprovisionamiento: solo registra; no lee ni despacha.
        (await Tabla("cae_app_aprovisionamiento", Eventos, "INSERT")).Should().BeTrue();
        foreach (var privilegio in new[] { "SELECT", "UPDATE", "DELETE" })
            (await Tabla("cae_app_aprovisionamiento", Eventos, privilegio)).Should().BeFalse($"aprovisionamiento no despacha: {privilegio}");
        foreach (var columna in new[] { "Estado", "Intentos", "SiguienteIntentoEnUtc", "ReclamadoHastaUtc", "DespachadoEnUtc", "UltimoError" })
            (await Columna("cae_app_aprovisionamiento", Eventos, columna)).Should().BeFalse($"aprovisionamiento no despacha: {columna}");
        foreach (var privilegio in new[] { "SELECT", "INSERT", "UPDATE", "DELETE" })
            (await Tabla("cae_app_aprovisionamiento", Procesamientos, privilegio)).Should().BeFalse($"aprovisionamiento: {privilegio}");

        foreach (var tabla in new[] { Eventos, Procesamientos })
            foreach (var privilegio in new[] { "SELECT", "INSERT", "UPDATE", "DELETE" })
                (await Tabla("cae_app_soporte", tabla, privilegio)).Should().BeFalse($"cae_app_soporte: {privilegio} en {tabla}");
    }

    [Fact]
    public async Task Cada_Tenant_ve_y_despacha_solo_sus_eventos()
    {
        var deX = await RegistrarAsync(_tenantX.Id, _usuarioX, "clave-x");
        var deY = await RegistrarAsync(_tenantY.Id, _usuarioY, "clave-y");

        await using (var contexto = Contexto(_tenantX.Id, _usuarioX))
        {
            (await contexto.EventosBandejaSalida.IgnoreQueryFilters().Select(e => e.Id).ToListAsync())
                .Should().Equal([deX], "RLS, sin el filtro de EF: solo los propios");
            (await contexto.Database.ExecuteSqlRawAsync(
                    $"UPDATE \"{Eventos}\" SET \"Estado\" = 1, \"DespachadoEnUtc\" = now() WHERE \"Id\" = {{0}}", deY))
                .Should().Be(0, "la RLS no deja al Tenant X despachar el evento del Y");
            (await contexto.Database.ExecuteSqlRawAsync(
                    $"UPDATE \"{Eventos}\" SET \"Estado\" = 1, \"DespachadoEnUtc\" = now() WHERE \"Id\" = {{0}}", deX))
                .Should().Be(1, "el suyo sí");
        }

        await using (var contexto = Contexto(_tenantY.Id, _usuarioY))
        {
            (await contexto.EventosBandejaSalida.IgnoreQueryFilters().Select(e => e.Id).ToListAsync()).Should().Equal([deY]);

            // Con el TenantId del otro: lo para el WITH CHECK de la política.
            var conTenantAjeno = () => MarcarProcesadoAsync(contexto, deX, _tenantX.Id, "suscriptor");
            (await conTenantAjeno.Should().ThrowAsync<PostgresException>())
                .Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);

            // Con su propio TenantId y el evento del otro: la FK se comprueba sin RLS, así que solo la FK compuesta con el
            // Tenant lo para. Con una FK de una sola columna esta marca entraría y bloquearía la del Tenant X.
            var conEventoAjeno = () => MarcarProcesadoAsync(contexto, deX, _tenantY.Id, "suscriptor");
            (await conEventoAjeno.Should().ThrowAsync<PostgresException>())
                .Which.SqlState.Should().Be(PostgresErrorCodes.ForeignKeyViolation);

            await MarcarProcesadoAsync(contexto, deY, _tenantY.Id, "suscriptor");
        }

        await using (var contexto = Contexto(_tenantX.Id, _usuarioX))
        {
            // El Tenant X marca su evento con el mismo suscriptor sin chocar con nada del Y, y no ve las marcas del Y.
            await MarcarProcesadoAsync(contexto, deX, _tenantX.Id, "suscriptor");
            (await contexto.ProcesamientosEventoBandejaSalida.IgnoreQueryFilters().Select(p => p.EventoId).ToListAsync())
                .Should().Equal([deX], "RLS: solo sus marcas");
        }
    }

    [Fact]
    public async Task Sin_Tenant_fijado_el_runtime_no_ve_ningun_evento()
    {
        var deX = await RegistrarAsync(_tenantX.Id, _usuarioX, "clave-x");
        var deY = await RegistrarAsync(_tenantY.Id, _usuarioY, "clave-y");
        await using (var contexto = Contexto(_tenantX.Id, _usuarioX))
            await MarcarProcesadoAsync(contexto, deX, _tenantX.Id, "suscriptor");
        await using (var contexto = Contexto(_tenantY.Id, _usuarioY))
            await MarcarProcesadoAsync(contexto, deY, _tenantY.Id, "suscriptor");

        // Control del instrumento: como propietario las filas están, así que un cero bajo runtime no es una tabla vacía.
        (await ContarAsync(_cadena, Eventos)).Should().Be(2);
        (await ContarAsync(_cadena, Procesamientos)).Should().Be(2);

        // Conexión directa del runtime, sin el interceptor que fija el contexto: app.tenant_id vacío.
        var runtime = BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena);
        (await ContarAsync(runtime, Eventos)).Should().Be(0, "falla cerrado: sin Tenant, cero eventos");
        (await ContarAsync(runtime, Procesamientos)).Should().Be(0, "falla cerrado: sin Tenant, cero marcas");
    }

    private static async Task<long> ContarAsync(string cadena, string tabla)
    {
        await using var conexion = new NpgsqlConnection(cadena);
        await conexion.OpenAsync();
        await using var orden = new NpgsqlCommand($"SELECT count(*) FROM \"{tabla}\"", conexion);
        return (long)(await orden.ExecuteScalarAsync())!;
    }

    [Fact]
    public async Task El_runtime_no_borra_ni_reasigna_el_Tenant_ni_reescribe_el_hecho()
    {
        await RegistrarAsync(_tenantX.Id, _usuarioX, "clave-x");
        await using var contexto = Contexto(_tenantX.Id, _usuarioX);

        foreach (var sentencia in new[]
                 {
                     $"DELETE FROM \"{Eventos}\"",
                     $"UPDATE \"{Eventos}\" SET \"TenantId\" = gen_random_uuid()",
                     $"UPDATE \"{Eventos}\" SET \"Payload\" = jsonb_build_object()",
                 })
        {
            (await FluentActions.Awaiting(() => contexto.Database.ExecuteSqlRawAsync(sentencia)).Should().ThrowAsync<PostgresException>())
                .Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege, sentencia);
        }
    }

    [Fact]
    public async Task Un_mismo_hecho_no_se_registra_dos_veces_y_un_suscriptor_no_procesa_dos_veces()
    {
        var evento = await RegistrarAsync(_tenantX.Id, _usuarioX, "clave-x");

        var repetido = () => RegistrarAsync(_tenantX.Id, _usuarioX, "clave-x");
        (await repetido.Should().ThrowAsync<PostgresException>()).Which.ConstraintName.Should().Be("UX_EventosBandejaSalida_Clave");

        // La misma clave en otro Tenant es otro hecho.
        await RegistrarAsync(_tenantY.Id, _usuarioY, "clave-x");

        await using var contexto = Contexto(_tenantX.Id, _usuarioX);
        await MarcarProcesadoAsync(contexto, evento, _tenantX.Id, "suscriptor-a");
        await MarcarProcesadoAsync(contexto, evento, _tenantX.Id, "suscriptor-b");
        var segundaVez = () => MarcarProcesadoAsync(contexto, evento, _tenantX.Id, "suscriptor-a");
        (await segundaVez.Should().ThrowAsync<PostgresException>())
            .Which.ConstraintName.Should().Be("UX_ProcesamientosEventoBandejaSalida_EventoSuscriptor");
    }

    [Theory]
    [InlineData("''", "'Inbound.Prueba'", "1", "'{}'", "CK_EventosBandejaSalida_ClaveNoVacia")]
    [InlineData("'   '", "'Inbound.Prueba'", "1", "'{}'", "CK_EventosBandejaSalida_ClaveNoVacia")]
    [InlineData("'k'", "' '", "1", "'{}'", "CK_EventosBandejaSalida_TipoNoVacio")]
    [InlineData("'k'", "'Inbound.Prueba'", "0", "'{}'", "CK_EventosBandejaSalida_VersionEsquema")]
    [InlineData("'k'", "'Inbound.Prueba'", "1", "'[]'", "CK_EventosBandejaSalida_PayloadObjeto")]
    public async Task Los_CHECK_rechazan_un_hecho_mal_formado(string clave, string tipo, string version, string payload, string restriccion)
    {
        await using var propietario = new NpgsqlConnection(_cadena);
        await propietario.OpenAsync();
        await using var orden = new NpgsqlCommand(
            $"""
            INSERT INTO "{Eventos}" ("Id", "TenantId", "Tipo", "VersionEsquema", "AgregadoId", "Payload", "ClaveIdempotencia",
                                     "OcurridoEnUtc", "Estado", "Intentos", "SiguienteIntentoEnUtc")
            VALUES (gen_random_uuid(), @tenant, {tipo}, {version}, gen_random_uuid(), {payload}::jsonb, {clave}, now(), 0, 0, now());
            """, propietario);
        orden.Parameters.AddWithValue("tenant", _tenantX.Id);

        var fallo = await FluentActions.Awaiting(() => orden.ExecuteNonQueryAsync()).Should().ThrowAsync<PostgresException>();
        fallo.Which.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
        fallo.Which.ConstraintName.Should().Be(restriccion);
    }

    [Theory]
    [InlineData("1", "NULL")]
    [InlineData("0", "now()")]
    [InlineData("2", "now()")]
    public async Task El_CHECK_exige_fecha_de_despacho_si_y_solo_si_esta_despachado(string estado, string despachadoEn)
    {
        await using var propietario = new NpgsqlConnection(_cadena);
        await propietario.OpenAsync();
        await using var orden = new NpgsqlCommand(
            $"""
            INSERT INTO "{Eventos}" ("Id", "TenantId", "Tipo", "VersionEsquema", "AgregadoId", "Payload", "ClaveIdempotencia",
                                     "OcurridoEnUtc", "Estado", "Intentos", "SiguienteIntentoEnUtc", "DespachadoEnUtc")
            VALUES (gen_random_uuid(), @tenant, 'Inbound.Prueba', 1, gen_random_uuid(), jsonb_build_object(), 'k', now(), {estado}, 0, now(), {despachadoEn});
            """, propietario);
        orden.Parameters.AddWithValue("tenant", _tenantX.Id);

        var fallo = await FluentActions.Awaiting(() => orden.ExecuteNonQueryAsync()).Should().ThrowAsync<PostgresException>();
        fallo.Which.ConstraintName.Should().Be("CK_EventosBandejaSalida_DespachadoCoherente");
    }

    // Registro bajo runtime con contexto firmado, como lo hará el comando.
    private async Task<Guid> RegistrarAsync(Guid tenantId, Guid usuario, string clave)
    {
        var id = Guid.NewGuid();
        await using var contexto = Contexto(tenantId, usuario);
        await contexto.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO "EventosBandejaSalida" ("Id", "TenantId", "Tipo", "VersionEsquema", "AgregadoId", "Payload", "ClaveIdempotencia",
                                                "OcurridoEnUtc", "Estado", "Intentos", "SiguienteIntentoEnUtc")
            VALUES ({id}, {tenantId}, 'Inbound.Prueba', 1, {Guid.NewGuid()}, {"{}"}::jsonb, {clave}, now(), 0, 0, now())
            """);
        return id;
    }

    private static Task<int> MarcarProcesadoAsync(CaeManagerDbContext contexto, Guid eventoId, Guid tenantId, string suscriptor) =>
        contexto.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO "ProcesamientosEventoBandejaSalida" ("Id", "TenantId", "EventoId", "Suscriptor", "ProcesadoEnUtc")
            VALUES ({Guid.NewGuid()}, {tenantId}, {eventoId}, {suscriptor}, now())
            """);

    private static void Cuenta(CaeManagerDbContext contexto, Guid id, Guid tenantId, Guid rolId)
    {
        contexto.Users.Add(new ApplicationUser
        {
            Id = id,
            TenantId = tenantId,
            UserName = $"{id:N}@caemanager.local",
            NormalizedUserName = $"{id:N}@CAEMANAGER.LOCAL",
            Email = $"{id:N}@caemanager.local",
            NormalizedEmail = $"{id:N}@CAEMANAGER.LOCAL",
            NombreCompleto = "Usuario",
            EmailConfirmed = true,
            SecurityStamp = Guid.NewGuid().ToString(),
            ConcurrencyStamp = Guid.NewGuid().ToString()
        });
        contexto.UserRoles.Add(new IdentityUserRole<Guid> { UserId = id, RoleId = rolId });
    }

    // Sin usuario: identidad propietaria (siembra y lectura de control). Con usuario: cae_app_runtime con contexto firmado.
    private CaeManagerDbContext Contexto(Guid tenantId, Guid? usuario = null)
    {
        ICurrentUserService? usuarioActual = usuario is { } id ? new CurrentUserServiceFalso(id, Roles.GestorCae, tenantOrigenId: tenantId) : null;
        var tenant = new TenantActualAmbiental { TenantId = tenantId };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(
            usuarioActual is null ? _cadena : BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena),
            n => n.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"));
        opciones.AddInterceptors(new TenantSelladoInterceptor(tenant));
        if (usuarioActual is not null)
            opciones.AddInterceptors(new TenantRlsConnectionInterceptor(tenant, new SinTenantSeleccionado(),
                usuarioActual, BaseDatosPostgresDePruebas.FirmanteContextoRls),
                new ConcurrenciaOptimistaInterceptor());
        return new(opciones.Options, new EphemeralDataProtectionProvider(), tenant);
    }

    private sealed class SinTenantSeleccionado : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => null;
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada => null;
    }
}
