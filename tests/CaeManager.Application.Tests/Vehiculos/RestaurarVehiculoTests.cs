using CaeManager.Application.Common;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Empresas;
using CaeManager.Application.Tests.Inbound.ContratosAcceso;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Application.Vehiculos;
using CaeManager.Application.Vehiculos.Commands.CrearVehiculo;
using CaeManager.Application.Vehiculos.Commands.RestaurarVehiculo;
using CaeManager.Application.Vehiculos.Queries.ObtenerVehiculoRestaurable;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Vehiculos;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Vehiculos;

/// <summary>
/// Un Vehículo eliminado que vuelve: a quién se le ofrece restaurarlo, con qué Empresa, y que ni la restauración ni el alta
/// dejan un Vehículo activo de una Empresa dada de baja. La carrera con PostgreSQL se prueba en
/// <c>BajaDeEmpresaConVehiculosTests</c> (integración).
/// </summary>
public class RestaurarVehiculoTests
{
    private const string Matricula = "1234ABC";

    private readonly Guid _tenant = Guid.NewGuid();
    private readonly Empresa _empresa = new("Montajes Getafe S.L.", null);
    private readonly EmpresasQueryContextFalso _empresas = new();
    private readonly VehiculoRepositorioFalso _vehiculos = new();
    private readonly UnitOfWorkFalso _unidad = new();
    private readonly LimitesDePrueba.CandadoEnMemoria _candado;
    private readonly Vehiculo _eliminado;
    private Action? _alTomarElCandado;

    public RestaurarVehiculoTests()
    {
        _empresas.ListaEmpresas.Add(_empresa);
        _eliminado = TenantDeEntidad.Fijar(Vehiculo.DeEmpresa(_empresa.Id, "Camión", "Atego", Matricula), _tenant);
        _eliminado.MarcarComoEliminado(Guid.NewGuid());
        _vehiculos.Agregar(_eliminado);
        _candado = new() { AlTomarlo = () => _alTomarElCandado?.Invoke() };
    }

    // ---- Restaurar

