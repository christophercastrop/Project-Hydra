using CaeManager.Application.Common;
using CaeManager.Domain.Common;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Infrastructure.Persistence.Repositories;
using CaeManager.IntegrationTests.Arranque;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Archivos;

/// <summary>
/// La RLS <c>aislamiento_tenant</c> y los grants de la migración <c>AnadeArchivosPendientesDeReferencia</c> (issue #2123),
/// medidos como <c>cae_app_runtime</c>: el outbox es del Tenant propietario, un Tenant no ve, no escribe ni borra las
/// filas de otro, el runtime no las cambia, y ni Soporte TALVEG ni el aprovisionamiento las leen, apuntan o borran.
/// </summary>
public class ArchivosPendientesDeReferenciaRlsTests : IAsyncLifetime
{
    private const string PermisoDenegado = "42501";

    private readonly Guid _usuario = Guid.NewGuid();
    private ArnesDeArranqueRuntime _arnes = null!;
    private Guid _tenantA;
    private Guid _tenantB;

    public async Task InitializeAsync()
    {
        _arnes = await ArnesDeArranqueRuntime.CrearAsync(datosDePruebaActivos: false);

        var tenantActual = new TenantActualPorAmbito();
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_arnes.CadenaPropietario, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(tenantActual))
            .Options;
        await using var propietario = new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), tenantActual);
        var a = new Tenant("Tenant A");
        var b = new Tenant("Tenant B");
        propietario.Tenants.AddRange(a, b);
        await propietario.SaveChangesAsync();
        (_tenantA, _tenantB) = (a.Id, b.Id);
    }

    public async Task DisposeAsync() => await _arnes.DisposeAsync();

    [Fact]
    public async Task Un_Tenant_no_ve_ni_borra_las_filas_de_otro_y_no_escribe_en_su_nombre()
    {
        await using (var a = await AbrirComoRuntimeAsync(_tenantA))
            (await EjecutarAsync(a, Insertar(_tenantA, "a/huerfano.pdf"))).Should().BeNull("control positivo: el Tenant A apunta lo suyo");

        (await ContarAsync(_tenantA)).Should().Be(1, "control positivo de la RLS");
        (await ContarAsync(_tenantB)).Should().Be(0, "el Tenant B no ve las filas del Tenant A");

        await using (var b = await AbrirComoRuntimeAsync(_tenantB))
        {
            await using var borrar = b.CreateCommand();
            borrar.CommandText = """DELETE FROM "ArchivosPendientesDeReferencia";""";
            (await borrar.ExecuteNonQueryAsync()).Should().Be(0, "USING de aislamiento_tenant: el Tenant B no borra filas del Tenant A");
            (await EjecutarAsync(b, Insertar(_tenantA, "a/colada.pdf"))).Should().Be(PermisoDenegado,
                "WITH CHECK de aislamiento_tenant: el Tenant B no escribe filas del Tenant A");
        }

        (await ContarAsync(_tenantA)).Should().Be(1, "la fila del Tenant A sigue intacta");
    }

    [Fact]
    public async Task El_runtime_apunta_lee_y_borra_pero_no_cambia_filas()
    {
        await using var a = await AbrirComoRuntimeAsync(_tenantA);
        (await EjecutarAsync(a, Insertar(_tenantA, "a/x.pdf"))).Should().BeNull();
        (await EjecutarAsync(a, """UPDATE "ArchivosPendientesDeReferencia" SET "GuardadoEnUtc" = now() - interval '2 days';"""))
            .Should().Be(PermisoDenegado, "nadie adelanta el barrido de una fila: el runtime no tiene UPDATE");
        (await EjecutarAsync(a, """DELETE FROM "ArchivosPendientesDeReferencia";""")).Should().BeNull("control positivo: el runtime borra las suyas");
        (await ContarAsync(_tenantA)).Should().Be(0);
    }

    [Fact]
    public async Task El_registro_apunta_con_la_hora_de_la_base_y_repetir_la_clave_no_la_cambia()
    {
        var clave = $"{_tenantA:N}/subida.pdf";
        await ApuntarAsync(_tenantA, clave);
        await using var a = await AbrirComoRuntimeAsync(_tenantA);
        var primera = await HoraAsync(a, clave);

        await ApuntarAsync(_tenantA, clave);

        (await ContarAsync(_tenantA)).Should().Be(1);
        (await HoraAsync(a, clave)).Should().Be(primera, "un reintento no da más plazo");
        await using var margen = a.CreateCommand();
        margen.CommandText = """SELECT bool_and("GuardadoEnUtc" BETWEEN now() - interval '1 minute' AND now()) FROM "ArchivosPendientesDeReferencia";""";
        (await margen.ExecuteScalarAsync()).Should().Be(true);
    }

    [Fact]
    public async Task El_registro_no_apunta_en_nombre_de_otro_Tenant()
    {
        var apuntar = () => ApuntarAsync(_tenantB, $"{_tenantB:N}/colada.pdf", activo: _tenantA);

        (await apuntar.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PermisoDenegado);
    }

    private async Task ApuntarAsync(Guid tenant, string clave, Guid? activo = null)
    {
        var tenantActual = new TenantActualAmbiental { TenantId = activo ?? tenant };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(BaseDatosPostgresDePruebas.CadenaComoRuntime(_arnes.CadenaPropietario))
            .AddInterceptors(new TenantRlsConnectionInterceptor(
                tenantActual, new SinClienteActivo(), new CurrentUserServiceFalso(_usuario, Roles.Administrador, tenantOrigenId: tenantActual.TenantId),
                BaseDatosPostgresDePruebas.FirmanteContextoRls))
            .Options;
        await using var contexto = new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), tenantActual);
        await new RegistroArchivosPendientes(contexto).ApuntarAsync(tenant, clave, CancellationToken.None);
    }

    private static async Task<DateTime> HoraAsync(NpgsqlConnection conexion, string clave)
    {
        await using var consulta = conexion.CreateCommand();
        consulta.CommandText = """SELECT "GuardadoEnUtc" FROM "ArchivosPendientesDeReferencia" WHERE "Clave" = @clave;""";
        consulta.Parameters.AddWithValue("clave", clave);
        return (DateTime)(await consulta.ExecuteScalarAsync())!;
    }

    [Theory]
    [InlineData("cae_app_soporte")]
    [InlineData("cae_app_aprovisionamiento")]
    public async Task Soporte_TALVEG_y_aprovisionamiento_no_tocan_el_outbox(string rol)
    {
        await using var conexion = new NpgsqlConnection(_arnes.CadenaPropietario);
        await conexion.OpenAsync();
        (await EjecutarAsync(conexion, $"SET ROLE {rol};")).Should().BeNull();
        await ContextoRlsDePruebas.FijarAsync(conexion, tenantId: _tenantA, usuarioId: _usuario);
        (await EjecutarAsync(conexion, """SELECT count(*) FROM "ArchivosPendientesDeReferencia";"""))
            .Should().Be(PermisoDenegado, $"la migración no concede SELECT a {rol}");
        (await EjecutarAsync(conexion, Insertar(_tenantA, "a/rol.pdf")))
            .Should().Be(PermisoDenegado, $"la migración no concede INSERT a {rol}");
        (await EjecutarAsync(conexion, """DELETE FROM "ArchivosPendientesDeReferencia";"""))
            .Should().Be(PermisoDenegado, $"la migración no concede DELETE a {rol}");
    }

    private static string Insertar(Guid tenant, string clave) =>
        $"""INSERT INTO "ArchivosPendientesDeReferencia" ("Id", "Clave", "GuardadoEnUtc", "TenantId") VALUES ('{Guid.NewGuid()}', '{clave}', now(), '{tenant}');""";

    private static async Task<string?> EjecutarAsync(NpgsqlConnection conexion, string sql)
    {
        await using var comando = conexion.CreateCommand();
        comando.CommandText = sql;
        return await Record.ExceptionAsync(() => comando.ExecuteNonQueryAsync()) switch
        {
            null => null,
            PostgresException e => e.SqlState,
            var otra => throw otra,
        };
    }

    private async Task<long> ContarAsync(Guid tenant)
    {
        await using var conexion = await AbrirComoRuntimeAsync(tenant);
        await using var consulta = conexion.CreateCommand();
        consulta.CommandText = """SELECT count(*) FROM "ArchivosPendientesDeReferencia";""";
        return (long)(await consulta.ExecuteScalarAsync())!;
    }

    private async Task<NpgsqlConnection> AbrirComoRuntimeAsync(Guid tenant)
    {
        var conexion = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(_arnes.CadenaPropietario));
        await conexion.OpenAsync();
        await ContextoRlsDePruebas.FijarAsync(conexion, tenantId: tenant, usuarioId: _usuario);
        return conexion;
    }

    private sealed class SinClienteActivo : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => null;
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada => null;
    }

    private sealed class TenantActualPorAmbito : ITenantActual
    {
        public Guid? TenantId => AmbitoTenantExplicito.TenantIdActual;
    }
}
