using CaeManager.Domain.Common;
using System.Collections.Concurrent;
using System.Data.Common;
using CaeManager.Application.Common;
using CaeManager.Application.Dashboard;
using CaeManager.Application.Dashboard.Queries;
using CaeManager.Application.DependencyInjection;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Tenants;
using CaeManager.Domain.Trabajadores;
using CaeManager.Domain.Visitas;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CaeManager.IntegrationTests.Dashboard;

/// <summary>
/// R-04: los recuentos propios de los KPI de Inicio (<see cref="ObtenerKpisDashboardQuery"/>) van en una sentencia por
/// tabla (Trabajadores, Centros con sus Clientes empresariales, Visitas); antes eran seis sin acotar y cinco acotado. Se
/// cuentan las sentencias con la etiqueta SQL de cada recuento (la evaluación de acceso y el estado de los Centros leen
/// esas tablas sin ella) y se comprueban las cifras de una siembra con cada caso contado y descartado y un segundo Tenant
/// que no debe contar nunca, ni con sus identificadores en el alcance. Lectura como <c>cae_app_runtime</c> con los
/// interceptores de sellado y de sesión RLS de producción (arnés de <c>ConsultasKpiAcotadasBajoRlsTests</c>).
/// </summary>
public class RecuentosDeKpisDeInicioBajoRlsTests : IAsyncLifetime
{
    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Guid _usuario = Guid.NewGuid();
    private readonly MedidorDeEtiquetas _medidor = new();
    private CaeManagerDbContext _propietario = null!;
    private CaeManagerDbContext _runtime = null!;
    private Guid _tenant, _clienteA1, _centroA1, _centroB, _trabajadorNuevo, _trabajadorAntiguo, _trabajadorB;
    private Guid _trabajadorEnElCorte;
    private DateTime _corteDeLaSiembra;
    private readonly DateTimeOffset _instanteVisitas = DateTimeOffset.UtcNow;

    public async Task InitializeAsync()
    {
        using var reloj = RelojDePrueba.FijarEn(_instanteVisitas);
        var tenantPorAmbito = new TenantActualPorAmbito();
        var opcionesPropietario = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(tenantPorAmbito))
            .Options;
        _propietario = new CaeManagerDbContext(opcionesPropietario, new EphemeralDataProtectionProvider(), tenantPorAmbito);
        await _propietario.Database.MigrateAsync();

        Tenant tenant = new("Tenant beneficiario medido"), otro = new("Otro Tenant beneficiario");
        _propietario.Tenants.AddRange(tenant, otro);
        await _propietario.SaveChangesAsync();
        _tenant = tenant.Id;

        await SembrarTenantMedidoAsync();
        await SembrarOtroTenantAsync(otro.Id);

