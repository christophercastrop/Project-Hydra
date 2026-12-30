using CaeManager.Application.Comercial.LineaOutbound;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.CentrosPropios;
using CaeManager.Application.Tests.Centros;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Application.Tests.Configuracion;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Empresas;
using CaeManager.Application.Tests.Inbound.ContratosAcceso;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using FluentAssertions;
using FluentValidation.TestHelper;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.CentrosPropios;

/// <summary>El alta de un Centro de Trabajo de la propia organización (issue 748) y la lectura que la ofrece.</summary>
public class CentrosPropiosTests
{
    private readonly Guid _tenant = Guid.NewGuid();
    private readonly EmpresasQueryContextFalso _empresas = new();
    private readonly CentrosQueryContextFalso _centros = new();
    private readonly CentroRepositorioFalso _repositorio = new();
    private readonly UnitOfWorkFalso _unidad = new();
    private readonly LimitesDePrueba.CandadoEnMemoria _candado;
    private Action? _alTomarElCandado;
    private readonly Empresa _propia;
    private readonly Empresa _cliente;

    public CentrosPropiosTests()
    {
        _propia = TenantDeEntidad.Fijar(new Empresa("Bodegas del Ebro S.L.", "B10380202"), _tenant);
        _cliente = TenantDeEntidad.Fijar(Empresa.CrearComoCliente("Conservas Jalón S.A.", "B10380186", false, null, null), _tenant);
        var deOtroTenant = TenantDeEntidad.Fijar(new Empresa("Talleres Moncayo S.L.", "B10380194"), Guid.NewGuid());
        _empresas.ListaEmpresas.AddRange([deOtroTenant, _cliente, _propia]);
        _candado = new() { AlTomarlo = () => _alTomarElCandado?.Invoke() };
        _unidad.AlGuardar = () => _candado.Dentro.Should().BeTrue("se guarda con el candado tomado");
    }

    private static readonly CrearCentroPropioCommand Alta = new(" Nave norte ", " N-1 ", " ", null);

    private Task<Result<Guid>> CrearAsync(
        IAlcanceDatosService? alcance = null, string rol = "Administrador", bool sinTenant = false, bool soloInbound = true,
        PapelActivo papel = PapelActivo.TenantDeOrigen, CrearCentroPropioCommand? alta = null) =>
        new CrearCentroPropioCommandHandler(new AutorizacionInbound(new Usuario(rol, _tenant, papel)), _empresas,
            new TenantActualFijo(sinTenant ? null : _tenant), alcance ?? new AlcanceDatosServiceFalso(),
            new SoloInbound(_tenant, soloInbound), LimitesDePrueba.Sobre(_empresas, new(), _tenant, _candado), _repositorio, _unidad,
            alcance as IInvalidadorAlcance ?? new AlcanceMemoizadoRevocableFalso(new AlcanceDatosServiceFalso()))
            .Handle(alta ?? Alta, CancellationToken.None);

    private Task<CentrosPropiosDto> LeerAsync(IAlcanceDatosService? alcance = null, string rol = "Administrador", bool soloInbound = true) =>
        new ObtenerCentrosPropiosQueryHandler(new AutorizacionInbound(new Usuario(rol, _tenant)), _centros, _empresas,
            new TenantActualFijo(_tenant), alcance ?? new AlcanceDatosServiceFalso(), new SoloInbound(_tenant, soloInbound))
            .Handle(new ObtenerCentrosPropiosQuery(), CancellationToken.None);

