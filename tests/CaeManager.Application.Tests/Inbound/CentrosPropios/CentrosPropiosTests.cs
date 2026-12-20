using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.CentrosPropios;
using CaeManager.Application.Tests.Centros;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Configuracion;
using CaeManager.Application.Tests.Documentos;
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
    private readonly Empresa _propia;
    private readonly Empresa _cliente;

    public CentrosPropiosTests()
    {
        _propia = TenantDeEntidad.Fijar(new Empresa("Bodegas del Ebro S.L.", "B10380202"), _tenant);
        _cliente = TenantDeEntidad.Fijar(Empresa.CrearComoCliente("Conservas Jalón S.A.", "B10380186", false, null, null), _tenant);
        var deOtroTenant = TenantDeEntidad.Fijar(new Empresa("Talleres Moncayo S.L.", "B10380194"), Guid.NewGuid());
        _empresas.ListaEmpresas.AddRange([deOtroTenant, _cliente, _propia]);
    }

    private static readonly CrearCentroPropioCommand Alta = new(" Nave norte ", " N-1 ", " ", null);

    private Task<Result<Guid>> CrearAsync(IAlcanceDatosService? alcance = null, string rol = "Administrador", bool sinTenant = false) =>
        new CrearCentroPropioCommandHandler(new AutorizacionInbound(new Usuario(rol, _tenant)), _empresas,
            new TenantActualFijo(sinTenant ? null : _tenant), alcance ?? new AlcanceDatosServiceFalso(), _repositorio, _unidad)
            .Handle(Alta, CancellationToken.None);

    private Task<CentrosPropiosDto> LeerAsync(IAlcanceDatosService? alcance = null, string rol = "Administrador", bool conLinea = true) =>
        new ObtenerCentrosPropiosQueryHandler(new AutorizacionInbound(new Usuario(rol, _tenant)), _centros, _empresas,
            new TenantActualFijo(_tenant), alcance ?? new AlcanceDatosServiceFalso(), new MediatorFalso { Respuesta = conLinea })
            .Handle(new ObtenerCentrosPropiosQuery(), CancellationToken.None);

    [Fact]
    public async Task El_titular_y_la_Empresa_del_Centro_son_la_Empresa_propia_del_Tenant()
    {
        var resultado = await CrearAsync();

        resultado.EsExitoso.Should().BeTrue();
        var centro = _repositorio.Centros.Should().ContainSingle().Subject;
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

    [Fact]
    public async Task Una_cartera_que_no_incluye_la_Empresa_propia_no_crea_un_Centro_que_no_podria_elegir()
    {
        _centros.ListaCentros.Add(new Centro(_propia.Id, _propia.Id, "Nave sur"));
        var cartera = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [_cliente.Id]);

        (await CrearAsync(cartera, rol: "GestorCae")).Error.Should().Be(CentroPropioErrores.SinEmpresaPropia);
        (await LeerAsync(cartera, rol: "GestorCae")).Should().BeEquivalentTo(CentrosPropiosDto.Ninguno);
    }

    [Fact]
    public async Task La_lectura_trae_solo_los_Centros_propios_activos_y_dice_si_se_puede_crear()
    {
        var propio = new Centro(_propia.Id, _propia.Id, "Nave sur");
        var deBaja = new Centro(_propia.Id, _propia.Id, "Nave cerrada");
        deBaja.MarcarComoEliminado(Guid.NewGuid());
        _centros.ListaCentros.AddRange([propio, deBaja, new Centro(_cliente.Id, _propia.Id, "Planta del Cliente empresarial")]);

        var conLinea = await LeerAsync();
        conLinea.PuedeCrear.Should().BeTrue();
        conLinea.Centros.Should().Equal(new CentroPropioDto(propio.Id, "Nave sur"));
        (await LeerAsync(conLinea: false)).PuedeCrear.Should().BeFalse("sin la línea vigente el alta se rechazaría");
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

    private sealed class Usuario(string rol, Guid tenantOrigenId)
        : CurrentUserServiceFalso(Guid.NewGuid(), rol, tenantOrigenId), ICurrentUserService
    {
        public Task<PapelActivo> ObtenerPapelActivoAsync() => Task.FromResult(PapelActivo.TenantDeOrigen);
    }
}