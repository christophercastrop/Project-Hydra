using CaeManager.Application.Common;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Visitas.Queries.ObtenerDetalleVisita;
using CaeManager.Application.Visitas.Queries.ObtenerVisitasAnterioresDeCentro;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Configuracion;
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

namespace CaeManager.IntegrationTests.Visitas;

/// <summary>
/// Las visitas anteriores de un Centro y su conversación, leídas <b>como <c>cae_app_runtime</c></b> con los interceptores de
/// producción y el <see cref="AlcanceDatosService"/> real (mismo arnés que <c>ContactoDeVisitaBajoRlsTests</c>). La sesión es de
/// uno de los dos Tenants propietarios. Se mide que ni el Centro, ni el hilo, ni un vínculo del Tenant ajeno influyen en lo que
/// se devuelve. La siembra va como propietario de la base.
/// </summary>
public class VisitasAnterioresDeCentroBajoRlsTests : IAsyncLifetime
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
        // Visita 360 calcula la urgencia con los parámetros del Tenant.
        foreach (var tenantId in new[] { _tenantSesion, _tenantAjeno })
        {
            using var ambito = AmbitoTenantExplicito.Establecer(tenantId);
            _propietario.ParametrosSistema.Add(new ParametroSistema(umbralAmbarDias: 30, umbralRojoDias: 15));
            await _propietario.SaveChangesAsync();
        }
        _tenantDeLaPeticion = new TenantActualDeLaPeticion(_tenantSesion);
    }

    public async Task DisposeAsync()
    {
        await _propietario.DisposeAsync();
        await BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);
    }

    [Fact]
    public async Task Sigue_los_vinculos_del_Tenant_y_no_enlaza_un_hilo_eliminado()
    {
        var (origen, destino) = (await HiloAsync(_tenantSesion), await HiloAsync(_tenantSesion));
        var (otroOrigen, eliminado) = (await HiloAsync(_tenantSesion), await HiloAsync(_tenantSesion, eliminado: true));
        var (centro, visita) = await VisitaPasadaAsync(_tenantSesion, "Planta Springfield", origen);
        var (otroCentro, otraVisita) = await VisitaPasadaAsync(_tenantSesion, "Planta Ogdenville", otroOrigen, "B10000024");
        await VincularAsync(_tenantSesion, origen, destino);
        await VincularAsync(_tenantSesion, otroOrigen, eliminado);

        var propia = (await LeerAsync(centro)).Should().ContainSingle().Subject;
        var conEliminado = (await LeerAsync(otroCentro)).Should().ContainSingle().Subject;

        propia.Id.Should().Be(visita);
        propia.ConversacionOrigenId.Should().Be(destino);
        conEliminado.Id.Should().Be(otraVisita);
        conEliminado.ConversacionOrigenId.Should().BeNull();
    }

    [Fact]
    public async Task Un_vinculo_o_un_hilo_de_otro_Tenant_no_cambia_lo_que_se_enlaza()
    {
        var propio = await HiloAsync(_tenantSesion);
        var ajeno = await HiloAsync(_tenantAjeno);
        var (centro, _) = await VisitaPasadaAsync(_tenantSesion, "Planta Springfield", propio);
        var (centroConHiloAjeno, _) = await VisitaPasadaAsync(_tenantSesion, "Planta Ogdenville", ajeno, "B10000024");
        await VincularAsync(_tenantAjeno, propio, ajeno);

        (await LeerAsync(centro)).Should().ContainSingle().Which.ConversacionOrigenId.Should().Be(propio,
            "el vínculo es del Tenant ajeno: si se leyera, el hilo propio dejaría de enlazarse");
        (await LeerAsync(centroConHiloAjeno)).Should().ContainSingle().Which.ConversacionOrigenId.Should().BeNull(
            "el identificador es exacto, pero el hilo es de otro Tenant");
    }

    [Fact]
    public async Task El_Centro_de_otro_Tenant_no_devuelve_visitas_y_RLS_oculta_sus_filas()
    {
        var ajeno = await HiloAsync(_tenantAjeno);
        var (centroAjeno, visitaAjena) = await VisitaPasadaAsync(_tenantAjeno, "Planta Shelbyville", ajeno);
        await VincularAsync(_tenantAjeno, ajeno, await HiloAsync(_tenantAjeno));

        (await LeerAsync(centroAjeno)).Should().BeEmpty();

        // Control del instrumento: existen, y sin el filtro global de EF solo RLS puede ocultarlas.
        (await _propietario.Visitas.IgnoreQueryFilters().CountAsync(v => v.Id == visitaAjena)).Should().Be(1);
        (await _propietario.EventosConversacion.IgnoreQueryFilters().CountAsync(e => e.ReferenciaId == ajeno)).Should().Be(1);
        await using var runtime = CrearRuntime();
        (await runtime.Visitas.IgnoreQueryFilters().CountAsync(v => v.Id == visitaAjena)).Should().Be(0);
        (await runtime.Conversaciones.IgnoreQueryFilters().CountAsync(c => c.Id == ajeno)).Should().Be(0);
        (await runtime.EventosConversacion.IgnoreQueryFilters().CountAsync(e => e.ReferenciaId == ajeno)).Should().Be(0);
    }

    /// <summary>Visita 360 (GD-23a) resuelve el hilo con la misma pieza: mismo aislamiento, una sola Visita.</summary>
    [Fact]
    public async Task Visita_360_sigue_el_vinculo_propio_e_ignora_el_hilo_y_el_vinculo_de_otro_Tenant()
    {
        var (origen, destino) = (await HiloAsync(_tenantSesion), await HiloAsync(_tenantSesion));
        var propio = await HiloAsync(_tenantSesion);
        var ajeno = await HiloAsync(_tenantAjeno);
        var (_, conVinculo) = await VisitaPasadaAsync(_tenantSesion, "Planta Springfield", origen);
        var (_, conVinculoAjeno) = await VisitaPasadaAsync(_tenantSesion, "Planta Ogdenville", propio, "B10000024");
        var (_, conHiloAjeno) = await VisitaPasadaAsync(_tenantSesion, "Planta North Haverbrook", ajeno, "B10000032");
        await VincularAsync(_tenantSesion, origen, destino);
        await VincularAsync(_tenantAjeno, propio, ajeno);

        (await LeerDetalleAsync(conVinculo))!.ConversacionOrigenId.Should().Be(destino);
        (await LeerDetalleAsync(conVinculoAjeno))!.ConversacionOrigenId.Should().Be(propio,
            "el vínculo es del Tenant ajeno: si se leyera, el hilo propio dejaría de enlazarse");
        (await LeerDetalleAsync(conHiloAjeno))!.ConversacionOrigenId.Should().BeNull(
            "el identificador es exacto, pero el hilo es de otro Tenant");
    }

    [Fact]
    public async Task Visita_360_de_otro_Tenant_no_se_devuelve_y_RLS_oculta_su_hilo()
    {
        var ajeno = await HiloAsync(_tenantAjeno);
        var (_, visitaAjena) = await VisitaPasadaAsync(_tenantAjeno, "Planta Shelbyville", ajeno);

        (await LeerDetalleAsync(visitaAjena)).Should().BeNull();

        // Control del instrumento: la Visita y su hilo existen; sin el filtro global de EF solo RLS puede ocultarlos.
        (await _propietario.Visitas.IgnoreQueryFilters().CountAsync(v => v.Id == visitaAjena && v.ConversacionOrigenId == ajeno)).Should().Be(1);
        (await _propietario.Conversaciones.IgnoreQueryFilters().CountAsync(c => c.Id == ajeno && c.TenantId == _tenantAjeno)).Should().Be(1,
            "sin clave foránea, una referencia huérfana también daría cero filas sin probar RLS");
        await using var runtime = CrearRuntime();
        (await runtime.Visitas.IgnoreQueryFilters().CountAsync(v => v.Id == visitaAjena)).Should().Be(0);
        (await runtime.Conversaciones.IgnoreQueryFilters().CountAsync(c => c.Id == ajeno)).Should().Be(0);
    }

    private async Task<DetalleVisitaDto?> LeerDetalleAsync(Guid visitaId)
    {
        await using var runtime = CrearRuntime();
        var usuario = new CurrentUserServiceFalso(Guid.NewGuid(), Roles.Administrador, tenantOrigenId: _tenantSesion);
        var alcance = new AlcanceDatosService(runtime, usuario, _tenantDeLaPeticion, new SesionPrivilegiadaAusente());
        return await new ObtenerDetalleVisitaQueryHandler(runtime, runtime, runtime, runtime, alcance, runtime,
                PoliticaNotaInternaPruebas.Con(Roles.Administrador), runtime, runtime, usuario, _tenantDeLaPeticion,
                ConversacionDeVisitaPruebas.Abiertas)
            .Handle(new ObtenerDetalleVisitaQuery(visitaId), CancellationToken.None);
    }

    private async Task<IReadOnlyList<VisitaAnteriorDeCentroDto>> LeerAsync(Guid centroId)
    {
        await using var runtime = CrearRuntime();
        var usuario = new CurrentUserServiceFalso(Guid.NewGuid(), Roles.Administrador, tenantOrigenId: _tenantSesion);
        var alcance = new AlcanceDatosService(runtime, usuario, _tenantDeLaPeticion, new SesionPrivilegiadaAusente());
        return await new ObtenerVisitasAnterioresDeCentroQueryHandler(runtime, runtime, alcance, runtime, runtime, usuario,
                _tenantDeLaPeticion, new ComunicacionesAbiertas(), PoliticaNotaInternaPruebas.Con(Roles.Administrador))
            .Handle(new ObtenerVisitasAnterioresDeCentroQuery(centroId), CancellationToken.None);
    }

    private async Task<Guid> HiloAsync(Guid tenantId, bool eliminado = false)
    {
        using var ambito = AmbitoTenantExplicito.Establecer(tenantId);
        var conversacion = new Conversacion("Solicitud de acceso");
        if (eliminado) conversacion.MarcarComoEliminado(Guid.NewGuid());
        _propietario.Conversaciones.Add(conversacion);
        await _propietario.SaveChangesAsync();
        return conversacion.Id;
    }

    private async Task VincularAsync(Guid tenantId, Guid origen, Guid destino)
    {
        using var ambito = AmbitoTenantExplicito.Establecer(tenantId);
        _propietario.EventosConversacion.Add(
            new EventoConversacion(destino, TipoEventoConversacion.ConversacionVinculada, origen, DateTime.UtcNow.AddMinutes(1)));
        await _propietario.SaveChangesAsync();
    }

    private async Task<(Guid Centro, Guid Visita)> VisitaPasadaAsync(
        Guid tenantId, string nombreCentro, Guid conversacionId, string cifCliente = "B10000016")
    {
        using var ambito = AmbitoTenantExplicito.Establecer(tenantId);
        var cliente = Empresa.CrearComoCliente($"Cliente de {nombreCentro}", cifCliente, false, null, null);
        var empresa = new Empresa($"Empresa de {nombreCentro}");
        _propietario.Empresas.AddRange(cliente, empresa);
        await _propietario.SaveChangesAsync();

        var centro = new Centro(cliente.Id, empresa.Id, nombreCentro);
        _propietario.Centros.Add(centro);
        await _propietario.SaveChangesAsync();

        var hoy = DiaDeNegocio.Hoy();
        var visita = new Visita(centro.Id, hoy.AddDays(-3), hoy.AddDays(-2), null);
        visita.RegistrarOrigenSolicitud(conversacionId, DateTime.UtcNow.AddHours(-1));
        _propietario.Visitas.Add(visita);
        await _propietario.SaveChangesAsync();
        return (centro.Id, visita.Id);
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