using CaeManager.Domain.Common;
using System.Data.Common;
using CaeManager.Application.Common;
using CaeManager.Application.Dashboard.Queries;
using CaeManager.Application.DependencyInjection;
using CaeManager.Domain.Asignaciones;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Integraciones;
using CaeManager.Domain.Tenants;
using CaeManager.Domain.Trabajadores;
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
/// P2.4 (D-7 del piloto Outbound): los KPI de Inicio
/// (<see cref="ObtenerKpisDashboardQuery"/>) y de Visión de cartera
/// (<see cref="ObtenerKpisGlobalesQuery"/>, fan-out por Tenant) cuentan los
/// Centros de Trabajo bloqueados con <c>ICalculoEstadoCentroService</c> — una
/// acreditación Rechazada aplicable a su Centro lo bloquea aunque el porcentaje
/// documental siga al 100% —, y un Tenant sin Centros ni documentos sale «sin
/// datos», nunca como organización en verde.
///
/// <para>
/// «Bloqueado» es un estado del Trabajador (2026-10-03): los mismos KPI cuentan también los <b>Trabajadores bloqueados</b>
/// (<c>TrabajadoresBloqueados</c>, regla de acceso por Centro de <c>IEvaluacionDeAccesoPorCentroService</c>) en un cuarto Tenant C,
/// con un documento bloqueante ausente: no suma Centros bloqueados y no se cuela en los otros Tenants.
/// </para>
///
/// <para>
/// Tres Tenants: el del Operador CAE externo (origen de la sesión, sin datos),
/// un Tenant beneficiario A con una Rechazada aplicable a su Centro de Trabajo
/// y otro B con una Rechazada NO aplicable (tipo no requerido). La lectura va
/// <b>autenticando como <c>cae_app_runtime</c></b>, con los interceptores de
/// sellado y de sesión RLS de producción (mismo arnés que
/// <c>MiTrabajoRechazadaAplicableBajoRlsTests</c>, #821): si el cálculo del
/// Centro corriera fuera del <c>AmbitoTenantExplicito</c> de cada vuelta del
/// fan-out, RLS le ocultaría el Centro de A y el bloqueo saldría a 0; si se
/// mezclaran Tenants, el bloqueo de A aparecería en B. La siembra va como
/// propietario de la base, porque no es lo que se mide.
/// </para>
/// </summary>
public class KpisCentrosBloqueadosBajoRlsTests : IAsyncLifetime
{
    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Guid _usuario = Guid.NewGuid();
    private readonly ContadorDeComandos _contador = new();
    private CaeManagerDbContext _propietario = null!;
    private CaeManagerDbContext _runtime = null!;
    private ServiceProvider _servicios = null!;
    private Guid _tenantOrigen;
    private Guid _tenantA;
    private Guid _tenantB;
    private Guid _tenantC;
    private Guid _centroA;
    private Guid _centroC;
    private Guid _trabajadorBloqueadoC;
    private Guid[] _tiposBloqueantesC = [];

    public async Task InitializeAsync()
    {
        var tenantPorAmbito = new TenantActualPorAmbito();
        var opcionesPropietario = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(tenantPorAmbito))
            .Options;
        _propietario = new CaeManagerDbContext(opcionesPropietario, new EphemeralDataProtectionProvider(), tenantPorAmbito);
        await _propietario.Database.MigrateAsync();

        var tenantOrigen = new Tenant("Operador CAE externo de prueba");
        var tenantA = new Tenant("Tenant beneficiario con bloqueo");
        var tenantB = new Tenant("Tenant beneficiario sin bloqueo");
        var tenantC = new Tenant("Tenant beneficiario con Trabajador bloqueado");
        _propietario.Tenants.AddRange(tenantOrigen, tenantA, tenantB, tenantC);
        _tenantOrigen = tenantOrigen.Id;
        _tenantA = tenantA.Id;
        _tenantB = tenantB.Id;
        _tenantC = tenantC.Id;
        foreach (var delegante in new[] { _tenantA, _tenantB, _tenantC })
        {
            var delegacion = new DelegacionTenant(_tenantOrigen, delegante);
            _propietario.DelegacionesTenant.Add(delegacion);
            _propietario.AsignacionesOperadorDelegadoConRevocadas.Add(new AsignacionOperadorDelegado(delegacion.Id, _usuario, "GestorCae"));
        }
        await _propietario.SaveChangesAsync();

