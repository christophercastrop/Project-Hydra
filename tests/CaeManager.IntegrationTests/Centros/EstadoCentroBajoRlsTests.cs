using CaeManager.Application.Centros;
using CaeManager.Application.Centros.Queries.ObtenerEstadoCentro;
using CaeManager.Application.Common;
using CaeManager.Application.Plataforma;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Centros;

/// <summary>
/// El estado de un Centro, leído <b>como <c>cae_app_runtime</c></b> con los interceptores de producción y el
/// <see cref="AlcanceDatosService"/> real (mismo arnés que <c>ConversacionesDeCentroBajoRlsTests</c>). La sesión es de un
/// Administrador, con alcance total en su Tenant propietario: solo tiene estado un Centro que existe en él. La siembra va como
/// propietario de la base.
/// </summary>
public class EstadoCentroBajoRlsTests : IAsyncLifetime
{
    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private CaeManagerDbContext _propietario = null!;
    private TenantActualDeLaPeticion _tenantDeLaPeticion = null!;
    private Guid _tenantSesion;
    private Guid _tenantAjeno;

    public async Task InitializeAsync()
    {
        _propietario = CrearPropietario();
        await _propietario.Database.MigrateAsync();

        var tenantSesion = new Tenant("Tenant propietario de la sesión");
        var tenantAjeno = new Tenant("Tenant propietario ajeno");
        _propietario.Tenants.AddRange(tenantSesion, tenantAjeno);
        await _propietario.SaveChangesAsync();
        (_tenantSesion, _tenantAjeno) = (tenantSesion.Id, tenantAjeno.Id);
        _tenantDeLaPeticion = new TenantActualDeLaPeticion(_tenantSesion);

        // El cálculo del estado lee los umbrales del Tenant propietario de la sesión.
        using var ambito = AmbitoTenantExplicito.Establecer(_tenantSesion);
        _propietario.ParametrosSistema.Add(new ParametroSistema(umbralAmbarDias: 30, umbralRojoDias: 7));
        await _propietario.SaveChangesAsync();
    }

    public async Task DisposeAsync()
    {
        await _propietario.DisposeAsync();
        await BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);
    }

    [Fact]
    public async Task Un_Centro_propio_sin_causas_es_Vigente()
    {
        var centro = await CentroAsync(_tenantSesion, "Planta Springfield");

        var estado = await LeerAsync(centro);

        estado.Should().NotBeNull();
        estado!.Estado.Should().Be(EstadoCentro.Vigente);
        estado.Causas.Should().BeEmpty();
    }

    [Fact]
    public async Task El_Centro_de_otro_Tenant_no_tiene_estado_y_RLS_oculta_su_fila()
    {
        var ajeno = await CentroAsync(_tenantAjeno, "Planta Shelbyville");

        (await LeerAsync(ajeno)).Should().BeNull("un Centro de otro Tenant propietario no es un Centro Vigente");

        // Control del instrumento: el Centro existe; sin el filtro global de EF solo RLS puede ocultarlo.
        (await _propietario.Centros.IgnoreQueryFilters().CountAsync(c => c.Id == ajeno && c.TenantId == _tenantAjeno)).Should().Be(1);
        await using var runtime = CrearRuntime();
        (await runtime.Centros.IgnoreQueryFilters().CountAsync(c => c.Id == ajeno)).Should().Be(0);
    }

    [Fact]
    public async Task Un_Centro_eliminado_no_tiene_estado()
    {
        var eliminado = await CentroAsync(_tenantSesion, "Planta Springfield", eliminado: true);

        (await LeerAsync(eliminado)).Should().BeNull();

        // Control del instrumento: la fila sigue en el Tenant de la sesión y RLS la deja leer; la excluye la baja lógica.
        await using var runtime = CrearRuntime();
        (await runtime.Centros.IgnoreQueryFilters().CountAsync(c => c.Id == eliminado && c.EstaEliminado)).Should().Be(1);
    }

    [Fact]
    public async Task Un_Centro_que_no_existe_no_tiene_estado() =>
        (await LeerAsync(Guid.NewGuid())).Should().BeNull();

    private async Task<EstadoCentroDto?> LeerAsync(Guid centroId)
    {
        await using var c = CrearRuntime();
        var usuario = new CurrentUserServiceFalso(Guid.NewGuid(), Roles.Administrador, tenantOrigenId: _tenantSesion);
        var alcance = new AlcanceDatosService(c, usuario, _tenantDeLaPeticion, new SesionPrivilegiadaAusente());
        (await alcance.ObtenerCentroIdsVisiblesAsync()).Should().BeNull("la sesión tiene alcance total: decide la existencia del Centro");
        return await new ObtenerEstadoCentroQueryHandler(new CalculoEstadoCentroService(c, c, c, c, c, c, c, c, c), c, alcance)
            .Handle(new ObtenerEstadoCentroQuery(centroId), CancellationToken.None);
    }

    private async Task<Guid> CentroAsync(Guid tenantId, string nombre, bool eliminado = false)
    {
        using var ambito = AmbitoTenantExplicito.Establecer(tenantId);
        var cliente = Empresa.CrearComoCliente($"Cliente de {nombre}", "B10000016", false, null, null);
        var empresa = new Empresa($"Empresa de {nombre}");
        _propietario.Empresas.AddRange(cliente, empresa);
        await _propietario.SaveChangesAsync();

        var centro = new Centro(cliente.Id, empresa.Id, nombre);
        _propietario.Centros.Add(centro);
        await _propietario.SaveChangesAsync();

        if (eliminado)
        {
            centro.MarcarComoEliminado(Guid.NewGuid());
            await _propietario.SaveChangesAsync();
        }

        return centro.Id;
    }

    private CaeManagerDbContext CrearPropietario()
    {
        var tenant = new TenantActualPorAmbito();
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(tenant))
            .Options;
        return new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), tenant);
    }

    private CaeManagerDbContext CrearRuntime()
    {
        var usuario = new CurrentUserServiceFalso(Guid.NewGuid(), Roles.Administrador, tenantOrigenId: _tenantSesion);
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadenaConexion))
            .AddInterceptors(
                new TenantSelladoInterceptor(_tenantDeLaPeticion),
                new TenantRlsConnectionInterceptor(_tenantDeLaPeticion, new SinClienteActivo(), usuario, BaseDatosPostgresDePruebas.FirmanteContextoRls))
            .Options;
        return new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), _tenantDeLaPeticion);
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

    private sealed class SesionPrivilegiadaAusente : ISesionPrivilegiadaActual
    {
        public Task<SesionPrivilegiadaActiva?> ObtenerAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<SesionPrivilegiadaActiva?>(null);

        public Task<SesionPrivilegiadaActiva?> RevalidarAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<SesionPrivilegiadaActiva?>(null);
    }
}