    [Fact]
    public async Task Con_su_Empresa_activa_vuelve_con_ella_y_se_guarda_con_el_candado_tomado()
    {
        _unidad.AlGuardar = () => _candado.Dentro.Should().BeTrue("se guarda con el candado tomado");

        (await RestaurarAsync()).EsExitoso.Should().BeTrue();

        (_eliminado.EstaEliminado, _eliminado.EmpresaId).Should().Be((false, _empresa.Id));
        _unidad.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task Si_su_Empresa_se_da_de_baja_mientras_espera_el_candado_no_vuelve()
    {
        _alTomarElCandado = () => _empresas.ListaEmpresas.Clear();

        (await RestaurarAsync()).Error.Codigo.Should().Be("Vehiculo.EmpresaEliminada");

        _eliminado.EstaEliminado.Should().BeTrue();
        _unidad.VecesGuardado.Should().Be(0);
    }

    /// <summary>Quien no lo alcanza lee lo mismo que con un id inexistente: el motivo de la Empresa no puede delatarlo.</summary>
    [Fact]
    public async Task Fuera_del_alcance_no_se_dice_que_su_Empresa_esta_eliminada()
    {
        _empresas.ListaEmpresas.Clear();

        (await RestaurarAsync(new AlcanceDatosServiceFalso(tieneAccesoTotal: false, empresaIdsVisibles: []))).Error.Codigo
            .Should().Be("Vehiculo.NoEncontrado");
    }

    [Fact]
    public async Task El_de_otro_Tenant_propietario_no_se_restaura()
    {
        (await RestaurarAsync(tenant: Guid.NewGuid())).Error.Codigo.Should().Be("Vehiculo.NoEncontrado");

        _eliminado.EstaEliminado.Should().BeTrue();
    }

    [Fact]
    public async Task Un_alcance_revocado_mientras_se_espera_el_candado_no_restaura()
    {
        var alcance = new AlcanceMemoizadoRevocableFalso(new AlcanceDatosServiceFalso());
        await alcance.ObtenerEmpresaIdsVisiblesAsync();
        _alTomarElCandado = alcance.Revocar;

        (await RestaurarAsync(alcance)).Error.Codigo.Should().Be("Vehiculo.NoEncontrado");
    }

    // ---- Alta

    [Fact]
    public async Task Si_la_Empresa_se_da_de_baja_mientras_el_alta_espera_el_candado_no_se_crea_el_Vehiculo()
    {
        _alTomarElCandado = () => _empresas.ListaEmpresas.Clear();

        (await CrearAsync(new AlcanceDatosServiceFalso())).Error.Codigo.Should().Be("Vehiculo.EmpresaNoEncontrada");

        _vehiculos.Vehiculos.Should().Equal(_eliminado);
    }

    [Fact]
    public async Task Un_alcance_revocado_mientras_se_espera_el_candado_no_crea_el_Vehiculo()
    {
        var alcance = new AlcanceMemoizadoRevocableFalso(new AlcanceDatosServiceFalso());
        await alcance.ObtenerEmpresaIdsParaGestionAsync();
        _alTomarElCandado = alcance.Revocar;

        (await CrearAsync(alcance)).Error.Codigo.Should().Be("Vehiculo.EmpresaNoEncontrada");

        _vehiculos.Vehiculos.Should().Equal(_eliminado);
    }

    // ---- Oferta de restaurar

    [Theory]
    [InlineData("Administrador")]
    [InlineData("DireccionCae")]
    [InlineData("CoordinadorCae")]
    [InlineData("GestorCae")]
    public async Task Se_ofrece_a_quien_puede_restaurarlo_con_la_Empresa_que_tenia(string rol)
    {
        (await OfertaAsync(rol, Acotado(_empresa.Id), " 1234abc "))
            .Should().Be(new VehiculoRestaurableDto(_eliminado.Id, _empresa.Id, "Camión", "Atego", "Montajes Getafe S.L."));
    }

    [Theory]
    [InlineData("Consulta")]
    [InlineData("Cliente")]
    [InlineData("ControlAcceso")]
    [InlineData("Desconocido")]
    [InlineData(null)]
    public async Task No_se_ensena_la_papelera_a_quien_no_puede_restaurar(string? rol)
    {
        (await OfertaAsync(rol, new AlcanceDatosServiceFalso())).Should().BeNull();
        _vehiculos.MatriculasConsultadasEnPapelera.Should().BeEmpty();
    }

    [Fact]
    public async Task Fuera_del_alcance_o_con_un_Vehiculo_activo_no_hay_oferta()
    {
        (await OfertaAsync("GestorCae", Acotado(Guid.NewGuid()))).Should().BeNull();

        _eliminado.Restaurar();
        (await OfertaAsync("GestorCae", Acotado(_empresa.Id))).Should().BeNull();
    }

    [Fact]
    public async Task Con_su_Empresa_eliminada_la_oferta_no_lleva_nombre_de_Empresa()
    {
        _empresas.ListaEmpresas.Clear();

        (await OfertaAsync("Administrador", new AlcanceDatosServiceFalso()))!.EmpleadorNombre.Should().BeNull();
    }

    private static AlcanceDatosServiceFalso Acotado(Guid empresa) => new(tieneAccesoTotal: false, empresaIdsVisibles: [empresa]);

    private Task<VehiculoRestaurableDto?> OfertaAsync(string? rol, IAlcanceDatosService alcance, string matricula = Matricula) =>
        new ObtenerVehiculoRestaurableQueryHandler(_vehiculos, _empresas, alcance, new CurrentUserServiceFalso(Guid.NewGuid(), rol))
            .Handle(new ObtenerVehiculoRestaurableQuery(matricula), CancellationToken.None);

    private Task<Result> RestaurarAsync(IAlcanceDatosService? alcanceDado = null, Guid? tenant = null)
    {
        var alcance = alcanceDado ?? new AlcanceDatosServiceFalso();
        return new RestaurarVehiculoCommandHandler(
                new VehiculosContexto(_vehiculos), new LimitesDePrueba.TenantActualFijo(tenant ?? _tenant), alcance, _unidad, _empresas,
                LimitesDePrueba.Sobre(_empresas, new(), _tenant, _candado), Invalidador(alcance))
            .Handle(new RestaurarVehiculoCommand(_eliminado.Id), CancellationToken.None);
    }

    private Task<Result<Guid>> CrearAsync(IAlcanceDatosService alcance) =>
        new CrearVehiculoCommandHandler(
                _vehiculos, _empresas, alcance, _unidad, LimitesDePrueba.Sobre(_empresas, new(), _tenant, _candado), Invalidador(alcance))
            .Handle(new CrearVehiculoCommand(_empresa.Id, null, "Furgoneta", "Transit", "5678DEF"), CancellationToken.None);

    private static IInvalidadorAlcance Invalidador(IAlcanceDatosService alcance) =>
        alcance as IInvalidadorAlcance ?? new InvalidadorAlcanceInerte();

    private sealed class VehiculosContexto(VehiculoRepositorioFalso repositorio) : IVehiculosQueryContext
    {
        public IQueryable<Vehiculo> Vehiculos => new TestAsyncQueryable<Vehiculo>(repositorio.Vehiculos.AsQueryable());
    }
}