    [Fact]
    public async Task El_titular_y_la_Empresa_del_Centro_son_la_Empresa_propia_del_Tenant()
    {
        var resultado = await CrearAsync();

        resultado.EsExitoso.Should().BeTrue();
        var centro = _repositorio.Centros.Should().ContainSingle().Subject;
        centro.ViaAlta.Should().Be(ViaAltaCentro.PropioInbound);
        (centro.Id, centro.ClienteId, centro.EmpresaId).Should().Be((resultado.Valor, _propia.Id, _propia.Id));
        (centro.Nombre, centro.CodigoCentro, centro.Direccion, centro.Contacto).Should().Be(("Nave norte", "N-1", null, null));
        _unidad.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task No_crea_otro_Centro_con_el_mismo_nombre_pero_el_de_un_Cliente_empresarial_no_estorba()
    {
        _repositorio.Centros.Add(new Centro(_cliente.Id, _propia.Id, "Nave norte"));
        (await CrearAsync()).EsExitoso.Should().BeTrue();

        (await CrearAsync()).Error.Should().Be(CentroPropioErrores.NombreDuplicado);
        _repositorio.Centros.Should().HaveCount(2);
    }

    [Fact]
    public async Task Sin_una_unica_Empresa_propia_activa_no_elige_por_la_persona()
    {
        var segunda = TenantDeEntidad.Fijar(new Empresa("Bodegas del Ebro Dos S.L.", "B10380228"), _tenant);
        _empresas.ListaEmpresas.Add(segunda);
        (await CrearAsync()).Error.Should().Be(CentroPropioErrores.SinEmpresaPropia);
        (await LeerAsync()).PuedeCrear.Should().BeFalse();

        segunda.MarcarComoEliminado(Guid.NewGuid());
        (await CrearAsync()).EsExitoso.Should().BeTrue("la de la Papelera no cuenta");

        _propia.MarcarComoEliminado(Guid.NewGuid());
        (await CrearAsync()).Error.Should().Be(CentroPropioErrores.SinEmpresaPropia);
    }

    [Fact]
    public async Task Sin_Tenant_activo_falla_cerrado()
    {
        (await CrearAsync(sinTenant: true)).Error.Should().Be(CentroPropioErrores.SinEmpresaPropia);
        _repositorio.Centros.Should().BeEmpty();
    }

    [Theory]
    [InlineData("Consulta")]
    [InlineData("ControlAcceso")]
    [InlineData("Cliente")]
    public async Task Un_rol_sin_gestion_no_crea_ni_se_le_ofrece(string rol)
    {
        _centros.ListaCentros.Add(new Centro(_propia.Id, _propia.Id, "Nave sur"));

        (await CrearAsync(rol: rol)).Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        (await LeerAsync(rol: rol)).Should().BeEquivalentTo(CentrosPropiosDto.Ninguno);
        _repositorio.Centros.Should().BeEmpty();
    }

    /// <summary>
    /// Quien gestiona Inbound en este Tenant propietario por encargo, con papel Inbound y sin recorte de cartera, también crea.
    /// Con cualquier otro papel, no.
    /// </summary>
    [Theory]
    [InlineData(PapelActivo.Inbound, true)]
    [InlineData(PapelActivo.Outbound, false)]
    [InlineData(PapelActivo.SinPapel, false)]
    [InlineData(PapelActivo.OperacionQueYaNoAutoriza, false)]
    public async Task Un_Operador_CAE_externo_solo_crea_con_papel_Inbound(PapelActivo papel, bool crea)
    {
        (await CrearAsync(rol: "DireccionCae", papel: papel)).EsExitoso.Should().Be(crea);
        _repositorio.Centros.Should().HaveCount(crea ? 1 : 0);
    }

    [Fact]
    public async Task Una_cartera_revocada_mientras_se_espera_el_candado_no_crea_el_Centro()
    {
        var alcance = new AlcanceMemoizadoRevocableFalso(new AlcanceDatosServiceFalso());
        await alcance.ObtenerClienteIdsVisiblesAsync(); // lo que el circuito ya tenía memorizado
        _alTomarElCandado = alcance.Revocar;

        (await CrearAsync(alcance)).Error.Should().Be(CentroPropioErrores.SinEmpresaPropia);
        _repositorio.Centros.Should().BeEmpty();
    }

    [Theory]
    [InlineData("GestorCae", false)]
    [InlineData("CoordinadorCae", false)]
    [InlineData("GestorCae", true)]
    [InlineData("CoordinadorCae", true)]
    public async Task Con_una_Asignacion_de_Cartera_no_se_crea_ni_se_ofrece_aunque_incluya_la_Empresa_propia(string rol, bool incluyeLaPropia)
    {
        var propio = new Centro(_propia.Id, _propia.Id, "Nave sur");
        _centros.ListaCentros.Add(propio);
        var cartera = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, centroIdsVisibles: [propio.Id],
            clienteIdsVisibles: incluyeLaPropia ? [_cliente.Id, _propia.Id] : [_cliente.Id]);

        (await CrearAsync(cartera, rol)).Error.Should().Be(CentroPropioErrores.SinEmpresaPropia);
        (await LeerAsync(cartera, rol)).Should().BeEquivalentTo(CentrosPropiosDto.Ninguno);
        _repositorio.Centros.Should().BeEmpty();
    }

