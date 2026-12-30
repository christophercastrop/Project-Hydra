using CaeManager.Application.Common;
using CaeManager.Application.Dashboard;
using CaeManager.Application.Dashboard.Queries;
using CaeManager.Application.DependencyInjection;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.DocumentosIa;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Tenants;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CaeManager.IntegrationTests.Dashboard;

/// <summary>
/// Verifica el mecanismo de fan-out+merge de <c>ObtenerDashboardEjecutivoQuery</c>
/// contra PostgreSQL real: un usuario del tenant "Consultora" con una
/// <c>AsignacionOperadorDelegado</c> vigente sobre un tenant "Cliente" debe
/// ver la suma de ambos, sin que ninguna query individual cruce el filtro
/// global de tenant (ADR-004 § 7.2 — mismo criterio ya auditado en
/// AislamientoMultiTenantTests, aplicado aquí al camino completo de
/// MediatR en vez de al DbContext en aislamiento).
/// </summary>
public class DashboardEjecutivoMultiTenantTests : IAsyncLifetime
{
    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Guid _usuario = Guid.NewGuid();
    private CaeManagerDbContext _dbContext = null!;
    private ServiceProvider _servicios = null!;

    private Guid _tenantConsultora;
    private Guid _tenantCliente;

    public async Task InitializeAsync()
    {
        var tenantActual = new TenantActualPorAmbito();
        var options = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(tenantActual))
            .Options;

        _dbContext = new CaeManagerDbContext(options, new EphemeralDataProtectionProvider(), tenantActual);
        await _dbContext.Database.MigrateAsync();

        var servicios = new ServiceCollection();
        servicios.AddApplication();
        // AddApplication() registra LoggingBehavior en el pipeline de MediatR
        // (P1-10 de Project-Hydra-Negocio/MATURITY_REVIEW.md), que pide ILoggerFactory
        // e ITenantActual por constructor — este ServiceCollection de test no
        // monta Serilog, así que basta con el sumidero nulo para el logger; el
        // mismo tenantActual que ya usa el DbContext para el filtro global,
        // para que el comando y el logging vean el mismo tenant ambiental.
        servicios.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        servicios.AddSingleton<ITenantActual>(tenantActual);
        servicios.AddSingleton<IUnitOfWork>(_dbContext);
        servicios.AddSingleton<CaeManager.Application.Empresas.IEmpresasQueryContext>(_dbContext);
        servicios.AddSingleton<CaeManager.Application.Proyectos.IRequisitosEventoQueryContext>(_dbContext);
        servicios.AddSingleton<CaeManager.Application.Subcontratas.ISubcontratasQueryContext>(_dbContext);
        servicios.AddSingleton<CaeManager.Application.Centros.ICentrosQueryContext>(_dbContext);
        servicios.AddSingleton<CaeManager.Application.EstadoMaterializado.IEstadoMaterializadoQueryContext>(_dbContext);
        servicios.AddSingleton<CaeManager.Application.EstadoMaterializado.Frescura.ILectorVersionEstadoTenant>(new CaeManager.Infrastructure.EstadoMaterializado.LectorVersionEstadoTenant(_dbContext));
        servicios.AddSingleton<CaeManager.Application.Trabajadores.ITrabajadoresQueryContext>(_dbContext);
        servicios.AddSingleton<CaeManager.Application.TiposDocumento.ITiposDocumentoQueryContext>(_dbContext);
        servicios.AddSingleton<CaeManager.Application.Documentos.IDocumentosQueryContext>(_dbContext);
        servicios.AddSingleton<CaeManager.Application.DocumentosIa.IDocumentosIaQueryContext>(_dbContext);
        servicios.AddSingleton<CaeManager.Application.Notificaciones.INotificacionesQueryContext>(_dbContext);
        servicios.AddSingleton<CaeManager.Application.Asignaciones.IAsignacionesQueryContext>(_dbContext);
        servicios.AddSingleton<CaeManager.Application.Visitas.IVisitasQueryContext>(_dbContext);
        servicios.AddSingleton<CaeManager.Application.Vehiculos.IVehiculosQueryContext>(_dbContext);
        servicios.AddSingleton<CaeManager.Application.Configuracion.IConfiguracionQueryContext>(_dbContext);
        servicios.AddSingleton<CaeManager.Application.Auditoria.IAuditoriaQueryContext>(_dbContext);
        servicios.AddSingleton<CaeManager.Application.Tenants.ITenantsQueryContext>(_dbContext);
        // ObtenerClientesAutorizadosQuery lee también la vía de Operación.
        servicios.AddSingleton<CaeManager.Application.Operaciones.IOperacionesQueryContext>(_dbContext);
        servicios.AddSingleton<CaeManager.Application.Facturacion.IFacturacionQueryContext>(_dbContext);
        servicios.AddSingleton<CaeManager.Application.Dashboard.ICierresCuadroDireccion>(_dbContext);
        servicios.AddSingleton<CaeManager.Application.Reclamaciones.IReclamacionesQueryContext>(_dbContext);
        servicios.AddSingleton<CaeManager.Application.Proyectos.IProyectosQueryContext>(_dbContext);
        servicios.AddSingleton<CaeManager.Application.Retencion.IRetencionQueryContext>(_dbContext);
        servicios.AddSingleton<CaeManager.Application.Incidencias.IIncidenciasQueryContext>(_dbContext);
        servicios.AddSingleton<CaeManager.Application.Comunicaciones.IComunicacionesQueryContext>(_dbContext);
        servicios.AddSingleton<CaeManager.Application.Telemetria.ITelemetriaQueryContext>(_dbContext);
        servicios.AddSingleton<IAlcanceDatosService>(new AlcanceDatosServiceFalso());
        servicios.AddSingleton<ICurrentUserService>(new CurrentUserServiceFalso(_usuario, () => _tenantConsultora));
        _servicios = servicios.BuildServiceProvider();

