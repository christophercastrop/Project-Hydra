using CaeManager.Application.Common;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AccesoFisico;

/// <summary>
/// Plantilla de credencial (AF-16a) bajo <c>cae_app_runtime</c> con contexto firmado. X e Y son dos Tenants TCE: cada uno
/// guarda la suya y ninguno ve la del otro. Lo que prueba la base: PlantillasCredencial tiene RLS forzada con la política de
/// aislamiento; el runtime lee, inserta y cambia solo la configuración, nunca borra ni reasigna el Tenant, y Soporte y
/// aprovisionamiento no tocan la tabla; el índice único deja una sola por Tenant; y el CHECK de lista blanca rechaza, aunque la
/// escritura se salte el dominio, cualquier campo que no sea uno de los ocho (un dato médico o el motivo de un bloqueo).
/// </summary>
public class PlantillasCredencialBajoRuntimeTests : IAsyncLifetime
{
    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Tenant _tceX = new("Tenant TCE X");
    private readonly Tenant _tceY = new("Tenant TCE Y");
    private readonly Guid _usuarioX = Guid.NewGuid();
    private readonly Guid _usuarioY = Guid.NewGuid();

    public async Task InitializeAsync()
    {
        await using var contexto = Contexto(_tceX.Id);
        await contexto.Database.MigrateAsync();
        contexto.Tenants.AddRange(_tceX, _tceY);
        var roles = await contexto.Roles.ToDictionaryAsync(r => r.Name!, r => r.Id);
        Cuenta(contexto, _usuarioX, _tceX.Id, roles[Roles.GestorCae]);
        Cuenta(contexto, _usuarioY, _tceY.Id, roles[Roles.GestorCae]);
        await contexto.SaveChangesAsync();
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    [Fact]
    public async Task PlantillasCredencial_tiene_RLS_forzada_con_la_politica_de_aislamiento()
    {
        await using var propietario = new NpgsqlConnection(_cadena);
        await propietario.OpenAsync();
        await using var orden = new NpgsqlCommand(
            """
            SELECT c.relrowsecurity, c.relforcerowsecurity,
                   (SELECT array_agg(p.polname::text ORDER BY p.polname) FROM pg_policy p WHERE p.polrelid = c.oid)
            FROM pg_class c WHERE c.oid = 'public."PlantillasCredencial"'::regclass;
            """, propietario);
        await using var lector = await orden.ExecuteReaderAsync();
        (await lector.ReadAsync()).Should().BeTrue();

        lector.GetBoolean(0).Should().BeTrue("ENABLE ROW LEVEL SECURITY");
        lector.GetBoolean(1).Should().BeTrue("FORCE ROW LEVEL SECURITY");
        lector.GetFieldValue<string[]>(2).Should().Equal("aislamiento_tenant");
    }

    [Fact]
    public async Task El_runtime_cambia_solo_la_configuracion_nunca_borra_y_Soporte_no_la_toca()
    {
        await using var propietario = new NpgsqlConnection(_cadena);
        await propietario.OpenAsync();

        async Task<bool> Tabla(string rol, string privilegio)
        {
            await using var orden = new NpgsqlCommand(
                "SELECT has_table_privilege(@rol, 'public.\"PlantillasCredencial\"', @privilegio)", propietario);
            orden.Parameters.AddWithValue("rol", rol);
            orden.Parameters.AddWithValue("privilegio", privilegio);
            return (bool)(await orden.ExecuteScalarAsync())!;
        }

        async Task<bool> Columna(string rol, string columna)
        {
            await using var orden = new NpgsqlCommand(
                "SELECT has_column_privilege(@rol, 'public.\"PlantillasCredencial\"', @columna, 'UPDATE')", propietario);
            orden.Parameters.AddWithValue("rol", rol);
            orden.Parameters.AddWithValue("columna", columna);
            return (bool)(await orden.ExecuteScalarAsync())!;
        }

        (await Tabla("cae_app_runtime", "SELECT")).Should().BeTrue();
        (await Tabla("cae_app_runtime", "INSERT")).Should().BeTrue();
        (await Tabla("cae_app_runtime", "DELETE")).Should().BeFalse("la plantilla se reconfigura, no se borra");
        (await Tabla("cae_app_runtime", "TRUNCATE")).Should().BeFalse();
        foreach (var columna in new[] { "CamposOpcionales", "TextoLibre", "Color", "ActualizadaPorUsuarioId", "ActualizadaEnUtc", "Version" })
            (await Columna("cae_app_runtime", columna)).Should().BeTrue(columna);
        foreach (var columna in new[] { "Id", "TenantId", "CreadoEnUtc", "EstaEliminado", "EliminadoEnUtc", "EliminadoPorUsuarioId" })
            (await Columna("cae_app_runtime", columna)).Should().BeFalse($"{columna}: ni el Tenant ni la identidad se reescriben");

        foreach (var rol in new[] { "cae_app_soporte", "cae_app_aprovisionamiento" })
            foreach (var privilegio in new[] { "SELECT", "INSERT", "UPDATE", "DELETE" })
                (await Tabla(rol, privilegio)).Should().BeFalse($"{rol}: {privilegio}");

        // Y de verdad bajo runtime con contexto firmado: DELETE y reasignar el Tenant responden 42501.
        await GuardarAsync(_tceX.Id, _usuarioX, [CampoOpcionalCredencial.Foto], null);
        await using var contexto = Contexto(_tceX.Id, _usuarioX);
        foreach (var sentencia in new[]
                 {
                     "DELETE FROM \"PlantillasCredencial\"",
                     "UPDATE \"PlantillasCredencial\" SET \"TenantId\" = gen_random_uuid()",
                 })
        {
            (await FluentActions.Awaiting(() => contexto.Database.ExecuteSqlRawAsync(sentencia)).Should().ThrowAsync<PostgresException>())
                .Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege, sentencia);
        }
    }