        // El Tenant del Operador CAE no tiene ni Centros ni documentos: solo
        // el ParametroSistema que cada vuelta del fan-out lee.
        using (AmbitoTenantExplicito.Establecer(_tenantOrigen))
        {
            _propietario.ParametrosSistema.Add(new ParametroSistema(umbralAmbarDias: 30, umbralRojoDias: 15));
            await _propietario.SaveChangesAsync();
        }

        _centroA = await SembrarTenantConRechazadaAsync(_tenantA, requerido: RequisitoDocumental.Si);
        await SembrarTenantConRechazadaAsync(_tenantB, requerido: RequisitoDocumental.No);
        await SembrarTenantConTrabajadorBloqueadoAsync(_tenantC);

        var tenantDeLaPeticion = new TenantActualDeLaPeticion(_tenantOrigen);
        var usuario = new CurrentUserServiceFalso(_usuario, tenantOrigenId: _tenantOrigen);
        var opcionesRuntime = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadenaConexion))
            .AddInterceptors(
                new TenantSelladoInterceptor(tenantDeLaPeticion),
                new TenantRlsConnectionInterceptor(tenantDeLaPeticion, new SinClienteActivo(), usuario, BaseDatosPostgresDePruebas.FirmanteContextoRls),
                _contador)
            .Options;
        _runtime = new CaeManagerDbContext(opcionesRuntime, new EphemeralDataProtectionProvider(), tenantDeLaPeticion);

        var servicios = new ServiceCollection();
        servicios.AddApplication();
        servicios.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        servicios.AddSingleton<ITenantActual>(tenantDeLaPeticion);
        servicios.AddSingleton<IUnitOfWork>(_runtime);
        servicios.AddSingleton<CaeManager.Application.Tenants.ITenantsQueryContext>(_runtime);
        // ObtenerClientesAutorizadosQuery lee también la vía de Operación.
        servicios.AddSingleton<CaeManager.Application.Operaciones.IOperacionesQueryContext>(_runtime);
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
        servicios.AddSingleton<IAlcanceDatosService>(new AlcanceDatosServiceFalso());
        servicios.AddSingleton<ICurrentUserService>(usuario);
        _servicios = servicios.BuildServiceProvider();
    }

    public async Task DisposeAsync()
    {
        _servicios.Dispose();
        await _runtime.DisposeAsync();
        await _propietario.DisposeAsync();
        await BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);
    }

    /// <summary>
    /// Control del instrumento: la conexión de lectura está de verdad bajo RLS.
    /// Sin filtro global de EF, fuera del ámbito de A no se ve su Centro.
    /// </summary>
    [Fact]
    public async Task La_lectura_va_bajo_RLS_efectiva()
    {
        (await _runtime.Centros.IgnoreQueryFilters().CountAsync(c => c.Id == _centroA)).Should().Be(0,
            "fuera del ámbito de A, app.tenant_id es el Tenant de origen y RLS oculta el Centro");

        using (AmbitoTenantExplicito.Establecer(_tenantA))
            (await _runtime.Centros.IgnoreQueryFilters().CountAsync(c => c.Id == _centroA)).Should().Be(1);
    }

    [Fact]
    public async Task Vision_de_cartera_cuenta_el_bloqueo_solo_en_su_Tenant_y_no_da_en_verde_ni_al_bloqueado_ni_al_vacio()
    {
        var kpis = await _servicios.GetRequiredService<IMediator>().Send(new ObtenerKpisGlobalesQuery());

        var porTenant = kpis.ClientesConMasRiesgo.ToDictionary(c => c.TenantId);
        porTenant.Keys.Should().BeEquivalentTo([_tenantOrigen, _tenantA, _tenantB, _tenantC]);

        var a = porTenant[_tenantA];
        a.CentrosBloqueados.Should().Be(1, "la Rechazada es aplicable a su Centro de Trabajo (D-7)");
        a.TasaCumplimientoDocumental.Should().Be(100, "control: el porcentaje documental no ve el rechazo");
        a.AdmiteVeredictoVerde.Should().BeFalse("nunca «apto» con una Rechazada aplicable");

        var b = porTenant[_tenantB];
        b.CentrosBloqueados.Should().Be(0,
            "su Rechazada no es aplicable (tipo no requerido y sin fila del Centro), y el bloqueo de A no se cuela en B");
        b.SinDatos.Should().BeTrue("el único documento de B no es exigible");
        b.AdmiteVeredictoVerde.Should().BeFalse("un documento opcional no acredita cumplimiento");

        var origen = porTenant[_tenantOrigen];
        origen.SinDatos.Should().BeTrue("el Tenant del Operador CAE no tiene Centros ni documentos");
        origen.CentrosBloqueados.Should().Be(0);
        origen.AdmiteVeredictoVerde.Should().BeFalse("«sin datos» no es una organización en verde");

        kpis.CentrosBloqueados.Should().Be(1);
        kpis.HayCumplimientoDocumentalQueMedir.Should().BeTrue();

        // «Bloqueado» es del Trabajador: el bloqueo de la plataforma de A no es un Trabajador bloqueado, y al revés.
        a.TrabajadoresBloqueados.Should().Be(0, "su documento es vigente en TALVEG y no hay requisito bloqueante: nadie queda sin entrar");
        b.TrabajadoresBloqueados.Should().Be(0);
        origen.TrabajadoresBloqueados.Should().Be(0);
        var c = porTenant[_tenantC];
        c.TrabajadoresBloqueados.Should().Be(1, "su Trabajador no tiene los dos documentos bloqueantes que su Centro exige, y cuenta una vez");
        c.CentrosBloqueados.Should().Be(0, "el bloqueo de un documento no pone al Centro en Bloqueado");
        c.AdmiteVeredictoVerde.Should().BeFalse("con un Trabajador bloqueado la organización no está al día");
        kpis.TrabajadoresBloqueados.Should().Be(1, "la suma de la cartera cuenta el Trabajador de C una vez");
    }

    [Fact]
    public async Task Un_documento_exigido_vigente_permite_el_verde_aunque_haya_un_rechazo_de_un_tipo_opcional()
    {
        using (AmbitoTenantExplicito.Establecer(_tenantB))
        {
            var trabajador = await _propietario.Trabajadores.SingleAsync();
            var exigido = new TipoDocumento("Formación adicional", null, false, 2, AmbitoAplicacion.Trabajador, requerido: RequisitoDocumental.Si);
            _propietario.TiposDocumento.Add(exigido);
            await _propietario.SaveChangesAsync();
            var hoy = DiaDeNegocio.Hoy();
            _propietario.Documentos.Add(Documento.DeTrabajador(trabajador.Id, exigido.Id, hoy, VigenciaDocumento.VenceEl(hoy.AddYears(1))));
            await _propietario.SaveChangesAsync();
        }

        var kpis = await _servicios.GetRequiredService<IMediator>().Send(new ObtenerKpisGlobalesQuery());
        var b = kpis.ClientesConMasRiesgo.Single(fila => fila.TenantId == _tenantB);
        b.SinDatos.Should().BeFalse();
        b.TasaCumplimientoDocumental.Should().Be(100);
        b.AdmiteVeredictoVerde.Should().BeTrue("control positivo de la misma organización con datos y sin bloqueo");
    }

    [Fact]
    public async Task Inicio_cuenta_los_Trabajadores_bloqueados_del_Tenant_activo_y_no_los_de_otros()
    {
        var mediador = _servicios.GetRequiredService<IMediator>();

        KpisDashboardDto enC, enA;
        using (AmbitoTenantExplicito.Establecer(_tenantC))
            enC = await mediador.Send(new ObtenerKpisDashboardQuery());
        using (AmbitoTenantExplicito.Establecer(_tenantA))
            enA = await mediador.Send(new ObtenerKpisDashboardQuery());

        enC.TrabajadoresBloqueados.Should().Be(1);
        enC.CentrosBloqueados.Should().Be(0);
        enA.TrabajadoresBloqueados.Should().Be(0, "el Trabajador bloqueado de C no se ve ni se cuenta en A");
    }

    [Fact]
    public async Task El_anillo_cuenta_lo_que_falta_solo_en_el_Tenant_beneficiario_activo()
    {
        var mediador = _servicios.GetRequiredService<IMediator>();
        var consulta = new ObtenerKpisDashboardQuery { IncluirExigiblesDeInicio = true };
        using (AmbitoTenantExplicito.Establecer(_tenantC))
        {
            var c = await mediador.Send(consulta);
            c.Recibidos.Should().Be(new FraccionCumplimiento(2, 2));
            c.Fraccion.Should().Be(new FraccionCumplimiento(2, 4));
            c.ExigiblesDeInicio.Should().Be(new FraccionCumplimiento(2, 4));
        }
        using (AmbitoTenantExplicito.Establecer(_tenantB))
        {
            var b = await mediador.Send(consulta);
            b.Recibidos.Requeridos.Should().Be(1);
            b.Fraccion.Should().Be(FraccionCumplimiento.SinRequisitos);
            b.ExigiblesDeInicio.Should().Be(FraccionCumplimiento.SinRequisitos);
        }
    }

    [Fact]
    public async Task Inicio_cuenta_el_Centro_bloqueado_del_Tenant_activo()
    {
        var mediador = _servicios.GetRequiredService<IMediator>();

        KpisDashboardDto enA, enOrigen;
        using (AmbitoTenantExplicito.Establecer(_tenantA))
            enA = await mediador.Send(new ObtenerKpisDashboardQuery());
        enOrigen = await mediador.Send(new ObtenerKpisDashboardQuery());

        enA.Centros.Should().Be(1);
        enA.CentrosBloqueados.Should().Be(1);
        enA.SinDatos.Should().BeFalse();
        enOrigen.CentrosBloqueados.Should().Be(0, "fuera del ámbito de A, su bloqueo no se ve");
        enOrigen.SinDatos.Should().BeTrue();
    }

    /// <summary>
    /// Decisión del propietario, 2026-10-09 («que no dé 100 %»): un Tenant con Centros de Trabajo y sin ningún Documento
    /// de Trabajador no enseña 100 %. Si sus Centros exigen algún par (A: un Trabajador asignado y un tipo requerido) da
    /// 0 %, conservando la herencia global aunque el porcentaje del Centro solo cuente inclusiones explícitas;
    /// si no exigen ninguno (B: tipo no requerido) no hay nada que medir. Se mide en Inicio
    /// y en la fila de Visión de cartera, que reutiliza la misma consulta por Tenant.
    /// </summary>
    [Fact]
    public async Task Sin_ningun_documento_de_Trabajador_Inicio_y_Vision_de_cartera_no_dan_cien_por_cien()
    {
        var mediador = _servicios.GetRequiredService<IMediator>();

        async Task<KpisDashboardDto> InicioDeAsync(Guid tenantId)
        {
            using var ambito = AmbitoTenantExplicito.Establecer(tenantId);
            return await mediador.Send(new ObtenerKpisDashboardQuery());
        }

        var antesA = await InicioDeAsync(_tenantA);
        (antesA.TasaCumplimientoDocumental, antesA.SinDatos, antesA.Fraccion.Requeridos).Should().Be(
            (100, false, 1), "control: con su documento vigente, A sigue dando la cifra de siempre");
        var antesC = await InicioDeAsync(_tenantC);

        await BorrarDocumentosDeTrabajadorAsync(_tenantA);
        using (AmbitoTenantExplicito.Establecer(_tenantA))
            (await _propietario.TiposDocumentoCentros.CountAsync()).Should().Be(0,
                "control: los requisitos de A son heredados, no inclusiones explícitas del Centro");
        await BorrarDocumentosDeTrabajadorAsync(_tenantB);

        var enA = await InicioDeAsync(_tenantA);
        enA.Centros.Should().Be(1, "control: el Centro sigue en el alcance");
        enA.DocumentosDeTrabajador.Should().Be(0, "control: ya no queda ningún Documento de Trabajador");
        (enA.TasaCumplimientoDocumental, enA.SinDatos, enA.Fraccion.Requeridos).Should().Be(
            (0, false, 1), "un par exigido y ningún documento: 0 %, no 100 %");

        var enB = await InicioDeAsync(_tenantB);
        enB.Centros.Should().Be(1, "control: el Centro sigue en el alcance");
        (enB.SinDatos, enB.Fraccion.Requeridos).Should().Be(
            (true, 0), "nada exigido y ningún documento: sin datos, igual que el porcentaje null de Centros y Empresas");

        var enC = await InicioDeAsync(_tenantC);
        (enC.TasaCumplimientoDocumental, enC.SinDatos, enC.Fraccion).Should().Be(
            (antesC.TasaCumplimientoDocumental, antesC.SinDatos, antesC.Fraccion), "control: borrar en otros Tenants no lo cambia");
        antesC.Fraccion.Should().Be(new FraccionCumplimiento(2, 4), "dos inclusiones explícitas por cada uno de los dos Trabajadores");

        var porTenant = (await mediador.Send(new ObtenerKpisGlobalesQuery())).ClientesConMasRiesgo.ToDictionary(c => c.TenantId);
        (porTenant[_tenantA].TasaCumplimientoDocumental, porTenant[_tenantA].SinDatos).Should().Be((0, false));
        porTenant[_tenantB].SinDatos.Should().BeTrue();
        porTenant[_tenantB].AdmiteVeredictoVerde.Should().BeFalse("«sin datos» no es una organización en verde");
    }

    /// <summary>
    /// Coste: el recuento de bloqueos es una llamada por lotes a
    /// <c>ICalculoEstadoCentroService</c>, no una por Centro. Triplicar los
    /// Centros de Trabajo del Tenant no cambia el número de órdenes SQL.
    /// </summary>
    [Fact]
    public async Task El_numero_de_consultas_no_crece_con_el_numero_de_Centros()
    {
        var mediador = _servicios.GetRequiredService<IMediator>();

        // Cada medida en su propio ámbito de DI, como una petición: el memo Scoped de ParametroSistema empieza vacío en las
        // dos y la segunda no se ahorra la lectura que hizo la primera.
        async Task<int> ContarAsync()
        {
            using var alcance = _servicios.CreateScope();
            using var ambito = AmbitoTenantExplicito.Establecer(_tenantA);
            var antes = _contador.Total;
            var kpis = await alcance.ServiceProvider.GetRequiredService<IMediator>().Send(new ObtenerKpisDashboardQuery());
            kpis.Centros.Should().BeGreaterThan(0);
            return _contador.Total - antes;
        }

        var conUno = await ContarAsync();
        await SembrarCentrosBloqueadosExtraAsync(_tenantA, cuantos: 2);
        var conTres = await ContarAsync();

        conUno.Should().BeGreaterThan(0, "control: el contador observa las órdenes de la lectura");
        conTres.Should().Be(conUno, "sin N+1: las mismas consultas para 1 que para 3 Centros de Trabajo");

        using (AmbitoTenantExplicito.Establecer(_tenantA))
            (await mediador.Send(new ObtenerKpisDashboardQuery())).CentrosBloqueados.Should().Be(3,
                "control: los Centros añadidos también están bloqueados y se cuentan");
    }

    /// <summary>
    /// «Trabajadores bloqueados» cuenta Trabajadores, no pares Trabajador-Centro: el mismo Trabajador sin los documentos
    /// bloqueantes en tres Centros del Tenant cuenta uno, y el recuento sigue sin una consulta por Centro.
    /// </summary>
    [Fact]
    public async Task El_mismo_Trabajador_bloqueado_en_varios_Centros_cuenta_una_vez_y_sin_consultas_por_Centro()
    {
        // Cada medida en su propio ámbito de DI, como una petición (memo Scoped de ParametroSistema vacío en las dos).
        async Task<(KpisDashboardDto Kpis, int Consultas)> MedirAsync()
        {
            using var alcance = _servicios.CreateScope();
            using var ambito = AmbitoTenantExplicito.Establecer(_tenantC);
            var antes = _contador.Total;
            var kpis = await alcance.ServiceProvider.GetRequiredService<IMediator>().Send(new ObtenerKpisDashboardQuery());
            return (kpis, _contador.Total - antes);
        }

        var (conUno, consultasConUno) = await MedirAsync();
        await SembrarCentrosExtraConElMismoTrabajadorBloqueadoAsync(_tenantC, cuantos: 2);
        var (conTres, consultasConTres) = await MedirAsync();

        conUno.TrabajadoresBloqueados.Should().Be(1);
        conTres.Centros.Should().Be(conUno.Centros + 2, "control: los Centros añadidos están en el Tenant");
        conTres.TrabajadoresBloqueados.Should().Be(1, "es el mismo Trabajador, bloqueado en tres Centros");
        consultasConUno.Should().BeGreaterThan(0, "control: el contador observa las órdenes de la lectura");
        consultasConTres.Should().Be(consultasConUno, "sin N+1: las mismas consultas para 1 que para 3 Centros");
    }

    /// <summary>Deja el Tenant sin ningún Documento (y sin las acreditaciones que cuelgan de ellos); Centros, Trabajadores, Asignaciones y tipos siguen.</summary>
    private async Task BorrarDocumentosDeTrabajadorAsync(Guid tenantId)
    {
        using var ambito = AmbitoTenantExplicito.Establecer(tenantId);
        await _propietario.AcreditacionesDocumentoPlataforma.ExecuteDeleteAsync();
        (await _propietario.Documentos.ExecuteDeleteAsync()).Should().Be(1, "control: el Tenant tenía un Documento de Trabajador");
    }

    /// <summary>
    /// En el Tenant dado: un Centro de Trabajo con un Trabajador asignado y un
    /// Documento vigente en TALVEG cuya acreditación rechaza la plataforma del
    /// Centro. Con <paramref name="requerido"/> = Si el tipo aplica al Centro
    /// (bloquea); con No, ni es requerido ni tiene fila del Centro (no aplica).
    /// </summary>
    private async Task<Guid> SembrarTenantConRechazadaAsync(Guid tenantId, RequisitoDocumental requerido)
    {
        using var ambito = AmbitoTenantExplicito.Establecer(tenantId);

        var cliente = Empresa.CrearComoCliente("Cervezas Duff Ibérica", "B12345674", false, null, null);
        var empresa = new Empresa("Montajes Springfield S.L.", "B87654323");
        _propietario.Empresas.AddRange(cliente, empresa);
        _propietario.ParametrosSistema.Add(new ParametroSistema(umbralAmbarDias: 30, umbralRojoDias: 15));
        var tipo = new TipoDocumento("Formación 60h", null, aplicaVencimientoAutomatico: false, 1, AmbitoAplicacion.Trabajador, requerido: requerido);
        _propietario.TiposDocumento.Add(tipo);
        var proveedor = new ProveedorPlataformaCae($"PLAT-{Guid.NewGuid():N}"[..14], "Plataforma de prueba");
        _propietario.ProveedoresPlataformaCae.Add(proveedor);
        await _propietario.SaveChangesAsync();

        var centro = new Centro(cliente.Id, empresa.Id, "Fábrica de Springfield");
        var trabajador = Trabajador.DeEmpresa(empresa.Id, "Homer", "Simpson", "77189989B");
        _propietario.Centros.Add(centro);
        _propietario.Trabajadores.Add(trabajador);
        await _propietario.SaveChangesAsync();

        var hoy = DiaDeNegocio.Hoy();
        _propietario.Asignaciones.Add(new Asignacion(trabajador.Id, centro.Id, hoy));
        var documento = Documento.DeTrabajador(trabajador.Id, tipo.Id, hoy, VigenciaDocumento.VenceEl(hoy.AddYears(1)));
        _propietario.Documentos.Add(documento);
        var canal = CanalGestionDocumental.DePlataforma(centro.Id, "Acceso de prueba", proveedor.Id, null, null, null);
        _propietario.CanalesGestionDocumental.Add(canal);
        await _propietario.SaveChangesAsync();

        var acreditacion = new AcreditacionDocumentoPlataforma(documento.Id, canal.Id);
        acreditacion.Rechazar(CausaRechazoAcreditacion.Otro, "Documento ilegible", DateTime.UtcNow);
        _propietario.AcreditacionesDocumentoPlataforma.Add(acreditacion);
        await _propietario.SaveChangesAsync();

        return centro.Id;
    }

    /// <summary>
    /// En el Tenant dado: un Centro de Trabajo con gestión CAE (un canal de plataforma) que exige un documento bloqueante de
    /// Trabajador, y un Trabajador asignado que NO lo tiene (ausente): bloqueado en ese Centro por la regla de acceso.
    /// </summary>
    private async Task SembrarTenantConTrabajadorBloqueadoAsync(Guid tenantId)
    {
        using var ambito = AmbitoTenantExplicito.Establecer(tenantId);

        var cliente = Empresa.CrearComoCliente("Cervezas Duff Ibérica", "B12345674", false, null, null);
        var empresa = new Empresa("Montajes Springfield S.L.", "B87654323");
        _propietario.Empresas.AddRange(cliente, empresa);
        _propietario.ParametrosSistema.Add(new ParametroSistema(umbralAmbarDias: 30, umbralRojoDias: 15));
        var tipo = new TipoDocumento("Formulario de acceso", null, aplicaVencimientoAutomatico: false, 1, AmbitoAplicacion.Trabajador, requerido: RequisitoDocumental.No);
        // Dos requisitos bloqueantes ausentes para el MISMO Trabajador: sigue siendo un solo Trabajador bloqueado.
        var segundoTipo = new TipoDocumento("Reconocimiento médico", null, aplicaVencimientoAutomatico: false, 2, AmbitoAplicacion.Trabajador, requerido: RequisitoDocumental.No);
        _propietario.TiposDocumento.AddRange(tipo, segundoTipo);
        var proveedor = new ProveedorPlataformaCae($"PLAT-{Guid.NewGuid():N}"[..14], "Plataforma de prueba");
        _propietario.ProveedoresPlataformaCae.Add(proveedor);
        await _propietario.SaveChangesAsync();

        var centro = new Centro(cliente.Id, empresa.Id, "Fábrica de Springfield");
        var trabajador = Trabajador.DeEmpresa(empresa.Id, "Homer", "Simpson", "77189989B");
        _propietario.Centros.Add(centro);
        _propietario.Trabajadores.Add(trabajador);
        await _propietario.SaveChangesAsync();

        // Un segundo Trabajador con los dos documentos vigentes: cumple, NO está bloqueado y no debe contar (control del filtro).
        var alDia = Trabajador.DeEmpresa(empresa.Id, "Marge", "Simpson", "00000000T");
        _propietario.Trabajadores.Add(alDia);
        await _propietario.SaveChangesAsync();

        var hoy = DiaDeNegocio.Hoy();
        _propietario.Asignaciones.Add(new Asignacion(trabajador.Id, centro.Id, hoy));
        _propietario.Asignaciones.Add(new Asignacion(alDia.Id, centro.Id, hoy));
        foreach (var tipoCumplido in new[] { tipo, segundoTipo })
            _propietario.Documentos.Add(Documento.DeTrabajador(alDia.Id, tipoCumplido.Id, hoy, VigenciaDocumento.VenceEl(hoy.AddYears(1))));
        _propietario.CanalesGestionDocumental.Add(CanalGestionDocumental.DePlataforma(centro.Id, "Acceso de prueba", proveedor.Id, null, null, null));
        _propietario.TiposDocumentoCentros.Add(new TipoDocumentoCentro(tipo.Id, centro.Id, incluido: true, bloqueaAcceso: true));
        _propietario.TiposDocumentoCentros.Add(new TipoDocumentoCentro(segundoTipo.Id, centro.Id, incluido: true, bloqueaAcceso: true));
        await _propietario.SaveChangesAsync();

        _centroC = centro.Id;
        _trabajadorBloqueadoC = trabajador.Id;
        _tiposBloqueantesC = [tipo.Id, segundoTipo.Id];
    }

    /// <summary>
    /// Más Centros de Trabajo en C, cada uno con gestión CAE, los mismos dos requisitos bloqueantes y el MISMO Trabajador sin
    /// los documentos: es un solo Trabajador bloqueado en varios Centros (se cuenta una vez, no una por Centro).
    /// </summary>
    private async Task SembrarCentrosExtraConElMismoTrabajadorBloqueadoAsync(Guid tenantId, int cuantos)
    {
        using var ambito = AmbitoTenantExplicito.Establecer(tenantId);

        var centroBase = await _propietario.Centros.SingleAsync(c => c.Id == _centroC);
        var proveedorId = await _propietario.ProveedoresPlataformaCae.Select(p => p.Id).FirstAsync();
        var hoy = DiaDeNegocio.Hoy();

        for (var i = 0; i < cuantos; i++)
        {
            var centro = new Centro(centroBase.ClienteId, centroBase.EmpresaId, $"Centro extra bloqueante {i}");
            _propietario.Centros.Add(centro);
            await _propietario.SaveChangesAsync();

            _propietario.Asignaciones.Add(new Asignacion(_trabajadorBloqueadoC, centro.Id, hoy));
            _propietario.CanalesGestionDocumental.Add(
                CanalGestionDocumental.DePlataforma(centro.Id, $"Acceso extra {i}", proveedorId, null, null, null));
            foreach (var tipoId in _tiposBloqueantesC)
                _propietario.TiposDocumentoCentros.Add(new TipoDocumentoCentro(tipoId, centro.Id, incluido: true, bloqueaAcceso: true));
            await _propietario.SaveChangesAsync();
        }
    }

    /// <summary>Más Centros de Trabajo en el Tenant, cada uno con su canal y la misma acreditación rechazada del Documento requerido ya sembrado.</summary>
    private async Task SembrarCentrosBloqueadosExtraAsync(Guid tenantId, int cuantos)
    {
        using var ambito = AmbitoTenantExplicito.Establecer(tenantId);

        var centroBase = await _propietario.Centros.SingleAsync(c => c.Id == _centroA);
        var trabajadorId = await _propietario.Asignaciones.Where(a => a.CentroId == _centroA).Select(a => a.TrabajadorId).SingleAsync();
        var documentoId = await _propietario.Documentos.Where(d => d.TrabajadorId == trabajadorId).Select(d => d.Id).SingleAsync();
        var proveedorId = await _propietario.ProveedoresPlataformaCae.Select(p => p.Id).FirstAsync();
        var hoy = DiaDeNegocio.Hoy();

        for (var i = 0; i < cuantos; i++)
        {
            var centro = new Centro(centroBase.ClienteId, centroBase.EmpresaId, $"Centro extra {i}");
            _propietario.Centros.Add(centro);
            await _propietario.SaveChangesAsync();

            _propietario.Asignaciones.Add(new Asignacion(trabajadorId, centro.Id, hoy));
            var canal = CanalGestionDocumental.DePlataforma(centro.Id, $"Acceso extra {i}", proveedorId, null, null, null);
            _propietario.CanalesGestionDocumental.Add(canal);
            await _propietario.SaveChangesAsync();

            var acreditacion = new AcreditacionDocumentoPlataforma(documentoId, canal.Id);
            acreditacion.Rechazar(CausaRechazoAcreditacion.Otro, "Documento ilegible", DateTime.UtcNow);
            _propietario.AcreditacionesDocumentoPlataforma.Add(acreditacion);
            await _propietario.SaveChangesAsync();
        }
    }

    /// <summary>Cuenta las órdenes SQL que ejecuta EF por la conexión de lectura.</summary>
    private sealed class ContadorDeComandos : DbCommandInterceptor
    {
        private int _total;

        public int Total => Volatile.Read(ref _total);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _total);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _total);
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
