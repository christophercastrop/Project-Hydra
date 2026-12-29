using CaeManager.Application.Common;
using CaeManager.Application.Configuracion;
using CaeManager.Application.Configuracion.Commands.ActualizarSeguridadAcceso;
using CaeManager.Application.Configuracion.Queries;
using CaeManager.Application.Tenants;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Comercial;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Tenants;
using FluentAssertions;
using FluentValidation.TestHelper;

namespace CaeManager.Application.Tests.Configuracion;

/// <summary>
/// Solo el Administrador del Tenant, leído en la base, cambia su seguridad de acceso. El Tenant es
/// siempre el actual, y el Tenant de plataforma queda fuera para no rebajar a los Actores de
/// Plataforma TALVEG (ASVS 4.0.3 V3.3.2, V2.8, V4.1.3).
/// </summary>
public class SeguridadAccesoTests
{
    private static readonly Guid Usuario = Guid.NewGuid();
    private static readonly Guid OtroTenant = Guid.NewGuid();

    [Fact]
    public async Task El_Administrador_del_Tenant_guarda_el_plazo_y_la_exigencia()
    {
        var (tenant, tenants) = Tenants();
        var parametros = new ParametroSistema(30, 15);
        var unidad = new UnitOfWorkFalso();

        var resultado = await Manejador(tenant.Id, tenant.Id, tenants, parametros, unidad)
            .Handle(new ActualizarSeguridadAccesoCommand(new(30, 20), new(false, true)), default);

        resultado.EsExitoso.Should().BeTrue();
        parametros.MinutosInactividadSesion.Should().Be(20);
        parametros.ExigeSegundoFactorTodosLosPerfiles.Should().BeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Editar_solo_el_plazo_respeta_la_exigencia_actual(bool exige)
    {
        var (tenant, tenants) = Tenants();
        var parametros = new ParametroSistema(30, 15);
        parametros.ActualizarSeguridadAcceso(20, exige);

        var resultado = await Manejador(tenant.Id, tenant.Id, tenants, parametros, new UnitOfWorkFalso())
            .Handle(new ActualizarSeguridadAccesoCommand(new(20, 10), null), default);

        resultado.EsExitoso.Should().BeTrue();
        parametros.MinutosInactividadSesion.Should().Be(10);
        parametros.ExigeSegundoFactorTodosLosPerfiles.Should().Be(exige);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Editar_solo_la_exigencia_respeta_el_plazo_actual(bool exige)
    {
        var (tenant, tenants) = Tenants();
        var parametros = new ParametroSistema(30, 15);
        parametros.ActualizarSeguridadAcceso(10, exige);
        var comando = new ActualizarSeguridadAccesoCommand(null, new(exige, !exige));
        new ActualizarSeguridadAccesoCommandValidator().TestValidate(comando).IsValid.Should().BeTrue();

        var resultado = await Manejador(tenant.Id, tenant.Id, tenants, parametros, new UnitOfWorkFalso())
            .Handle(comando, default);

        resultado.EsExitoso.Should().BeTrue();
        parametros.MinutosInactividadSesion.Should().Be(10);
        parametros.ExigeSegundoFactorTodosLosPerfiles.Should().Be(!exige);
    }

    [Theory]
    [InlineData(30, true)]
    [InlineData(20, false)]
    public async Task Si_un_valor_editado_ya_cambio_no_guarda_ninguno(int minutos, bool exige)
    {
        var (tenant, tenants) = Tenants();
        var parametros = new ParametroSistema(30, 15);
        parametros.ActualizarSeguridadAcceso(minutos, exige);
        var unidad = new UnitOfWorkFalso();
        var transaccion = new TransaccionDeComandoFalsa();
        var resultado = await Manejador(tenant.Id, tenant.Id, tenants, new RepositorioFalso(parametros), unidad, transaccion)
            .Handle(new ActualizarSeguridadAccesoCommand(new(30, 10), new(false, true)), default);

        resultado.Error.Should().Be(ActualizarSeguridadAccesoCommandHandler.Conflicto);
        transaccion.Deshechas.Should().Be(1);
        unidad.VecesGuardado.Should().Be(0);
        parametros.MinutosInactividadSesion.Should().Be(minutos);
        parametros.ExigeSegundoFactorTodosLosPerfiles.Should().Be(exige);
    }

    /// <summary>
    /// #2294: la generación de la política de la extensión la sube la base, con el plazo nuevo, antes de leer y guardar
    /// la fila y dentro de la misma transacción. La entidad no la toca: una suma en memoria perdería subidas concurrentes.
    /// </summary>
    [Fact]
    public async Task La_generacion_sube_en_la_base_antes_de_guardar_y_en_la_misma_transaccion()
    {
        var (tenant, tenants) = Tenants();
        var parametros = new ParametroSistema(30, 15);
        var repositorio = new RepositorioFalso(parametros);
        var unidad = new UnitOfWorkFalso();
        var transaccion = new TransaccionDeComandoFalsa();

        var resultado = await Manejador(tenant.Id, tenant.Id, tenants, repositorio, unidad, transaccion)
            .Handle(new ActualizarSeguridadAccesoCommand(new(30, 10), null), default);

        resultado.EsExitoso.Should().BeTrue();
        repositorio.Llamadas.Should().Equal("Subir(10)", "Obtener");
        transaccion.Confirmadas.Should().Be(1);
        unidad.VecesGuardado.Should().Be(1);
        parametros.MinutosInactividadSesion.Should().Be(10);
        parametros.GeneracionPoliticaExtension.Should().Be(0, "la entidad no suma: la subida es de la base");
    }

    [Fact]
    public async Task Sin_fila_de_ajustes_no_se_guarda_nada_y_se_deshace()
    {
        var (tenant, tenants) = Tenants();
        var parametros = new ParametroSistema(30, 15);
        var repositorio = new RepositorioFalso(parametros, conFila: false);
        var unidad = new UnitOfWorkFalso();
        var transaccion = new TransaccionDeComandoFalsa();

        var resultado = await Manejador(tenant.Id, tenant.Id, tenants, repositorio, unidad, transaccion)
            .Handle(new ActualizarSeguridadAccesoCommand(new(30, 10), new(false, true)), default);

        resultado.Error.Should().Be(ActualizarSeguridadAccesoCommandHandler.SinAjustes);
        repositorio.Llamadas.Should().Equal("Subir(10)");
        transaccion.Deshechas.Should().Be(1);
        unidad.VecesGuardado.Should().Be(0);
        parametros.MinutosInactividadSesion.Should().Be(30);
    }

    [Fact]
    public async Task Quien_no_puede_editar_no_sube_la_generacion()
    {
        var (tenant, tenants) = Tenants();
        var repositorio = new RepositorioFalso(new ParametroSistema(30, 15));
        var transaccion = new TransaccionDeComandoFalsa();

        await Manejador(tenant.Id, OtroTenant, tenants, repositorio, new UnitOfWorkFalso(), transaccion)
            .Handle(new ActualizarSeguridadAccesoCommand(new(30, 5), null), default);

        repositorio.Llamadas.Should().BeEmpty("la autoridad se comprueba antes de tocar la base");
        transaccion.Ejecutadas.Should().Be(0);
    }

    /// <summary>Gestor CAE u Operador CAE externo con otro Tenant seleccionado, o Soporte TALVEG en Sesión Privilegiada.</summary>
    [Fact]
    public async Task Quien_no_es_Administrador_del_Tenant_actual_no_cambia_nada()
    {
        var (tenant, tenants) = Tenants();
        var parametros = new ParametroSistema(30, 15);

        var resultado = await Manejador(tenant.Id, OtroTenant, tenants, parametros, new UnitOfWorkFalso())
            .Handle(new ActualizarSeguridadAccesoCommand(new(30, 10), new(false, true)), default);

        resultado.Error.Should().Be(AutoridadSeguridadAcceso.SoloAdministradorDelTenant);
        parametros.MinutosInactividadSesion.Should().Be(30);
        parametros.ExigeSegundoFactorTodosLosPerfiles.Should().BeFalse();
    }

    [Fact]
    public async Task Sin_Tenant_actual_no_se_cambia_nada()
    {
        var (_, tenants) = Tenants();
        var parametros = new ParametroSistema(30, 15);

        var resultado = await Manejador(null, OtroTenant, tenants, parametros, new UnitOfWorkFalso())
            .Handle(new ActualizarSeguridadAccesoCommand(new(30, 10), new(false, true)), default);

        resultado.Error.Should().Be(AutoridadSeguridadAcceso.SoloAdministradorDelTenant);
    }

    [Fact]
    public async Task El_Tenant_de_plataforma_no_se_puede_rebajar()
    {
        var (tenant, tenants) = Tenants(plataforma: true);
        var parametros = new ParametroSistema(30, 15);

        var resultado = await Manejador(tenant.Id, tenant.Id, tenants, parametros, new UnitOfWorkFalso())
            .Handle(new ActualizarSeguridadAccesoCommand(new(30, 10), null), default);

        resultado.Error.Should().Be(AutoridadSeguridadAcceso.SoloAdministradorDelTenant);
        parametros.MinutosInactividadSesion.Should().Be(30);
    }

    [Theory]
    [InlineData(4, true)]
    [InlineData(5, false)]
    [InlineData(30, false)]
    [InlineData(31, true)]
    [InlineData(480, true)]
    public void El_validador_acota_los_minutos(int minutos, bool conError)
    {
        var resultado = new ActualizarSeguridadAccesoCommandValidator()
            .TestValidate(new ActualizarSeguridadAccesoCommand(new(30, minutos), null));

        resultado.IsValid.Should().Be(!conError);
        if (conError)
            resultado.Errors.Should().ContainSingle(e => e.ErrorMessage == "Introduce un valor entre 5 y 30 minutos.");
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    public async Task La_consulta_dice_si_se_puede_editar(bool esAdministrador, bool plataforma, bool puedeEditar)
    {
        var (tenant, tenants) = Tenants(plataforma);
        var parametros = new ParametroSistema(30, 15);
        parametros.ActualizarSeguridadAcceso(20, true);

        var ajuste = await new ObtenerSeguridadAccesoQueryHandler(
                new ConfiguracionFalsa(parametros), new TenantActualFijo(tenant.Id), new CurrentUserServiceFalso(Usuario),
                new AdministradorFalso(esAdministrador ? tenant.Id : OtroTenant), tenants)
            .Handle(new ObtenerSeguridadAccesoQuery(), default);

        ajuste.Should().Be(new SeguridadAccesoDto(20, true, puedeEditar));
    }

    /// <summary>Una fila guardada con un máximo anterior: la pantalla enseña el plazo que rige, no el guardado.</summary>
    [Fact]
    public async Task La_consulta_da_el_plazo_que_rige_si_el_guardado_supera_el_maximo()
    {
        var (tenant, tenants) = Tenants();
        var parametros = new ParametroSistema(30, 15);
        typeof(ParametroSistema).GetProperty(nameof(ParametroSistema.MinutosInactividadSesion))!.SetValue(parametros, 480);

        var ajuste = await new ObtenerSeguridadAccesoQueryHandler(
                new ConfiguracionFalsa(parametros), new TenantActualFijo(tenant.Id), new CurrentUserServiceFalso(Usuario),
                new AdministradorFalso(tenant.Id), tenants)
            .Handle(new ObtenerSeguridadAccesoQuery(), default);

        ajuste.MinutosInactividadSesion.Should().Be(30);
        parametros.MinutosInactividadSesion.Should().Be(480, "leer no cambia lo guardado");
    }

    private static (Tenant Tenant, TenantsQueryContextFalso Contexto) Tenants(bool plataforma = false)
    {
        var tenant = new Tenant("Tenant de prueba");
        if (plataforma) tenant.MarcarComoPlataforma();
        var contexto = new TenantsQueryContextFalso();
        contexto.ListaTenants.Add(tenant);
        return (tenant, contexto);
    }

    private static ActualizarSeguridadAccesoCommandHandler Manejador(
        Guid? tenantActual, Guid administradorDe, TenantsQueryContextFalso tenants, ParametroSistema parametros, UnitOfWorkFalso unidad) =>
        Manejador(tenantActual, administradorDe, tenants, new RepositorioFalso(parametros), unidad, new TransaccionDeComandoFalsa());

    private static ActualizarSeguridadAccesoCommandHandler Manejador(
        Guid? tenantActual, Guid administradorDe, TenantsQueryContextFalso tenants, RepositorioFalso repositorio,
        UnitOfWorkFalso unidad, TransaccionDeComandoFalsa transaccion) =>
        new(new TenantActualFijo(tenantActual), new CurrentUserServiceFalso(Usuario), new AdministradorFalso(administradorDe),
            tenants, repositorio, unidad, transaccion);

    private sealed class AdministradorFalso(Guid tenantDelAdministrador) : IAdministradorDelTenantPropietario
    {
        public Task<bool> EsAdministradorEnBaseAsync(Guid usuarioId, Guid tenantId, CancellationToken cancellationToken = default) =>
            Task.FromResult(tenantDelAdministrador == tenantId);
    }

    private sealed class TenantActualFijo(Guid? tenantId) : ITenantActual
    {
        public Guid? TenantId => tenantId;
    }

    private sealed class RepositorioFalso(ParametroSistema parametros, bool conFila = true) : IParametroSistemaRepository
    {
        public List<string> Llamadas { get; } = [];

        public Task<ParametroSistema> ObtenerAsync(CancellationToken cancellationToken = default)
        {
            Llamadas.Add("Obtener");
            return Task.FromResult(parametros);
        }

        public Task<bool> SubirGeneracionPoliticaExtensionSiAcortaAsync(int? minutosInactividadSesion, CancellationToken cancellationToken = default)
        {
            Llamadas.Add($"Subir({minutosInactividadSesion})");
            return Task.FromResult(conFila);
        }

        public void Agregar(ParametroSistema parametro) { }
    }

    private sealed class ConfiguracionFalsa(ParametroSistema parametros) : IConfiguracionQueryContext
    {
        public IQueryable<ParametroSistema> ParametrosSistema =>
            new CaeManager.Application.Tests.Integraciones.TestAsyncQueryable<ParametroSistema>(new[] { parametros }.AsQueryable());
        public IQueryable<PreferenciaDashboardUsuario> PreferenciasDashboardUsuario => throw new NotSupportedException();
        public IQueryable<FiltroGuardado> FiltrosGuardados => throw new NotSupportedException();
        public IQueryable<OrdenCajasFicha> OrdenesCajasFicha => throw new NotSupportedException();
        public IQueryable<EstadoAutomatizacion> EstadosAutomatizacion => throw new NotSupportedException();
    }
}