        var tenantConsultora = new Tenant("Consultora Demo");
        var tenantCliente = new Tenant("Ibertec S.A.");
        _dbContext.Tenants.AddRange(tenantConsultora, tenantCliente);

        var delegacion = new DelegacionTenant(tenantConsultora.Id, tenantCliente.Id);
        _dbContext.DelegacionesTenant.Add(delegacion);
        _dbContext.AsignacionesOperadorDelegadoConRevocadas.Add(new AsignacionOperadorDelegado(delegacion.Id, _usuario, "DireccionCae"));
        await _dbContext.SaveChangesAsync();

        _tenantConsultora = tenantConsultora.Id;
        _tenantCliente = tenantCliente.Id;

        await SembrarAsync(_tenantConsultora, "Consultora", trabajadores: 2, centros: 1);
        await SembrarAsync(_tenantCliente, "Ibertec", trabajadores: 5, centros: 3);
    }

    public async Task DisposeAsync()
    {
        _servicios.Dispose();
        await BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);
        await _dbContext.DisposeAsync();
    }

    [Fact]
    public async Task Fusiona_los_trabajadores_y_centros_de_ambos_tenants()
    {
        var mediator = _servicios.GetRequiredService<IMediator>();

        var resultado = await mediator.Send(new ObtenerDashboardEjecutivoQuery(PeriodoKpi.MesActual(DateTime.UtcNow)));

        resultado.TotalTenants.Should().Be(2);
        resultado.TrabajadoresActivos.Should().Be(7, "2 de la Consultora + 5 de Ibertec");
        resultado.Centros.Should().Be(4, "1 de la Consultora + 3 de Ibertec");
    }

    /// <summary>Un listado de personal no da confianza, una lectura sin terminar no da nada y un coste puede no constar.</summary>
    [Fact]
    public async Task Las_medias_de_la_IA_pesan_por_las_lecturas_de_cada_Tenant()
    {
        // Una sola hora para las lecturas y el periodo: la prueba puede correr al cambiar de mes.
        var ahora = DateTime.UtcNow;
        var hash = new string('a', AuditoriaExtraccionIa.LongitudHash);
        using (AmbitoTenantExplicito.Establecer(_tenantConsultora))
        {
            await GuardarAsync(
                AuditoriaExtraccionIa.Crear(hash, "Contrato", "anthropic", 100, 0.5m, 1m, 1, 90, null),
                AuditoriaExtraccionIa.Crear(hash, AuditoriaExtraccionIa.TipoListadoDePersonal, "anthropic", 300, null, 2m, 0, 0, null),
                AuditoriaExtraccionIa.Reservar(hash, "Contrato", null));
        }
        using (AmbitoTenantExplicito.Establecer(_tenantCliente))
        {
            await GuardarAsync(AuditoriaExtraccionIa.Crear(hash, "Contrato", "anthropic", 500, null, null, 1, 50, null));
        }

        var resultado = await _servicios.GetRequiredService<IMediator>()
            .Send(new ObtenerDashboardEjecutivoQuery(PeriodoKpi.MesActual(ahora)));

        resultado.ConfianzaMediaIa.Should().Be(70);
        resultado.TiempoMedioProcesamientoIaMs.Should().Be(300);
        resultado.CosteIaMesActual.Should().Be(3.5m);

        async Task GuardarAsync(params AuditoriaExtraccionIa[] lecturas)
        {
            _dbContext.AuditoriasExtraccionIa.AddRange(lecturas);
            foreach (var lectura in lecturas)
                _dbContext.Entry(lectura).Property(a => a.CreadaEnUtc).CurrentValue = ahora;
            await _dbContext.SaveChangesAsync();
        }
    }

    [Fact]
    public async Task Ningun_tenant_individual_ve_los_datos_del_otro()
    {
        // Confirma que el fan-out no logra su resultado cruzando el filtro
        // global (que seguiría siendo un fallo de seguridad aunque el total
        // fusionado diera bien por casualidad) — cada tenant, consultado por
        // separado con el mismo AmbitoTenantExplicito que usa el fan-out,
        // solo ve lo suyo.
        using (AmbitoTenantExplicito.Establecer(_tenantConsultora))
        {
            (await _dbContext.Trabajadores.CountAsync()).Should().Be(2);
        }

        using (AmbitoTenantExplicito.Establecer(_tenantCliente))
        {
            (await _dbContext.Trabajadores.CountAsync()).Should().Be(5);
        }
    }

    private async Task SembrarAsync(Guid tenantId, string prefijo, int trabajadores, int centros)
    {
        using var ambito = AmbitoTenantExplicito.Establecer(tenantId);

        var cliente = Empresa.CrearComoCliente($"{prefijo} Cliente", "B12345674", false, null, null);
        var empresa = new Empresa($"{prefijo} Empresa");
        _dbContext.Empresas.Add(cliente);
        _dbContext.Empresas.Add(empresa);
        _dbContext.ParametrosSistema.Add(new ParametroSistema(umbralAmbarDias: 30, umbralRojoDias: 15));
        await _dbContext.SaveChangesAsync();

        for (var i = 0; i < centros; i++)
            _dbContext.Centros.Add(new Centro(cliente.Id, empresa.Id, $"{prefijo} Centro {i}"));

        for (var i = 0; i < trabajadores; i++)
            _dbContext.Trabajadores.Add(Trabajador.DeEmpresa(empresa.Id, $"{prefijo}{i}", "Apellido", GenerarDni(i)));

        await _dbContext.SaveChangesAsync();
    }

    private static string GenerarDni(int numero)
    {
        const string letrasControl = "TRWAGMYFPDXBNJZSQVHLCKE";
        return $"{numero:D8}{letrasControl[numero % 23]}";
    }

    private sealed class TenantActualPorAmbito : ITenantActual
    {
        public Guid? TenantId => AmbitoTenantExplicito.TenantIdActual;
    }

    private sealed class CurrentUserServiceFalso(Guid usuarioId, Func<Guid?> tenantOrigenId)
        : ICurrentUserService, IEncargoDeAdministracionActual
    {
        // Entra en un contenedor con AddApplication(): declara que no eleva por Encargo de administración.
        public Task<Guid?> EncargoQueElevaAsync() => Task.FromResult<Guid?>(null);
        public Guid? EncargoDeLaUltimaResolucion(Guid asignacionOperacionId) => null;
        public Task<Guid?> EncargoPlenoAsync() => Task.FromResult<Guid?>(null);
        public bool EncargoPlenoDeLaUltimaResolucion(Guid asignacionOperacionId) => false;

        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(usuarioId);

        public Task<string?> ObtenerRolOrigenAsync() => ObtenerRolEfectivoAsync();
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>("DireccionCae");

        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult(tenantOrigenId());

        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
    }
}