        var tenantDeLaPeticion = new TenantActualDeLaPeticion(_tenant);
        var usuario = new CurrentUserServiceFalso(_usuario, tenantOrigenId: _tenant);
        var opcionesRuntime = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadenaConexion))
            .AddInterceptors(
                new TenantSelladoInterceptor(tenantDeLaPeticion),
                new TenantRlsConnectionInterceptor(tenantDeLaPeticion, new SinClienteActivo(), usuario, BaseDatosPostgresDePruebas.FirmanteContextoRls),
                _medidor)
            .Options;
        _runtime = new CaeManagerDbContext(opcionesRuntime, new EphemeralDataProtectionProvider(), tenantDeLaPeticion);
    }

    public async Task DisposeAsync()
    {
        await _runtime.DisposeAsync();
        await _propietario.DisposeAsync();
        await BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);
    }

    [Fact]
    public async Task Sin_acotar_cada_recuento_sale_en_una_sentencia_y_da_las_cifras_de_la_siembra()
    {
        var kpis = await LeerAsync(new AlcanceDatosServiceFalso());

        kpis.TrabajadoresActivos.Should().Be(3, "dos nuevos y uno antiguo; ni el dado de baja ni el del otro Tenant");
        kpis.TrabajadoresNuevosEsteMes.Should().Be(2, "el antiguo se dio de alta antes del día 1 del mes");
        kpis.Centros.Should().Be(3, "los tres del Tenant medido; el del otro Tenant no");
        kpis.ClientesEmpresarialesEnAlcance.Should().Be(2, "tres Centros de dos Clientes empresariales, sin repetir el que tiene dos");
        kpis.VisitasProgramadas.Should().Be(4, "mañana, de mañana a cinco días, dentro de diez y en curso; ni la cancelada ni la pasada");
        kpis.VisitasUrgentes.Should().Be(3, "las que empiezan antes del límite de aviso de 48 horas, acaben cuando acaben");

        _medidor.Ordenes.Should().BeGreaterThan(0, "control: el medidor observa las sentencias de la lectura");
        _medidor.SentenciasCon(ObtenerKpisDashboardQueryHandler.EtiquetaRecuentoTrabajadores).Should().Be(1, "antes: 2 (activos y nuevos este mes)");
        _medidor.SentenciasCon(ObtenerKpisDashboardQueryHandler.EtiquetaRecuentoCentros).Should().Be(1, "antes: 2 (Centros y Clientes empresariales distintos)");
        _medidor.SentenciasCon(ObtenerKpisDashboardQueryHandler.EtiquetaRecuentoVisitas).Should().Be(1, "antes: 2 (programadas y urgentes)");
    }

    [Fact]
    public async Task Con_alcance_acotado_se_conservan_el_alcance_y_el_Tenant_en_la_sentencia_agregada()
    {
        // Los identificadores del otro Tenant en el alcance no lo abren: el filtro de Tenant y la RLS siguen en la sentencia.
        var kpis = await LeerAsync(new AlcanceDatosServiceFalso(clienteIds: [_clienteA1], centroIds: [_centroA1, _centroB],
            trabajadorIds: [_trabajadorNuevo, _trabajadorAntiguo, _trabajadorB]));

        kpis.TrabajadoresActivos.Should().Be(2, "los dos del alcance del Tenant medido");
        kpis.TrabajadoresNuevosEsteMes.Should().Be(1);
        kpis.Centros.Should().Be(1, "el Centro del otro Tenant está en la lista y no cuenta");
        kpis.ClientesEmpresarialesEnAlcance.Should().Be(1, "con alcance acotado es la lista de Clientes empresariales");
        kpis.VisitasProgramadas.Should().Be(3, "las tres activas del Centro del alcance");
        kpis.VisitasUrgentes.Should().Be(2);

        _medidor.SentenciasCon(ObtenerKpisDashboardQueryHandler.EtiquetaRecuentoTrabajadores).Should().Be(1, "antes: 2");
        _medidor.SentenciasCon(ObtenerKpisDashboardQueryHandler.EtiquetaRecuentoCentros).Should().Be(1, "con alcance acotado ya era 1");
        _medidor.SentenciasCon(ObtenerKpisDashboardQueryHandler.EtiquetaRecuentoVisitas).Should().Be(1, "antes: 2");
    }

    private async Task<KpisDashboardDto> LeerAsync(IAlcanceDatosService alcance)
    {
        using var reloj = RelojDePrueba.FijarEn(_instanteVisitas);
        var servicios = new ServiceCollection();
        servicios.AddApplication();
        servicios.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        servicios.AddSingleton<ITenantActual>(new TenantActualDeLaPeticion(_tenant));
        servicios.AddSingleton<IUnitOfWork>(_runtime);
        servicios.AddSingleton<CaeManager.Application.Tenants.ITenantsQueryContext>(_runtime);
        servicios.AddSingleton<CaeManager.Application.Empresas.IEmpresasQueryContext>(_runtime);
        servicios.AddSingleton<CaeManager.Application.Proyectos.IProyectosQueryContext>(_runtime);
        servicios.AddSingleton<CaeManager.Application.Proyectos.IRequisitosEventoQueryContext>(_runtime);
        servicios.AddSingleton<CaeManager.Application.Centros.ICentrosQueryContext>(_runtime);
        servicios.AddSingleton<CaeManager.Application.EstadoMaterializado.IEstadoMaterializadoQueryContext>(_runtime);
        servicios.AddSingleton<CaeManager.Application.EstadoMaterializado.Frescura.ILectorVersionEstadoTenant>(new CaeManager.Infrastructure.EstadoMaterializado.LectorVersionEstadoTenant(_runtime));
        servicios.AddSingleton<CaeManager.Application.Trabajadores.ITrabajadoresQueryContext>(_runtime);
        servicios.AddSingleton<CaeManager.Application.TiposDocumento.ITiposDocumentoQueryContext>(_runtime);
        servicios.AddSingleton<CaeManager.Application.Documentos.IDocumentosQueryContext>(_runtime);
        servicios.AddSingleton<CaeManager.Application.DocumentosIa.IDocumentosIaQueryContext>(_runtime);
        servicios.AddSingleton<CaeManager.Application.Asignaciones.IAsignacionesQueryContext>(_runtime);
        servicios.AddSingleton<CaeManager.Application.Configuracion.IConfiguracionQueryContext>(_runtime);
        servicios.AddSingleton<CaeManager.Application.Visitas.IVisitasQueryContext>(_runtime);
        servicios.AddSingleton<CaeManager.Application.Comunicaciones.IComunicacionesQueryContext>(_runtime);
        servicios.AddSingleton<CaeManager.Application.Integraciones.IProveedoresPlataformaCaeQueryContext>(_runtime);
        servicios.AddSingleton(alcance);
        servicios.AddSingleton<ICurrentUserService>(new CurrentUserServiceFalso(_usuario, tenantOrigenId: _tenant));
        await using var proveedor = servicios.BuildServiceProvider();

        _medidor.Reiniciar();
        var mediator = proveedor.GetRequiredService<IMediator>();
        var kpis = await mediator.Send(new ObtenerKpisDashboardQuery());

        // El handler obtiene el corte de DateTime.UtcNow directamente. Si cambió de
        // mes desde la siembra, reconstruimos las dos altas en el mes nuevo antes
        // de medir de nuevo. Una de ellas tiene que caer justo en el límite.
        var ahora = DateTime.UtcNow;
        var (anyo, mes) = CorteDeMesDeNegocio.MesDe(ahora);
        var corte = CorteDeMesDeNegocio.InicioEnUtc(anyo, mes);
        if (corte == _corteDeLaSiembra)
            return kpis;

        // El cambio de mes solo afecta a las altas. La primera lectura también tiene
        // que respetar el número de sentencias y el resto de recuentos.
        _medidor.SentenciasCon(ObtenerKpisDashboardQueryHandler.EtiquetaRecuentoTrabajadores).Should().Be(1);
        _medidor.SentenciasCon(ObtenerKpisDashboardQueryHandler.EtiquetaRecuentoCentros).Should().Be(1);
        _medidor.SentenciasCon(ObtenerKpisDashboardQueryHandler.EtiquetaRecuentoVisitas).Should().Be(1);
        using (AmbitoTenantExplicito.Establecer(_tenant))
        {
            (await _propietario.Trabajadores.Where(t => t.Id == _trabajadorNuevo)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.CreadoEnUtc, ahora))).Should().Be(1);
            (await _propietario.Trabajadores.Where(t => t.Id == _trabajadorEnElCorte)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.CreadoEnUtc, corte))).Should().Be(1);
        }
        _medidor.Reiniciar();
        var segunda = await mediator.Send(new ObtenerKpisDashboardQuery());
        kpis.TrabajadoresActivos.Should().Be(segunda.TrabajadoresActivos);
        kpis.Centros.Should().Be(segunda.Centros);
        kpis.ClientesEmpresarialesEnAlcance.Should().Be(segunda.ClientesEmpresarialesEnAlcance);
        kpis.VisitasProgramadas.Should().Be(segunda.VisitasProgramadas);
        kpis.VisitasUrgentes.Should().Be(segunda.VisitasUrgentes);
        return segunda;
    }

    /// <summary>Dos Clientes empresariales con tres Centros; tres Trabajadores (uno antiguo) y uno de baja; cinco Visitas.</summary>
    private async Task SembrarTenantMedidoAsync()
    {
        using var ambito = AmbitoTenantExplicito.Establecer(_tenant);
        var (anyo, mes) = CorteDeMesDeNegocio.MesDe(DateTime.UtcNow);
        _corteDeLaSiembra = CorteDeMesDeNegocio.InicioEnUtc(anyo, mes);
        var hoy = DiaDeNegocio.Hoy();

        _propietario.ParametrosSistema.Add(new ParametroSistema(30, 15, horasAvisoVisita: 48, horasCriticasVisita: 24));
        var clienteA1 = Empresa.CrearComoCliente("Cervezas Duff Ibérica", "B12345674", false, null, null);
        var clienteA2 = Empresa.CrearComoCliente("Industrias Krusty", "B23456783", false, null, null);
        var empresa = new Empresa("Montajes Springfield S.L.", "B87654323");
        _propietario.Empresas.AddRange(clienteA1, clienteA2, empresa);
        await _propietario.SaveChangesAsync();
        _clienteA1 = clienteA1.Id;

        var centroA1 = new Centro(clienteA1.Id, empresa.Id, "Fábrica de Springfield");
        var centroA2 = new Centro(clienteA1.Id, empresa.Id, "Almacén de Springfield");
        var centroA3 = new Centro(clienteA2.Id, empresa.Id, "Plató de Krusty");
        _propietario.Centros.AddRange(centroA1, centroA2, centroA3);

        var nuevo = Trabajador.DeEmpresa(empresa.Id, "Homer", "Simpson", "77189989B");
        var antiguo = Trabajador.DeEmpresa(empresa.Id, "Lenny", "Leonard", DniValido(10000001));
        var otroNuevo = Trabajador.DeEmpresa(empresa.Id, "Carl", "Carlson", DniValido(10000002));
        var deBaja = Trabajador.DeEmpresa(empresa.Id, "Frank", "Grimes", DniValido(10000003));
        deBaja.MarcarComoEliminado(_usuario);
        _propietario.Trabajadores.AddRange(nuevo, antiguo, otroNuevo, deBaja);

        var cancelada = new Visita(centroA1.Id, hoy.AddDays(1), hoy.AddDays(1), notas: null);
        cancelada.Cancelar(DateTime.UtcNow, "Obra aplazada");
        _propietario.Visitas.AddRange(
            new Visita(centroA1.Id, hoy.AddDays(1), hoy.AddDays(1), notas: null),
            new Visita(centroA1.Id, hoy.AddDays(10), hoy.AddDays(10), notas: null),
            new Visita(centroA1.Id, hoy.AddDays(1), hoy.AddDays(5), notas: null), // empieza antes del límite y acaba después
            new Visita(centroA3.Id, hoy.AddDays(-1), hoy.AddDays(1), notas: null),
            cancelada,
            new Visita(centroA1.Id, hoy.AddDays(-5), hoy.AddDays(-3), notas: null));
        await _propietario.SaveChangesAsync();
        (_centroA1, _trabajadorNuevo, _trabajadorAntiguo) = (centroA1.Id, nuevo.Id, antiguo.Id);

        // El alta del antiguo, dos meses atrás: siempre antes del día 1 del mes en curso.
        var haceDosMeses = DateTime.UtcNow.AddMonths(-2);
        var actualizados = await _propietario.Trabajadores.Where(t => t.Id == antiguo.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.CreadoEnUtc, haceDosMeses));
        actualizados.Should().Be(1, "control de la siembra: el alta del antiguo se mueve al pasado");
        _trabajadorEnElCorte = otroNuevo.Id;
        (await _propietario.Trabajadores.Where(t => t.Id == otroNuevo.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.CreadoEnUtc, _corteDeLaSiembra))).Should().Be(1);
    }

    /// <summary>Un registro de cada tipo contado, en el otro Tenant: ninguno debe aparecer en las cifras del medido.</summary>
    private async Task SembrarOtroTenantAsync(Guid otroTenant)
    {
        using var ambito = AmbitoTenantExplicito.Establecer(otroTenant);
        var hoy = DiaDeNegocio.Hoy();

        _propietario.ParametrosSistema.Add(new ParametroSistema(30, 15, horasAvisoVisita: 48, horasCriticasVisita: 24));
        var cliente = Empresa.CrearComoCliente("Cliente del otro Tenant", "B76543214", false, null, null);
        var empresa = new Empresa("Empresa del otro Tenant", "B87654323");
        _propietario.Empresas.AddRange(cliente, empresa);
        await _propietario.SaveChangesAsync();

        var centro = new Centro(cliente.Id, empresa.Id, "Centro del otro Tenant");
        var trabajador = Trabajador.DeEmpresa(empresa.Id, "Trabajador", "Del otro Tenant", DniValido(20000001));
        _propietario.Centros.Add(centro);
        _propietario.Trabajadores.Add(trabajador);
        _propietario.Visitas.Add(new Visita(centro.Id, hoy.AddDays(1), hoy.AddDays(1), notas: null));
        await _propietario.SaveChangesAsync();
        (_centroB, _trabajadorB) = (centro.Id, trabajador.Id);
    }

    private static string DniValido(int numero) => $"{numero:D8}{"TRWAGMYFPDXBNJZSQVHLCKE"[numero % 23]}";

    /// <summary>Cuenta las sentencias SQL de la conexión de lectura y, por etiqueta, las que llevan cada una.</summary>
    private sealed class MedidorDeEtiquetas : DbCommandInterceptor
    {
        private ConcurrentQueue<string> _textos = new();

        public int Ordenes => _textos.Count;
        public int SentenciasCon(string etiqueta) => _textos.Count(t => t.Contains("-- " + etiqueta, StringComparison.Ordinal));
        public void Reiniciar() => _textos = new();

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            _textos.Enqueue(command.CommandText);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
        {
            _textos.Enqueue(command.CommandText);
            return base.ScalarExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private sealed class TenantActualPorAmbito : ITenantActual
    {
        public Guid? TenantId => AmbitoTenantExplicito.TenantIdActual;
    }

    /// <summary>Como el <c>TenantActual</c> real: primero el ámbito explícito, luego el Tenant de la sesión.</summary>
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