    [Fact]
    public async Task La_lectura_trae_solo_los_Centros_propios_activos_y_dice_si_se_puede_crear()
    {
        var propio = new Centro(_propia.Id, _propia.Id, "Nave sur");
        var deBaja = new Centro(_propia.Id, _propia.Id, "Nave cerrada");
        deBaja.MarcarComoEliminado(Guid.NewGuid());
        _centros.ListaCentros.AddRange([propio, deBaja, new Centro(_cliente.Id, _propia.Id, "Planta del Cliente empresarial")]);

        var lectura = await LeerAsync();
        lectura.PuedeCrear.Should().BeTrue();
        lectura.Centros.Should().Equal(new CentroPropioDto(propio.Id, "Nave sur"));
        (await LeerAsync(soloInbound: false)).PuedeCrear.Should().BeFalse("el alta se rechazaría");
    }

    /// <summary>
    /// La base puede traer dos Centros propios con el mismo nombre, de antes de que todas las escrituras de Centros lo comprobaran
    /// bajo el candado (issue 770). El alta lo rechaza con su motivo y los demás nombres siguen libres.
    /// </summary>
    [Fact]
    public async Task Con_nombres_ya_repetidos_por_otra_via_el_alta_rechaza_ese_nombre_y_admite_los_demas()
    {
        var repetidos = new[] { new Centro(_propia.Id, _propia.Id, " NAVE norte "), new Centro(_propia.Id, _propia.Id, "Nave norte") };
        _repositorio.Centros.AddRange(repetidos);
        _centros.ListaCentros.AddRange(repetidos);

        (await CrearAsync()).Error.Should().Be(CentroPropioErrores.NombreDuplicado);
        (await LeerAsync()).Centros.Should().HaveCount(2);
        (await CrearAsync(alta: Alta with { Nombre = "Nave este" })).EsExitoso.Should().BeTrue();

        repetidos[0].MarcarComoEliminado(Guid.NewGuid());
        repetidos[1].MarcarComoEliminado(Guid.NewGuid());
        (await CrearAsync()).EsExitoso.Should().BeTrue("los de la Papelera no ocupan el nombre");
    }

    [Fact]
    public async Task Una_organizacion_con_los_dos_productos_no_crea_un_Centro_propio()
    {
        (await CrearAsync(soloInbound: false)).Error.Should().Be(CentroPropioErrores.NoDisponible);
        _repositorio.Centros.Should().BeEmpty();
        _candado.Ejecuciones.Should().Be(0);
    }

    [Fact]
    public async Task El_nombre_que_otra_alta_confirma_mientras_se_espera_el_candado_se_detecta()
    {
        _alTomarElCandado = () => _repositorio.Centros.Add(new Centro(_propia.Id, _propia.Id, "Nave norte"));

        (await CrearAsync()).Error.Should().Be(CentroPropioErrores.NombreDuplicado);
        _repositorio.Centros.Should().ContainSingle();
    }

    [Fact]
    public void Los_campos_respetan_los_limites_del_Centro()
    {
        var validador = new CrearCentroPropioCommandValidator();
        validador.TestValidate(Alta).ShouldNotHaveAnyValidationErrors();
        validador.TestValidate(Alta with { Nombre = "  " }).ShouldHaveValidationErrorFor(c => c.Nombre);
        validador.TestValidate(Alta with { CodigoCentro = new string('x', Centro.LongitudMaximaCodigo + 1) })
            .ShouldHaveValidationErrorFor(c => c.CodigoCentro);
    }

    private sealed class SoloInbound(Guid tenant, bool respuesta) : ITenantSoloInbound
    {
        public Task<bool> EsSoloInboundAsync(Guid tenantId, CancellationToken cancellationToken = default) =>
            Task.FromResult(respuesta && tenantId == tenant);
    }

    private sealed class Usuario(string rol, Guid tenantOrigenId, PapelActivo papel = PapelActivo.TenantDeOrigen)
        : CurrentUserServiceFalso(Guid.NewGuid(), rol, tenantOrigenId), ICurrentUserService
    {
        public Task<PapelActivo> ObtenerPapelActivoAsync() => Task.FromResult(papel);
    }
}