    [Fact]
    public async Task Dos_Tenants_TCE_guardan_cada_uno_la_suya_y_ninguno_ve_la_del_otro()
    {
        var deX = await GuardarAsync(_tceX.Id, _usuarioX, [CampoOpcionalCredencial.Foto], null);
        var deY = await GuardarAsync(_tceY.Id, _usuarioY, [CampoOpcionalCredencial.TextoLibre], "Casco obligatorio");

        await using (var contexto = Contexto(_tceX.Id, _usuarioX))
        {
            (await contexto.PlantillasCredencial.IgnoreQueryFilters().Select(p => p.Id).ToListAsync())
                .Should().Equal([deX], "RLS, sin el filtro de EF: solo la propia");
            var leida = await new PlantillaCredencialRepository(contexto).ObtenerAsync();
            leida!.CamposOpcionales.Should().Equal(CampoOpcionalCredencial.Foto);
            leida.TextoLibre.Should().BeNull();
        }

        await using (var contexto = Contexto(_tceY.Id, _usuarioY))
        {
            (await contexto.PlantillasCredencial.IgnoreQueryFilters().Select(p => p.Id).ToListAsync())
                .Should().Equal([deY], "el otro Tenant TCE ve solo la suya");
            (await contexto.Database
                    .ExecuteSqlRawAsync("UPDATE \"PlantillasCredencial\" SET \"TextoLibre\" = NULL, \"CamposOpcionales\" = ARRAY[]::text[] WHERE \"Id\" = {0}", deX))
                .Should().Be(0, "la RLS no deja al Tenant Y tocar la plantilla del X");
        }
    }

    [Fact]
    public async Task Reconfigurar_por_el_repositorio_actualiza_la_misma_fila()
    {
        var id = await GuardarAsync(_tceX.Id, _usuarioX, [CampoOpcionalCredencial.Foto], null);

        await using (var contexto = Contexto(_tceX.Id, _usuarioX))
        {
            var plantilla = await new PlantillaCredencialRepository(contexto).ObtenerAsync();
            plantilla!.Configurar(
                [CampoOpcionalCredencial.CentrosAutorizados, CampoOpcionalCredencial.TextoLibre], "Casco", _usuarioX, DateTime.UtcNow);
            await contexto.SaveChangesAsync();
        }

        await using (var contexto = Contexto(_tceX.Id, _usuarioX))
        {
            var plantilla = await new PlantillaCredencialRepository(contexto).ObtenerAsync();
            plantilla!.Id.Should().Be(id);
            plantilla.CamposOpcionales.Should().Equal(CampoOpcionalCredencial.CentrosAutorizados, CampoOpcionalCredencial.TextoLibre);
            plantilla.TextoLibre.Should().Be("Casco");
        }
    }

    [Fact]
    public async Task Una_segunda_plantilla_en_el_mismo_Tenant_choca_con_el_indice_unico()
    {
        await GuardarAsync(_tceX.Id, _usuarioX, [CampoOpcionalCredencial.Foto], null);

        var segunda = () => GuardarAsync(_tceX.Id, _usuarioX, [CampoOpcionalCredencial.FechaValidez], null);

        (await segunda.Should().ThrowAsync<DbUpdateException>()).WithInnerException<PostgresException>()
            .Which.SqlState.Should().Be(PostgresErrorCodes.UniqueViolation);
    }

