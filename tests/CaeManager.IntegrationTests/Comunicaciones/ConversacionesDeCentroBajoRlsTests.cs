using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.Queries.ObtenerConversacionesDeCentro;
using CaeManager.Application.Plataforma;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Tenants;
using CaeManager.Domain.Visitas;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Comunicaciones;

/// <summary>
/// Las conversaciones de un Centro (GD-23b), leídas <b>como <c>cae_app_runtime</c></b> con los interceptores de producción y el
/// <see cref="AlcanceDatosService"/> real (mismo arnés que <c>VisitasAnterioresDeCentroBajoRlsTests</c>). La sesión es de uno de
/// los dos Tenants propietarios: ni el Centro ni un hilo del ajeno entran en la lista. La siembra va como propietario de la base.
/// </summary>
public class ConversacionesDeCentroBajoRlsTests : IAsyncLifetime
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
    }

    public async Task DisposeAsync()
    {
        await _propietario.DisposeAsync();
        await BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);
    }

    [Fact]
    public async Task Devuelve_el_hilo_ligado_del_Tenant_de_la_sesion()
    {
        var propio = await HiloAsync(_tenantSesion);
        await HiloAsync(_tenantSesion);
        var centro = await CentroConVisitaDesdeHiloAsync(_tenantSesion, "Planta Springfield", propio);

        (await LeerAsync(centro)).Should().ContainSingle().Which.Id.Should().Be(propio,
            "el segundo hilo no tiene ningún vínculo con el Centro");
    }

    [Fact]
    public async Task Un_hilo_de_otro_Tenant_no_entra_aunque_el_identificador_sea_exacto()
    {
        var ajeno = await HiloAsync(_tenantAjeno);
        var centro = await CentroConVisitaDesdeHiloAsync(_tenantSesion, "Planta Springfield", ajeno);

        (await LeerAsync(centro)).Should().BeEmpty();

        // Control del instrumento: el hilo existe; sin el filtro global de EF solo RLS puede ocultarlo.
        (await _propietario.Conversaciones.IgnoreQueryFilters().CountAsync(c => c.Id == ajeno && c.TenantId == _tenantAjeno))
            .Should().Be(1);
        await using var runtime = CrearRuntime();
        (await runtime.EventosConversacion.IgnoreQueryFilters().CountAsync(e => e.ConversacionId == ajeno)).Should().Be(1,
            "el vínculo sí se lee: lo que excluye el hilo es su Tenant");
        (await runtime.Conversaciones.IgnoreQueryFilters().CountAsync(c => c.Id == ajeno)).Should().Be(0);
    }

    [Fact]
    public async Task El_Centro_de_otro_Tenant_no_se_lee_y_RLS_oculta_sus_filas()
    {
        var ajeno = await HiloAsync(_tenantAjeno);
        var centroAjeno = await CentroConVisitaDesdeHiloAsync(_tenantAjeno, "Planta Shelbyville", ajeno);

        (await LeerAsync(centroAjeno)).Should().BeNull("un Centro de otro Tenant no es un Centro sin conversaciones");

        (await _propietario.Centros.IgnoreQueryFilters().CountAsync(c => c.Id == centroAjeno)).Should().Be(1);
        await using var runtime = CrearRuntime();
        (await runtime.Centros.IgnoreQueryFilters().CountAsync(c => c.Id == centroAjeno)).Should().Be(0);
        (await runtime.EventosConversacion.IgnoreQueryFilters().CountAsync(e => e.ConversacionId == ajeno)).Should().Be(0);
    }

    private async Task<IReadOnlyList<ConversacionDeCentroDto>?> LeerAsync(Guid centroId)
    {
        await using var runtime = CrearRuntime();
        var usuario = new CurrentUserServiceFalso(Guid.NewGuid(), Roles.Administrador, tenantOrigenId: _tenantSesion);
        var alcance = new AlcanceDatosService(runtime, usuario, _tenantDeLaPeticion, new SesionPrivilegiadaAusente());
        return await new ObtenerConversacionesDeCentroQueryHandler(runtime, runtime, runtime, runtime, runtime, alcance, usuario,
                _tenantDeLaPeticion, new ComunicacionesAbiertas(), PoliticaNotaInternaPruebas.Con(Roles.Administrador))
            .Handle(new ObtenerConversacionesDeCentroQuery(centroId), CancellationToken.None);
    }

    private async Task<Guid> HiloAsync(Guid tenantId)
    {
        using var ambito = AmbitoTenantExplicito.Establecer(tenantId);
        var conversacion = new Conversacion("Solicitud de acceso");
        _propietario.Conversaciones.Add(conversacion);
        await _propietario.SaveChangesAsync();
        return conversacion.Id;
    }

    private async Task<Guid> CentroConVisitaDesdeHiloAsync(Guid tenantId, string nombreCentro, Guid conversacionId)
    {
        using var ambito = AmbitoTenantExplicito.Establecer(tenantId);
        var cliente = Empresa.CrearComoCliente($"Cliente de {nombreCentro}", "B10000016", false, null, null);
        var empresa = new Empresa($"Empresa de {nombreCentro}");
        _propietario.Empresas.AddRange(cliente, empresa);
        await _propietario.SaveChangesAsync();

        var centro = new Centro(cliente.Id, empresa.Id, nombreCentro);
        _propietario.Centros.Add(centro);
        await _propietario.SaveChangesAsync();

        var hoy = DiaDeNegocio.Hoy();
        var visita = new Visita(centro.Id, hoy.AddDays(-3), hoy.AddDays(-2), null);
        _propietario.Visitas.Add(visita);
        await _propietario.SaveChangesAsync();

        // El vínculo que lee la consulta: el evento «Visita creada» del hilo (vínculo 5), en el Tenant del Centro.
        _propietario.EventosConversacion.Add(
            new EventoConversacion(conversacionId, TipoEventoConversacion.VisitaCreada, visita.Id, DateTime.UtcNow));
        await _propietario.SaveChangesAsync();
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

    private sealed class ComunicacionesAbiertas : IDisponibilidadComunicaciones
    {
        public bool EstaActivo => true;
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
