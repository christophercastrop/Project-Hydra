using CaeManager.Application.Common;
using CaeManager.Application.Configuracion;
using CaeManager.Application.Configuracion.Commands.FijarPlazoRetencionDocumentos;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Retencion.Queries;
using CaeManager.Application.Tenants;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Comercial;
using CaeManager.Application.TiposDocumento.Commands.FijarPlazoRetencionTipoDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Plataforma;
using CaeManager.Domain.Tenants;
using FluentAssertions;
using FluentValidation.TestHelper;
using Xunit;

namespace CaeManager.Application.Tests.Configuracion;

/// <summary>
/// Quién fija el plazo de conservación de los Documentos (decisión del 2026-11-18): solo el Administrador del Tenant
/// propietario actual, leído en la base, y nunca dentro de una Sesión Privilegiada. Un Gestor CAE de un Operador CAE
/// externo que opera el Tenant beneficiario no es Administrador de ese Tenant, y un Tenant no ve ni cambia el plazo de
/// otro. La auditoría con Actor real la pone el interceptor genérico de auditoría (probado en integración, en
/// <c>AuditoriaConIdentidadDualTests</c>).
/// </summary>
public class PlazoRetencionDocumentosCommandsTests
{
    private static readonly Guid Usuario = Guid.NewGuid();
    private static readonly Guid TenantOperadorCaeExterno = Guid.NewGuid();

    // ── Plazo del Tenant propietario ──

