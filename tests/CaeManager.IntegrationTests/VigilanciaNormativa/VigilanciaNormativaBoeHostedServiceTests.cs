using System.Reflection;
using CaeManager.Application.Common;
using CaeManager.Application.Configuracion;
using CaeManager.Application.Configuracion.Queries.ObtenerEstadoAutomatizaciones;
using CaeManager.Application.VigilanciaNormativa;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Tenants;
using CaeManager.Domain.VigilanciaNormativa;
using CaeManager.Infrastructure.Configuracion;
using CaeManager.Infrastructure.Coordinacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using CaeManager.Infrastructure.VigilanciaNormativa;
using CaeManager.IntegrationTests.Arranque;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace CaeManager.IntegrationTests.VigilanciaNormativa;

public class VigilanciaNormativaBoeHostedServiceTests : IAsyncLifetime
{
    private const string Trabajo = CatalogoAutomatizaciones.VigilanciaNormativaBoe;
    private const string TituloVigilado = "Real Decreto por el que se modifica la Ley 31/1995, de prevención de riesgos laborales";
    private const string DetalleInterno = "Detalle interno de prueba";

    private readonly Tenant[] _tenantsActivos = [new("Organización A"), new("Organización B")];
    private readonly Tenant _tenantSuspendido = new("Organización suspendida");
    private readonly SesionDePrueba _sesion = new();
    private readonly CurrentUserServiceMutable _usuario = new();
    private readonly BoeFalso _boe = new();
    private readonly LiderFalso _lider = new();
    private readonly RegistroDeErrores _log = new();
    private readonly List<(Guid TenantId, bool BajoLiderazgo)> _intentos = [];
    private Action<Guid>? _antesDeGuardar;
    private ArnesDeArranqueRuntime _arnes = null!;

    public async Task InitializeAsync()
    {
        _arnes = await ArnesDeArranqueRuntime.CrearAsync(
            datosDePruebaActivos: false, tenantActualPersonalizado: _sesion, currentUserServicePersonalizado: _usuario,
            serviciosAdicionales: servicios => servicios
                .AddSingleton<IBoeSumarioClient>(_boe)
                .AddScoped<IAvisoRevisionNormativaRepository, AvisoRevisionNormativaRepository>()
                .AddScoped<IUnitOfWork>(sp => sp.GetRequiredService<CaeManagerDbContext>())
                .AddScoped<IRegistroAutomatizacionesService>(sp =>
                {
                    var db = sp.GetRequiredService<CaeManagerDbContext>();
                    return new RegistroAutomatizacionesService(
                        new EstadoAutomatizacionRepository(db), new UnidadDeTrabajoDelRegistro(db, RegistrarIntento));
                }));

        await using var ambito = _arnes.Servicios.CreateAsyncScope();
        await using var bootstrap = ambito.ServiceProvider.GetRequiredService<FabricaContextoDeBootstrap>().Crear();
        _tenantSuspendido.Suspender();
        using var actor = AmbitoActorAuditoria.EstablecerSistema();
        // El contexto de bootstrap conserva la auditoría y sella cada alta con su Tenant propietario.
        foreach (var tenant in _tenantsActivos.Append(_tenantSuspendido))
        {
            using var ambitoTenant = AmbitoTenantExplicito.Establecer(tenant.Id);
            bootstrap.Tenants.Add(tenant);
            await bootstrap.SaveChangesAsync();
        }
    }

    public Task DisposeAsync() => _arnes.DisposeAsync().AsTask();

