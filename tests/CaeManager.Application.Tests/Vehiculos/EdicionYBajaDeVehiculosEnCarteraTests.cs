using CaeManager.Application.Common;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Vehiculos.Commands.EditarVehiculo;
using CaeManager.Application.Vehiculos.Commands.EliminarVehiculos;
using CaeManager.Domain.Common;
using CaeManager.Domain.Vehiculos;
using FluentAssertions;

namespace CaeManager.Application.Tests.Vehiculos;

/// <summary>Editar un Vehículo y dar de baja varios siguen la cartera: el de fuera responde igual que uno que no existe.</summary>
public class EdicionYBajaDeVehiculosEnCarteraTests
{
    private readonly VehiculoRepositorioFalso _repositorio = new();
    private readonly UnitOfWorkFalso _unitOfWork = new();
    private readonly Vehiculo _propio = Vehiculo.DeEmpresa(Guid.NewGuid(), "Furgoneta", "Transit", "1111AAA");
    private readonly Vehiculo _ajeno = Vehiculo.DeEmpresa(Guid.NewGuid(), "Grúa", "Liebherr", "2222BBB");

    public EdicionYBajaDeVehiculosEnCarteraTests()
    {
        _repositorio.Agregar(_propio);
        _repositorio.Agregar(_ajeno);
    }

    private IAlcanceDatosService Cartera() => new AlcanceDatosServiceFalso(tieneAccesoTotal: false, vehiculoIdsVisibles: [_propio.Id]);

    private Task<Result> Editar(Guid id, string matricula, Guid version) =>
        new EditarVehiculoCommandHandler(_repositorio, Cartera(), _unitOfWork).Handle(
            new EditarVehiculoCommand(id, "Otro nombre", "Otro modelo", matricula, version), CancellationToken.None);

    [Theory]
    [InlineData("3333CCC")]
    [InlineData("1111AAA")]
    public async Task Editar_uno_de_fuera_de_la_cartera_responde_como_uno_inexistente_sin_hablar_de_la_matricula(string matricula)
    {
        var ajeno = await Editar(_ajeno.Id, matricula, _ajeno.Version);
        var inexistente = await Editar(Guid.NewGuid(), matricula, _ajeno.Version);

        ajeno.EsFallido.Should().BeTrue();
        ajeno.Error.Codigo.Should().Be("Vehiculo.NoEncontrado");
        ajeno.Error.Should().Be(inexistente.Error);
        (_ajeno.Nombre, _ajeno.Modelo, _ajeno.NumeroPlaca).Should().Be(("Grúa", "Liebherr", "2222BBB"));
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Editar_uno_de_la_cartera_guarda_y_ahi_si_avisa_de_la_matricula_repetida()
    {
        (await Editar(_propio.Id, "2222BBB", _propio.Version)).Error.Codigo.Should().Be("Vehiculo.MatriculaDuplicada");
        _unitOfWork.VecesGuardado.Should().Be(0);

        (await Editar(_propio.Id, "3333CCC", _propio.Version)).EsExitoso.Should().BeTrue();
        (_propio.Nombre, _propio.Modelo, _propio.NumeroPlaca).Should().Be(("Otro nombre", "Otro modelo", "3333CCC"));
        _unitOfWork.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task Un_lote_con_uno_propio_y_otro_de_fuera_solo_da_de_baja_el_propio_y_cuenta_el_otro_como_inexistente()
    {
        var usuario = Guid.NewGuid();
        var handler = new EliminarVehiculosCommandHandler(_repositorio, Cartera(), _unitOfWork, new CurrentUserServiceFalso(usuario));

        var conAjeno = await handler.Handle(new EliminarVehiculosCommand([_propio.Id, _ajeno.Id]), CancellationToken.None);
        var conInexistente = await handler.Handle(new EliminarVehiculosCommand([Guid.NewGuid()]), CancellationToken.None);

        conAjeno.Valor.Eliminados.Should().Be(1);
        conAjeno.Valor.IdsEliminados.Should().Equal(_propio.Id);
        conAjeno.Valor.Errores.Should().ContainSingle().And.Equal(conInexistente.Valor.Errores);
        _propio.EstaEliminado.Should().BeTrue();
        _ajeno.EstaEliminado.Should().BeFalse();
    }
}