    [Fact]
    public async Task El_Administrador_del_Tenant_propietario_fija_su_plazo()
    {
        var (tenant, tenants) = Tenants();
        var parametros = Parametros(tenant.Id);
        var unidad = new UnitOfWorkFalso();

        var resultado = await ManejadorTenant(tenant.Id, administradorDe: tenant.Id, tenants, parametros, unidad)
            .Handle(new FijarPlazoRetencionDocumentosCommand(2, 5, tenant.Id), default);

        resultado.EsExitoso.Should().BeTrue();
        parametros.AniosRetencionDocumentos.Should().Be(2);
        unidad.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task Un_Gestor_CAE_de_un_Operador_CAE_externo_no_fija_el_plazo_del_Tenant_beneficiario()
    {
        var (tenant, tenants) = Tenants();
        var parametros = Parametros(tenant.Id);
        var unidad = new UnitOfWorkFalso();

        // Administrador en su propio Tenant (el del Operador CAE externo), no en el Tenant beneficiario que opera.
        var resultado = await ManejadorTenant(tenant.Id, administradorDe: TenantOperadorCaeExterno, tenants, parametros, unidad)
            .Handle(new FijarPlazoRetencionDocumentosCommand(1, 5, tenant.Id), default);

        resultado.Error.Should().Be(AutoridadPlazoRetencionDocumentos.SoloAdministradorDelTenant);
        parametros.AniosRetencionDocumentos.Should().Be(5);
        unidad.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task En_Sesion_Privilegiada_no_se_fija_el_plazo_aunque_se_sea_Administrador_en_base()
    {
        var (tenant, tenants) = Tenants();
        var parametros = Parametros(tenant.Id);
        var unidad = new UnitOfWorkFalso();

        var resultado = await ManejadorTenant(tenant.Id, administradorDe: tenant.Id, tenants, parametros, unidad, SesionActiva())
            .Handle(new FijarPlazoRetencionDocumentosCommand(1, 5, tenant.Id), default);

        resultado.Error.Should().Be(AutoridadPlazoRetencionDocumentos.SoloAdministradorDelTenant);
        parametros.AniosRetencionDocumentos.Should().Be(5);
        unidad.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Sin_Tenant_actual_ni_en_el_Tenant_de_plataforma_se_fija_el_plazo()
    {
        var (_, tenants) = Tenants();
        var parametros = Parametros(Guid.NewGuid());

        (await ManejadorTenant(null, Guid.NewGuid(), tenants, parametros, new UnitOfWorkFalso())
                .Handle(new FijarPlazoRetencionDocumentosCommand(1, 5, Guid.NewGuid()), default))
            .Error.Should().Be(AutoridadPlazoRetencionDocumentos.SoloAdministradorDelTenant);

        var (plataforma, tenantsPlataforma) = Tenants(plataforma: true);
        var parametrosPlataforma = Parametros(plataforma.Id);
        (await ManejadorTenant(plataforma.Id, plataforma.Id, tenantsPlataforma, parametrosPlataforma, new UnitOfWorkFalso())
                .Handle(new FijarPlazoRetencionDocumentosCommand(1, 5, plataforma.Id), default))
            .Error.Should().Be(AutoridadPlazoRetencionDocumentos.SoloAdministradorDelTenant);
        parametrosPlataforma.AniosRetencionDocumentos.Should().Be(5);
    }

    [Fact]
    public async Task Un_Tenant_no_cambia_los_parametros_de_otro()
    {
        // Defensa aunque el filtro de Tenant fallara: el repositorio devuelve los parámetros de otro Tenant propietario.
        var (tenant, tenants) = Tenants();
        var ajenos = Parametros(Guid.NewGuid());
        var unidad = new UnitOfWorkFalso();

        var resultado = await ManejadorTenant(tenant.Id, tenant.Id, tenants, ajenos, unidad)
            .Handle(new FijarPlazoRetencionDocumentosCommand(1, 5, tenant.Id), default);

        resultado.EsFallido.Should().BeTrue();
        ajenos.AniosRetencionDocumentos.Should().Be(5);
        unidad.VecesGuardado.Should().Be(0);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(5, true)]
    [InlineData(6, false)]
    public void El_validador_del_Tenant_acota_de_uno_a_cinco(int anios, bool valido)
    {
        new FijarPlazoRetencionDocumentosCommandValidator()
            .TestValidate(new FijarPlazoRetencionDocumentosCommand(anios, 5, Guid.NewGuid())).IsValid.Should().Be(valido);
    }

    // ── Plazo de un tipo de documento ──

    [Fact]
    public async Task El_Administrador_fija_y_quita_el_plazo_de_un_tipo_de_su_Tenant()
    {
        var (tenant, tenants) = Tenants();
        var tipo = TipoDe(tenant.Id);
        var unidad = new UnitOfWorkFalso();

        (await ManejadorTipo(tenant.Id, tenant.Id, tenants, tipo, unidad)
                .Handle(new FijarPlazoRetencionTipoDocumentoCommand(tipo.Id, 3, null, 5, tenant.Id), default))
            .EsExitoso.Should().BeTrue();
        tipo.AniosRetencionDocumentos.Should().Be(3);

        (await ManejadorTipo(tenant.Id, tenant.Id, tenants, tipo, unidad)
                .Handle(new FijarPlazoRetencionTipoDocumentoCommand(tipo.Id, null, 3, 5, tenant.Id), default))
            .EsExitoso.Should().BeTrue();
        tipo.AniosRetencionDocumentos.Should().BeNull("sin plazo propio vuelve a heredar el del Tenant propietario");
        unidad.VecesGuardado.Should().Be(2);
    }

    [Fact]
    public async Task Un_tipo_de_otro_Tenant_responde_como_inexistente_y_no_cambia()
    {
        var (tenant, tenants) = Tenants();
        var ajeno = TipoDe(Guid.NewGuid());
        var unidad = new UnitOfWorkFalso();

        var resultado = await ManejadorTipo(tenant.Id, tenant.Id, tenants, ajeno, unidad)
            .Handle(new FijarPlazoRetencionTipoDocumentoCommand(ajeno.Id, 1, null, 5, tenant.Id), default);

        resultado.Error.Should().Be(FijarPlazoRetencionTipoDocumentoCommandHandler.NoEncontrado);
        ajeno.AniosRetencionDocumentos.Should().BeNull();
        unidad.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Un_Gestor_CAE_de_un_Operador_CAE_externo_no_fija_el_plazo_de_un_tipo()
    {
        var (tenant, tenants) = Tenants();
        var tipo = TipoDe(tenant.Id);

        var resultado = await ManejadorTipo(tenant.Id, TenantOperadorCaeExterno, tenants, tipo, new UnitOfWorkFalso())
            .Handle(new FijarPlazoRetencionTipoDocumentoCommand(tipo.Id, 1, null, 5, tenant.Id), default);

        resultado.Error.Should().Be(AutoridadPlazoRetencionDocumentos.SoloAdministradorDelTenant);
        tipo.AniosRetencionDocumentos.Should().BeNull();
    }

    [Fact]
    public async Task En_Sesion_Privilegiada_no_se_fija_el_plazo_de_un_tipo()
    {
        var (tenant, tenants) = Tenants();
        var tipo = TipoDe(tenant.Id);

        var resultado = await ManejadorTipo(tenant.Id, tenant.Id, tenants, tipo, new UnitOfWorkFalso(), SesionActiva())
            .Handle(new FijarPlazoRetencionTipoDocumentoCommand(tipo.Id, 1, null, 5, tenant.Id), default);

        resultado.Error.Should().Be(AutoridadPlazoRetencionDocumentos.SoloAdministradorDelTenant);
        tipo.AniosRetencionDocumentos.Should().BeNull();
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(5, true)]
    [InlineData(6, false)]
    [InlineData(null, true)]
    public void El_validador_del_tipo_acota_de_uno_a_cinco_o_nulo(int? anios, bool valido)
    {
        new FijarPlazoRetencionTipoDocumentoCommandValidator()
            .TestValidate(new FijarPlazoRetencionTipoDocumentoCommand(Guid.NewGuid(), anios, null, 5, Guid.NewGuid())).IsValid.Should().Be(valido);
    }

    [Fact]
    public async Task Solo_el_Administrador_propio_ve_la_herencia_y_los_tipos_de_su_organizacion()
    {
        var (tenant, tenants) = Tenants();
        var configuracion = new CaeManager.Application.Tests.Reportes.ConfiguracionQueryContextFalso();
        var tipos = new CaeManager.Application.Tests.TiposDocumento.TiposDocumentoQueryContextFalso();
        var otro = Guid.NewGuid();
        var tipo = TipoDe(tenant.Id);
        tipos.ListaTiposDocumento.AddRange([tipo, TipoDe(otro)]);
        configuracion.ListaParametrosSistema.Add(Parametros(otro));
        Task<PlazosConservacionDto?> Leer(Guid origen, ISesionPrivilegiadaActual? sesion = null) =>
            new LecturaPlazosConservacion(sesion ?? new SesionPrivilegiadaFija(null),
                new TenantActualFijo(tenant.Id), new CurrentUserServiceFalso(Usuario), new AdministradorFalso(origen),
                tenants, configuracion, tipos).LeerAsync(default);

        (await Leer(otro)).Should().BeNull();
        (await Leer(tenant.Id, SesionActiva())).Should().BeNull();
        var inicial = await Leer(tenant.Id);
        inicial!.AniosGenerales.Should().Be(5);
        inicial.Tipos.Should().ContainSingle().Which.Should().Be(new PlazoPorTipoDto(tipo.Id, tipo.Nombre, null));
        var parametros = Parametros(tenant.Id);
        parametros.FijarPlazoRetencionDocumentos(3);
        configuracion.ListaParametrosSistema.Add(parametros);
        tipo.FijarPlazoRetencionDocumentos(2);
        var actual = await Leer(tenant.Id);
        actual!.AniosGenerales.Should().Be(3);
        actual.Tipos.Single().AniosPropios.Should().Be(2);
    }

    [Fact]
    public async Task Consultar_solo_plazos_no_accede_al_historial_de_purga()
    {
        var (tenant, tenants) = Tenants();
        var lectura = new LecturaPlazosConservacion(new SesionPrivilegiadaFija(null),
            new TenantActualFijo(tenant.Id), new CurrentUserServiceFalso(Usuario), new AdministradorFalso(tenant.Id),
            tenants, new CaeManager.Application.Tests.Reportes.ConfiguracionQueryContextFalso(),
            new CaeManager.Application.Tests.TiposDocumento.TiposDocumentoQueryContextFalso());
        var consulta = new ObtenerSolicitudesPurgaQueryHandler(null!, null!, lectura, null!);

        var resultado = await consulta.Handle(new ObtenerSolicitudesPurgaQuery(SoloPlazos: true), default);

        resultado.Plazos.Should().NotBeNull();
        resultado.Solicitudes.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task Al_obtener_el_bloqueo_se_revalidan_el_rol_y_el_Tenant_propietario(bool porTipo, bool cambiaTenant)
    {
        var (tenant, tenants) = Tenants();
        var unidad = new UnitOfWorkFalso();
        // Si cambia la selección, la cuenta conserva el rol en ambos y el repositorio ya refleja la nueva selección.
        var destino = cambiaTenant ? new Tenant("Otra organización") : tenant;
        if (cambiaTenant)
            tenants.ListaTenants.Add(destino);
        var parametros = Parametros(destino.Id);
        var tipo = TipoDe(destino.Id);
        var sesion = new SesionPrivilegiadaFija(null);
        var actual = new SeleccionDuranteBloqueo { TenantId = tenant.Id };
        var usuario = new CurrentUserServiceFalso(Usuario);
        var administrador = new AdministradorFalso(tenant.Id) { SegundoTenant = destino.Id };
        var bloqueo = new BloqueoFalso(5)
        {
            AlBloquear = () =>
            {
                actual.TenantId = destino.Id;
                administrador.Revocado = !cambiaTenant;
            }
        };
        var transaccion = new TransaccionDeComandoFalsa();

        var resultado = porTipo
            ? await new FijarPlazoRetencionTipoDocumentoCommandHandler(sesion, actual, usuario, administrador,
                tenants, new TiposFalsos(tipo), unidad, bloqueo, transaccion)
                .Handle(new FijarPlazoRetencionTipoDocumentoCommand(tipo.Id, 1, null, 5, tenant.Id), default)
            : await new FijarPlazoRetencionDocumentosCommandHandler(sesion, actual, usuario, administrador,
                tenants, new ParametrosFalsos(parametros), unidad, bloqueo, transaccion)
                .Handle(new FijarPlazoRetencionDocumentosCommand(1, 5, tenant.Id), default);

        actual.TenantId.Should().Be(destino.Id);
        administrador.Revocado.Should().Be(!cambiaTenant);
        resultado.Error.Should().Be(AutoridadPlazoRetencionDocumentos.SoloAdministradorDelTenant);
        parametros.AniosRetencionDocumentos.Should().Be(5);
        tipo.AniosRetencionDocumentos.Should().BeNull();
        unidad.VecesGuardado.Should().Be(0);
    }

    [Theory]
    [InlineData(3, 5)]
    [InlineData(5, 3)]
    public async Task Tanto_el_plazo_bloqueado_como_el_recuperado_deben_coincidir_con_el_confirmado(
        int bloqueado, int recuperado)
    {
        var (tenant, tenants) = Tenants();
        var unidad = new UnitOfWorkFalso();
        var parametros = Parametros(tenant.Id);
        parametros.FijarPlazoRetencionDocumentos(recuperado);
        var handler = new FijarPlazoRetencionDocumentosCommandHandler(new SesionPrivilegiadaFija(null),
            new TenantActualFijo(tenant.Id), new CurrentUserServiceFalso(Usuario), new AdministradorFalso(tenant.Id),
            tenants, new ParametrosFalsos(parametros), unidad, new BloqueoFalso(bloqueado), new TransaccionDeComandoFalsa());

        var resultado = await handler.Handle(new FijarPlazoRetencionDocumentosCommand(1, 5, tenant.Id), default);

        resultado.Error.Should().Be(AutoridadPlazoRetencionDocumentos.PlazoModificado);
        parametros.AniosRetencionDocumentos.Should().Be(recuperado);
        unidad.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task La_confirmacion_de_otro_Tenant_propietario_no_cambia_el_plazo_del_tipo()
    {
        var (tenant, tenants) = Tenants();
        var tipo = TipoDe(tenant.Id);
        var unidad = new UnitOfWorkFalso();
        var resultado = await ManejadorTipo(tenant.Id, tenant.Id, tenants, tipo, unidad)
            .Handle(new FijarPlazoRetencionTipoDocumentoCommand(tipo.Id, 1, null, 5, Guid.NewGuid()), default);

        resultado.Error.Should().Be(AutoridadPlazoRetencionDocumentos.SoloAdministradorDelTenant);
        tipo.AniosRetencionDocumentos.Should().BeNull();
        unidad.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task No_sobrescribe_un_plazo_que_ya_no_coincide_con_el_confirmado()
    {
        var (tenant, tenants) = Tenants();
        var unidad = new UnitOfWorkFalso();
        var parametros = Parametros(tenant.Id);
        var tipo = TipoDe(tenant.Id);
        (await ManejadorTenant(tenant.Id, tenant.Id, tenants, parametros, unidad)
            .Handle(new FijarPlazoRetencionDocumentosCommand(1, 3, tenant.Id), default))
            .Error.Should().Be(AutoridadPlazoRetencionDocumentos.PlazoModificado);
        (await ManejadorTipo(tenant.Id, tenant.Id, tenants, tipo, unidad)
            .Handle(new FijarPlazoRetencionTipoDocumentoCommand(tipo.Id, 1, 5, 5, tenant.Id), default))
            .Error.Should().Be(AutoridadPlazoRetencionDocumentos.PlazoModificado);
        parametros.AniosRetencionDocumentos.Should().Be(5);
        tipo.AniosRetencionDocumentos.Should().BeNull();
        unidad.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Al_heredar_rechaza_un_plazo_general_que_cambio_antes_de_obtener_el_bloqueo()
    {
        var (tenant, tenants) = Tenants();
        var tipo = TipoDe(tenant.Id);
        tipo.FijarPlazoRetencionDocumentos(3);
        var unidad = new UnitOfWorkFalso();
        var resultado = await ManejadorTipo(tenant.Id, tenant.Id, tenants, tipo, unidad)
            .Handle(new FijarPlazoRetencionTipoDocumentoCommand(tipo.Id, null, 3, 4, tenant.Id), default);

        resultado.Error.Should().Be(AutoridadPlazoRetencionDocumentos.PlazoModificado);
        tipo.AniosRetencionDocumentos.Should().Be(3);
        unidad.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Una_confirmacion_de_otra_organizacion_no_cambia_el_plazo_aunque_coincidan_los_anios()
    {
        var (tenant, tenants) = Tenants();
        var unidad = new UnitOfWorkFalso();
        var parametros = Parametros(tenant.Id);
        var resultado = await ManejadorTenant(tenant.Id, tenant.Id, tenants, parametros, unidad)
            .Handle(new FijarPlazoRetencionDocumentosCommand(1, 5, Guid.NewGuid()), default);

        resultado.EsFallido.Should().BeTrue();
        unidad.VecesGuardado.Should().Be(0);
        parametros.AniosRetencionDocumentos.Should().Be(5);
    }

    // ── Dobles ──

    private static ISesionPrivilegiadaActual SesionActiva() =>
        new SesionPrivilegiadaFija(new SesionPrivilegiadaActiva(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), default(CapacidadPrivilegio), null));

    private static (Tenant Tenant, TenantsQueryContextFalso Contexto) Tenants(bool plataforma = false)
    {
        var tenant = new Tenant("Tenant propietario de prueba");
        if (plataforma) tenant.MarcarComoPlataforma();
        var contexto = new TenantsQueryContextFalso();
        contexto.ListaTenants.Add(tenant);
        return (tenant, contexto);
    }

    private static ParametroSistema Parametros(Guid tenantId) => ConTenant(new ParametroSistema(30, 15), tenantId);

    private static TipoDocumento TipoDe(Guid tenantId) =>
        ConTenant(new TipoDocumento("Seguro de responsabilidad civil", 12, true, 1, AmbitoAplicacion.Empresa), tenantId);

    private static T ConTenant<T>(T entidad, Guid tenantId) where T : EntidadConTenant
    {
        typeof(EntidadConTenant).GetProperty(nameof(EntidadConTenant.TenantId))!.SetValue(entidad, tenantId);
        return entidad;
    }

    private static FijarPlazoRetencionDocumentosCommandHandler ManejadorTenant(
        Guid? tenantActual, Guid administradorDe, TenantsQueryContextFalso tenants, ParametroSistema parametros,
        UnitOfWorkFalso unidad, ISesionPrivilegiadaActual? sesion = null) =>
        new(sesion ?? new SesionPrivilegiadaFija(null), new TenantActualFijo(tenantActual), new CurrentUserServiceFalso(Usuario),
            new AdministradorFalso(administradorDe), tenants, new ParametrosFalsos(parametros), unidad,
            new BloqueoFalso(parametros.AniosRetencionDocumentos), new TransaccionDeComandoFalsa());

    private static FijarPlazoRetencionTipoDocumentoCommandHandler ManejadorTipo(
        Guid? tenantActual, Guid administradorDe, TenantsQueryContextFalso tenants, TipoDocumento tipo,
        UnitOfWorkFalso unidad, ISesionPrivilegiadaActual? sesion = null) =>
        new(sesion ?? new SesionPrivilegiadaFija(null), new TenantActualFijo(tenantActual), new CurrentUserServiceFalso(Usuario),
            new AdministradorFalso(administradorDe), tenants, new TiposFalsos(tipo), unidad,
            new BloqueoFalso(5), new TransaccionDeComandoFalsa());

    private sealed class BloqueoFalso(int general) : IBloqueoPlazosConservacion
    {
        public Action? AlBloquear { get; init; }
        public Task<int?> BloquearYLeerGeneralAsync(Guid tenantId, CancellationToken cancellationToken)
        {
            AlBloquear?.Invoke();
            return Task.FromResult<int?>(general);
        }
    }

    private sealed class SesionPrivilegiadaFija(SesionPrivilegiadaActiva? sesion) : ISesionPrivilegiadaActual
    {
        public Task<SesionPrivilegiadaActiva?> ObtenerAsync(CancellationToken cancellationToken = default) => Task.FromResult(sesion);
        public Task<SesionPrivilegiadaActiva?> RevalidarAsync(CancellationToken cancellationToken = default) => Task.FromResult(sesion);
    }

    private sealed class SeleccionDuranteBloqueo : ITenantActual
    {
        public Guid? TenantId { get; set; }
    }

    private sealed class AdministradorFalso(Guid tenantDelAdministrador) : IAdministradorDelTenantPropietario
    {
        public bool Revocado { get; set; }
        public Guid? SegundoTenant { get; init; }
        public Task<bool> EsAdministradorEnBaseAsync(Guid usuarioId, Guid tenantId, CancellationToken cancellationToken = default) =>
            Task.FromResult(!Revocado && (tenantDelAdministrador == tenantId || SegundoTenant == tenantId));
    }

    private sealed class TenantActualFijo(Guid? tenantId) : ITenantActual
    {
        public Guid? TenantId => tenantId;
    }

    private sealed class ParametrosFalsos(ParametroSistema parametros) : IParametroSistemaRepository
    {
        public Task<ParametroSistema> ObtenerAsync(CancellationToken cancellationToken = default) => Task.FromResult(parametros);
        public Task<bool> SubirGeneracionPoliticaExtensionSiAcortaAsync(int? minutosInactividadSesion, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public void Agregar(ParametroSistema parametro) { }
    }

    private sealed class TiposFalsos(TipoDocumento tipo) : ITipoDocumentoRepository
    {
        public Task<TipoDocumento?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult<TipoDocumento?>(id == tipo.Id ? tipo : null);
        public Task<TipoDocumento?> ObtenerPorIdActualizadoAsync(Guid id, CancellationToken cancellationToken = default) =>
            ObtenerPorIdAsync(id, cancellationToken);
        public Task<bool> ExisteConNombreAsync(string nombre, Guid? excluirId = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(false);
        public void Agregar(TipoDocumento tipoDocumento) { }
    }
}