    [Fact]
    public async Task Cada_usuario_solo_ve_el_alta_auditada_de_su_Tenant_propietario()
    {
        var idsSembrados = _tenantsActivos.Append(_tenantSuspendido).Select(tenant => tenant.Id).ToArray();
        try
        {
            foreach (var tenant in _tenantsActivos)
            {
                _sesion.TenantDeLaSesion = tenant.Id;
                _usuario.UsuarioId = Guid.NewGuid();
                _usuario.TenantOrigenId = tenant.Id;
                _usuario.Rol = Roles.Administrador;

                await using var ambito = _arnes.Servicios.CreateAsyncScope();
                var db = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
                var altasVisibles = await db.RegistrosAuditoria.IgnoreQueryFilters()
                    .Where(registro => registro.EntidadTipo == nameof(Tenant) && idsSembrados.Contains(registro.EntidadId))
                    .ToListAsync();

                var altaPropia = altasVisibles.Should().ContainSingle().Which;
                altaPropia.EntidadId.Should().Be(tenant.Id);
                altaPropia.TenantId.Should().Be(tenant.Id);
                altaPropia.Accion.Should().Be("Creado");
                altaPropia.TipoActor.Should().Be(TipoActorAuditoria.Sistema);
            }
        }
        finally
        {
            _usuario.UsuarioId = null;
            _usuario.TenantOrigenId = null;
            _usuario.Rol = null;
            _sesion.TenantDeLaSesion = null;
        }
    }

    [Fact]
    public async Task El_usuario_de_otro_Tenant_propietario_ve_su_sondeo_exitoso_tras_un_fallo_de_guardado_ajeno()
    {
        await CicloAsync();
        foreach (var tenant in _tenantsActivos)
        {
            var estadoInicial = await LeerComoUsuarioAsync(tenant.Id);
            estadoInicial.UltimoResultadoExitoso.Should().BeTrue();
            estadoInicial.UltimosElementosEvaluados.Should().Be(1);
        }

        _intentos.Clear();
        _boe.Publicaciones = 2;
        Guid? tenantConFallo = null;
        _antesDeGuardar = tenantId =>
        {
            if (tenantConFallo is not null || !_tenantsActivos.Any(tenant => tenant.Id == tenantId))
                return;

            tenantConFallo = tenantId;
            throw new DbUpdateException(DetalleInterno);
        };

        await CicloAsync();

        var tenantAjeno = tenantConFallo ?? throw new InvalidOperationException("No se provocó el fallo de guardado.");
        var tenantDeLaSesion = _tenantsActivos.Single(tenant => tenant.Id != tenantAjeno).Id;
        var estadoPropio = await LeerComoUsuarioAsync(tenantDeLaSesion, tenantAjeno);
        estadoPropio.UltimoResultadoExitoso.Should().BeTrue();
        estadoPropio.UltimosElementosEvaluados.Should().Be(2);
        estadoPropio.UltimoMensajeError.Should().BeNull();
        var estadoAjeno = await LeerComoUsuarioAsync(tenantAjeno);
        estadoAjeno.UltimosElementosEvaluados.Should().Be(1);

        _intentos.Where(i => _tenantsActivos.Any(tenant => tenant.Id == i.TenantId)).Should().Equal(
            (tenantAjeno, true), (tenantDeLaSesion, true));
        _intentos.Should().NotContain(i => i.TenantId == _tenantSuspendido.Id);
        var error = _log.Errores.Should().ContainSingle().Which;
        error.Mensaje.Should().Contain(tenantAjeno.ToString()).And.Contain(nameof(DbUpdateException))
            .And.NotContain(DetalleInterno);
        error.Excepcion.Should().BeNull();
    }

    [Fact]
    public async Task Un_fallo_global_publica_un_codigo_saneado_para_cada_Tenant_propietario_bajo_el_candado()
    {
        _boe.Falla = true;

        await CicloAsync();

        foreach (var tenant in _tenantsActivos)
        {
            var estado = await LeerComoUsuarioAsync(tenant.Id);
            estado.UltimoResultadoExitoso.Should().BeFalse();
            estado.UltimoMensajeError.Should().Be("fallo-procesamiento-boe");
            estado.UltimosElementosEvaluados.Should().BeNull();
        }

        _intentos.Should().NotBeEmpty().And.OnlyContain(i => i.BajoLiderazgo);
        var error = _log.Errores.Should().ContainSingle().Which;
        error.Mensaje.Should().Contain(nameof(InvalidOperationException)).And.NotContain(DetalleInterno);
        error.Excepcion.Should().BeNull();
    }