    [Theory]
    [InlineData("AptitudMedica")]
    [InlineData("MotivoBloqueo")]
    [InlineData("foto")]
    public async Task El_CHECK_rechaza_cualquier_campo_fuera_de_la_lista_blanca_aunque_se_salte_el_dominio(string campo)
    {
        var restriccion = await InsertarComoPropietarioAsync($"{{Foto,{campo}}}", null);

        restriccion.Should().Be("CK_PlantillasCredencial_SoloCamposPermitidos");
    }

    [Theory]
    [InlineData("{TextoLibre}", null)]
    [InlineData("{TextoLibre}", "   ")]
    [InlineData("{Foto}", "Texto sin su campo")]
    [InlineData("{Foto}", "")]
    [InlineData("{Foto}", "   ")]
    public async Task El_CHECK_exige_texto_libre_si_y_solo_si_su_campo_esta_activo(string campos, string? texto)
    {
        var restriccion = await InsertarComoPropietarioAsync(campos, texto);

        restriccion.Should().Be("CK_PlantillasCredencial_TextoLibreCoherente");
    }

    [Theory]
    [InlineData("Talveg")]
    [InlineData("azul")]
    [InlineData("#5B2347")]
    [InlineData("")]
    public async Task El_CHECK_rechaza_un_color_fuera_de_los_seis_aunque_se_salte_el_dominio(string color)
    {
        var restriccion = await InsertarComoPropietarioAsync("{Foto}", null, color);

        restriccion.Should().Be("CK_PlantillasCredencial_ColorPermitido");
    }

    [Fact]
    public async Task Los_seis_colores_se_guardan_y_se_leen_por_el_repositorio_y_sin_elegir_ninguno_es_azul()
    {
        await GuardarAsync(_tceX.Id, _usuarioX, [CampoOpcionalCredencial.Foto], null);
        (await ColorAsync()).Should().Be(ColorCarne.Azul);

        foreach (var color in Enum.GetValues<ColorCarne>().OrderDescending())
        {
            await using (var contexto = Contexto(_tceX.Id, _usuarioX))
            {
                (await new PlantillaCredencialRepository(contexto).ObtenerAsync())!.CambiarColor(color, _usuarioX, DateTime.UtcNow);
                await contexto.SaveChangesAsync();
            }

            (await ColorAsync()).Should().Be(color);
        }

        async Task<ColorCarne> ColorAsync()
        {
            await using var contexto = Contexto(_tceX.Id, _usuarioX);
            return (await new PlantillaCredencialRepository(contexto).ObtenerAsync())!.Color;
        }
    }

    private async Task<string> InsertarComoPropietarioAsync(string campos, string? texto, string color = "Azul")
    {
        await using var propietario = new NpgsqlConnection(_cadena);
        await propietario.OpenAsync();
        await using var orden = new NpgsqlCommand(
            """
            INSERT INTO "PlantillasCredencial"
                ("Id", "TenantId", "CamposOpcionales", "TextoLibre", "ActualizadaPorUsuarioId", "ActualizadaEnUtc",
                 "CreadoEnUtc", "Version", "EstaEliminado", "Color")
            VALUES (gen_random_uuid(), @tenant, @campos::text[], @texto, gen_random_uuid(), now(), now(), gen_random_uuid(), false, @color);
            """, propietario);
        orden.Parameters.AddWithValue("tenant", _tceX.Id);
        orden.Parameters.AddWithValue("campos", campos);
        orden.Parameters.AddWithValue("color", color);
        orden.Parameters.AddWithValue("texto", (object?)texto ?? DBNull.Value);
        var fallo = await FluentActions.Awaiting(() => orden.ExecuteNonQueryAsync()).Should().ThrowAsync<PostgresException>();
        fallo.Which.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
        return fallo.Which.ConstraintName!;
    }

    private async Task<Guid> GuardarAsync(Guid tenantId, Guid usuario, CampoOpcionalCredencial[] campos, string? texto)
    {
        await using var contexto = Contexto(tenantId, usuario);
        var plantilla = PlantillaCredencial.Crear(campos, texto, usuario, DateTime.UtcNow);
        new PlantillaCredencialRepository(contexto).Agregar(plantilla);
        await contexto.SaveChangesAsync();
        return plantilla.Id;
    }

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
