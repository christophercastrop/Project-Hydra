using CaeManager.Application.Centros;
using CaeManager.Application.Centros.Queries.ObtenerCentros;
using CaeManager.Application.Common;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Centros;

/// <summary>
/// Los nombres alternativos de un Centro bajo RLS real, como <c>cae_app_runtime</c>: cada Tenant propietario ve los suyos,
/// la base rechaza apuntar uno en el Centro de otro Tenant, y el runtime los apunta y los quita pero no los cambia.
/// </summary>
public class CentrosAliasBajoRlsTests : IAsyncLifetime
{
    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private CaeManagerDbContext _propietario = null!;
    private CaeManagerDbContext _runtime = null!;
    private Guid _centroPropio;
    private Guid _centroAjeno;

    public async Task InitializeAsync()
    {
        var tenantPorAmbito = new TenantActualPorAmbito();
        _propietario = new CaeManagerDbContext(
            new DbContextOptionsBuilder<CaeManagerDbContext>()
                .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
                .AddInterceptors(new TenantSelladoInterceptor(tenantPorAmbito))
                .Options,
            new EphemeralDataProtectionProvider(), tenantPorAmbito);
        await _propietario.Database.MigrateAsync();

        var propio = new Tenant("Tenant propietario de la sesión");
        var ajeno = new Tenant("Tenant propietario ajeno");
        _propietario.Tenants.AddRange(propio, ajeno);
        await _propietario.SaveChangesAsync();

        _centroPropio = await SembrarAsync(propio.Id, "B10000032", "B20000030");
        _centroAjeno = await SembrarAsync(ajeno.Id, "B10000032", "B20000030");

        var tenantDeLaPeticion = new TenantActualDeLaPeticion(propio.Id);
        _runtime = new CaeManagerDbContext(
            new DbContextOptionsBuilder<CaeManagerDbContext>()
                .UseNpgsql(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadenaConexion))
                .AddInterceptors(
                    new TenantSelladoInterceptor(tenantDeLaPeticion),
                    new TenantRlsConnectionInterceptor(
                        tenantDeLaPeticion, new SinClienteActivo(), new CurrentUserServiceFalso(Guid.NewGuid(), tenantOrigenId: propio.Id),
                        BaseDatosPostgresDePruebas.FirmanteContextoRls))
                .Options,
            new EphemeralDataProtectionProvider(), tenantDeLaPeticion);
    }

    public async Task DisposeAsync()
    {
        await _runtime.DisposeAsync();
        await _propietario.DisposeAsync();
        await BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);
    }

    private async Task<Guid> SembrarAsync(Guid tenantId, string cifCliente, string cifEmpresa)
    {
        using var ambito = AmbitoTenantExplicito.Establecer(tenantId);
        var cliente = Empresa.CrearComoCliente("Cliente de prueba S.L.", cifCliente, false, null, null);
        var empresa = new Empresa("Empresa de prueba S.L.", cifEmpresa);
        _propietario.ParametrosSistema.Add(new ParametroSistema(30, 15));
        _propietario.Empresas.AddRange(cliente, empresa);
        await _propietario.SaveChangesAsync();
        var centro = new Centro(cliente.Id, empresa.Id, "Planta Norte");
        _propietario.Centros.Add(centro);
        await _propietario.SaveChangesAsync();
        _propietario.CentrosAlias.Add(Alias(centro.Id, "Río Claro"));
        await _propietario.SaveChangesAsync();
        return centro.Id;
    }

    private static CentroAlias Alias(Guid centroId, string texto) =>
        new(centroId, texto, ClaseAliasCentro.OtroNombre, OrigenAliasCentro.Correo, Guid.NewGuid(), DateTime.UtcNow);

    [Fact]
    public async Task Cada_Tenant_ve_solo_sus_nombres_aunque_se_salten_los_filtros()
    {
        (await _runtime.CentrosAlias.IgnoreQueryFilters().Select(a => a.CentroId).ToListAsync()).Should().Equal(_centroPropio);
        (await _propietario.CentrosAlias.IgnoreQueryFilters().CountAsync()).Should().Be(2, "control: los dos Tenants tienen el suyo");
    }

    [Fact]
    public async Task El_runtime_apunta_y_quita_los_suyos()
    {
        var alias = Alias(_centroPropio, "Nave 3");
        _runtime.CentrosAlias.Add(alias);
        await _runtime.SaveChangesAsync();
        _runtime.CentrosAlias.Remove(alias);
        await _runtime.SaveChangesAsync();

        (await _runtime.CentrosAlias.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task No_se_puede_apuntar_un_nombre_en_el_Centro_de_otro_Tenant()
    {
        _runtime.CentrosAlias.Add(Alias(_centroAjeno, "Nave 3"));

        (await FluentActions.Awaiting(() => _runtime.SaveChangesAsync()).Should().ThrowAsync<DbUpdateException>())
            .WithInnerException<PostgresException>().Which.SqlState.Should().Be(PostgresErrorCodes.ForeignKeyViolation);
    }

    [Fact]
    public async Task El_runtime_no_puede_cambiar_un_nombre_ya_apuntado()
    {
        var cambiar = () => _runtime.Database.ExecuteSqlRawAsync("""UPDATE "CentrosAlias" SET "Texto" = 'Otro'""");

        (await cambiar.Should().ThrowAsync<PostgresException>())
            .Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
    }

    /// <summary>Sin este permiso, cualquier búsqueda de Centros fallaría entera en una Sesión Privilegiada de Soporte TALVEG.</summary>
    [Fact]
    public async Task Soporte_TALVEG_los_lee_y_no_los_toca()
    {
        async Task<bool> PuedeAsync(string rol, string permiso) => await _propietario.Database
            .SqlQuery<bool>($"""SELECT has_table_privilege({rol}, 'public."CentrosAlias"', {permiso}) AS "Value" """).SingleAsync();

        (await PuedeAsync("cae_app_soporte", "SELECT")).Should().BeTrue();
        (await PuedeAsync("cae_app_soporte", "INSERT")).Should().BeFalse();
        (await PuedeAsync("cae_app_soporte", "UPDATE")).Should().BeFalse();
        (await PuedeAsync("cae_app_soporte", "DELETE")).Should().BeFalse();
        (await PuedeAsync("cae_app_aprovisionamiento", "SELECT")).Should().BeFalse();
    }

    [Fact]
    public async Task El_listado_no_encuentra_por_un_no_confundir_ni_si_se_pide_sin_nombres_apuntados()
    {
        _runtime.CentrosAlias.Add(new CentroAlias(
            _centroPropio, "Monte Alto", ClaseAliasCentro.NoConfundir, OrigenAliasCentro.Correo, Guid.NewGuid(), DateTime.UtcNow));
        await _runtime.SaveChangesAsync();
        var handler = Listado("GestorCae");

        (await handler.Handle(new ObtenerCentrosQuery("monte alto", null), CancellationToken.None)).Elementos.Should().BeEmpty();
        (await handler.Handle(new ObtenerCentrosQuery("rio claro", null, BuscarPorNombresApuntados: false), CancellationToken.None))
            .Elementos.Should().BeEmpty();
        (await handler.Handle(new ObtenerCentrosQuery("rio claro", null), CancellationToken.None)).Elementos.Should().ContainSingle("control");
    }

    private ObtenerCentrosQueryHandler Listado(string rol) => new(_runtime, _runtime, new AlcanceDatosServiceFalso(),
        new CalculoEstadoCentroService(_runtime, _runtime, _runtime, _runtime, _runtime, _runtime, _runtime, _runtime, _runtime),
        new CaeManager.Application.EstadoMaterializado.LectorEstadoCentros(_runtime), PoliticaNotaInternaPruebas.Con(rol));

    [Theory]
    [InlineData("GestorCae", 1)]
    [InlineData("Cliente", 0)]
    public async Task El_listado_encuentra_por_un_nombre_apuntado_solo_a_quien_puede_leerlos(string rol, int esperados)
    {
        var handler = Listado(rol);

        (await handler.Handle(new ObtenerCentrosQuery("rio claro", null), CancellationToken.None)).Elementos.Should().HaveCount(esperados);
        (await handler.Handle(new ObtenerCentrosQuery("planta norte", null), CancellationToken.None)).Elementos.Should().ContainSingle();
    }

    private sealed class TenantActualPorAmbito : ITenantActual
    {
        public Guid? TenantId => AmbitoTenantExplicito.TenantIdActual;
    }

    private sealed class TenantActualDeLaPeticion(Guid tenantDeLaSesion) : ITenantActual
    {
        public Guid? TenantId => AmbitoTenantExplicito.TenantIdActual ?? tenantDeLaSesion;
    }

    private sealed class SinClienteActivo : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => null;
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada => null;
    }
}