    [Fact]
    public async Task Una_replica_sin_candado_no_publica_aunque_falle_la_eleccion_de_lider()
    {
        _lider.OtraReplicaEsLider = true;
        await CicloAsync();
        _intentos.Should().BeEmpty();
        _log.Errores.Should().BeEmpty();

        _lider.Falla = true;
        await CicloAsync();

        _boe.Consultas.Should().Be(0);
        _intentos.Should().BeEmpty();
        var error = _log.Errores.Should().ContainSingle().Which;
        error.Mensaje.Should().Contain(nameof(InvalidOperationException)).And.NotContain(DetalleInterno);
        error.Excepcion.Should().BeNull();
    }

    [Fact]
    public async Task Una_norma_vigilada_abre_un_solo_aviso_auditado_en_el_Tenant_de_plataforma()
    {
        _boe.Titulo = TituloVigilado;

        await CicloAsync();
        await CicloAsync();

        _log.Errores.Should().BeEmpty();
        AvisoRevisionNormativa aviso;
        Guid plataforma;
        await using (var ambito = _arnes.Servicios.CreateAsyncScope())
        {
            var db = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
            aviso = (await db.AvisosRevisionNormativa.ToListAsync()).Should().ContainSingle().Which;
            plataforma = await db.Tenants.Where(tenant => tenant.EsPlataforma).Select(tenant => tenant.Id).SingleAsync();
        }

        var alta = (await AuditoriaVisibleAsync(aviso.Id, plataforma)).Should().ContainSingle().Which;
        alta.TenantId.Should().Be(plataforma);
        alta.Accion.Should().Be("Creado");
        alta.TipoActor.Should().Be(TipoActorAuditoria.Sistema);
        foreach (var tenant in _tenantsActivos)
        {
            (await AuditoriaVisibleAsync(aviso.Id, tenant.Id)).Should().BeEmpty();
            var estado = await LeerComoUsuarioAsync(tenant.Id);
            estado.UltimoResultadoExitoso.Should().BeTrue();
            estado.UltimosElementosEvaluados.Should().Be(1);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task Sin_un_unico_Tenant_de_plataforma_no_se_guarda_el_aviso_y_el_ciclo_se_publica_como_fallo(int plataformas)
    {
        _boe.Titulo = TituloVigilado;
        await using (var ambito = _arnes.Servicios.CreateAsyncScope())
        {
            await using var bootstrap = ambito.ServiceProvider.GetRequiredService<FabricaContextoDeBootstrap>().Crear();
            var otro = _tenantsActivos[1].Id;
            await bootstrap.Tenants.Where(tenant => tenant.EsPlataforma || tenant.Id == otro)
                .ExecuteUpdateAsync(cambios => cambios.SetProperty(tenant => tenant.EsPlataforma, plataformas == 2));
            (await bootstrap.Tenants.CountAsync(tenant => tenant.EsPlataforma)).Should().Be(plataformas);
        }

        await CicloAsync();

        await using (var ambito = _arnes.Servicios.CreateAsyncScope())
        {
            var db = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
            (await db.AvisosRevisionNormativa.AnyAsync()).Should().BeFalse();
        }

        var estado = await LeerComoUsuarioAsync(_tenantsActivos[0].Id);
        estado.UltimoResultadoExitoso.Should().BeFalse();
        estado.UltimoMensajeError.Should().Be("fallo-procesamiento-boe");
        _log.Errores.Should().ContainSingle();
    }

    private async Task<List<RegistroAuditoria>> AuditoriaVisibleAsync(Guid entidadId, Guid tenantId)
    {
        _sesion.TenantDeLaSesion = tenantId;
        _usuario.UsuarioId = Guid.NewGuid();
        _usuario.TenantOrigenId = tenantId;
        _usuario.Rol = Roles.Administrador;
        try
        {
            await using var ambito = _arnes.Servicios.CreateAsyncScope();
            var db = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
            return await db.RegistrosAuditoria.IgnoreQueryFilters()
                .Where(registro => registro.EntidadId == entidadId).ToListAsync();
        }
        finally
        {
            _usuario.UsuarioId = null;
            _usuario.TenantOrigenId = null;
            _usuario.Rol = null;
            _sesion.TenantDeLaSesion = null;
        }
    }

    private async Task CicloAsync()
    {
        using var actor = AmbitoActorAuditoria.EstablecerSistema();
        using var servicio = new VigilanciaNormativaBoeHostedService(
            _arnes.Servicios.GetRequiredService<IServiceScopeFactory>(), _lider, _log);
        var ciclo = typeof(VigilanciaNormativaBoeHostedService)
            .GetMethod("EjecutarCicloAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        await (Task)ciclo.Invoke(servicio, [CancellationToken.None])!;
    }

    private async Task<AutomatizacionDto> LeerComoUsuarioAsync(Guid tenantId, Guid? tenantAjeno = null)
    {
        _sesion.TenantDeLaSesion = tenantId;
        _usuario.UsuarioId = Guid.NewGuid();
        _usuario.TenantOrigenId = tenantId;
        _usuario.Rol = Roles.Administrador;
        try
        {
            await using var ambito = _arnes.Servicios.CreateAsyncScope();
            var db = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
            if (tenantAjeno is { } otroTenant)
            {
                var puedeLeerEstadoAjeno = await db.EstadosAutomatizacion.IgnoreQueryFilters()
                    .AnyAsync(e => e.TenantId == otroTenant && e.TrabajoId == Trabajo);
                puedeLeerEstadoAjeno.Should().BeFalse("RLS solo permite leer el estado del Tenant propietario de la sesión");
            }

            var consulta = new ObtenerEstadoAutomatizacionesQueryHandler(db);
            var estados = await consulta.Handle(new ObtenerEstadoAutomatizacionesQuery(), CancellationToken.None);
            return estados.Single(e => e.Id == Trabajo);
        }
        finally
        {
            _usuario.UsuarioId = null;
            _usuario.TenantOrigenId = null;
            _usuario.Rol = null;
            _sesion.TenantDeLaSesion = null;
        }
    }

    private void RegistrarIntento()
    {
        var tenantId = AmbitoTenantExplicito.TenantIdActual!.Value;
        _intentos.Add((tenantId, _lider.BajoLiderazgo));
        _antesDeGuardar?.Invoke(tenantId);
    }

    private sealed class SesionDePrueba : ITenantActual
    {
        public Guid? TenantDeLaSesion { get; set; }
        public Guid? TenantId => AmbitoTenantExplicito.TenantIdActual ?? TenantDeLaSesion;
    }

    private sealed class UnidadDeTrabajoDelRegistro(CaeManagerDbContext db, Action antesDeGuardar) : IUnitOfWork
    {
        public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            antesDeGuardar();
            return db.SaveChangesAsync(cancellationToken);
        }
    }

    private sealed class BoeFalso : IBoeSumarioClient
    {
        public int Publicaciones { get; set; } = 1;
        public string Titulo { get; set; } = "Título ajeno a las normas vigiladas";
        public bool Falla { get; set; }
        public int Consultas { get; private set; }

        public Task<IReadOnlyList<PublicacionBoeDto>> ObtenerSumarioAsync(
            DateOnly fecha, CancellationToken cancellationToken = default)
        {
            Consultas++;
            if (Falla)
                throw new InvalidOperationException(DetalleInterno);

            IReadOnlyList<PublicacionBoeDto> publicaciones = Enumerable.Range(1, Publicaciones)
                .Select(i => new PublicacionBoeDto($"BOE-A-2026-{i}", Titulo, "https://boe.es"))
                .ToArray();
            return Task.FromResult(publicaciones);
        }
    }

    private sealed class LiderFalso : IEleccionLiderService
    {
        public bool OtraReplicaEsLider { get; set; }
        public bool Falla { get; set; }
        public bool BajoLiderazgo { get; private set; }

        public async Task<bool> IntentarEjecutarComoLiderAsync(
            string clave, Func<CancellationToken, Task> trabajo, CancellationToken cancellationToken)
        {
            if (Falla)
                throw new InvalidOperationException(DetalleInterno);
            if (OtraReplicaEsLider)
                return false;

            BajoLiderazgo = true;
            try
            {
                await trabajo(cancellationToken);
                return true;
            }
            finally
            {
                BajoLiderazgo = false;
            }
        }
    }

    private sealed class RegistroDeErrores : ILogger<VigilanciaNormativaBoeHostedService>
    {
        public List<(string Mensaje, Exception? Excepcion)> Errores { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Error;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
                Errores.Add((formatter(state, exception), exception));
        }
    }
}
