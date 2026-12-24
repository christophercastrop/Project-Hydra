using CaeManager.Application.Common;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Trabajadores.Commands.AsignarAliasTrabajador;
using CaeManager.Application.Trabajadores.Commands.EditarTrabajador;
using CaeManager.Domain.Common;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;

namespace CaeManager.Application.Tests.Trabajadores;

/// <summary>Editar un Trabajador y ponerle un alias siguen la cartera: el de fuera responde igual que uno que no existe.</summary>
public class EdicionDeTrabajadorEnCarteraTests
{
    private readonly TrabajadorRepositorioFalso _repositorio = new();
    private readonly UnitOfWorkFalso _unitOfWork = new();
    private readonly Trabajador _trabajador = Trabajador.DeEmpresa(Guid.NewGuid(), "Ana", "Alba", "60005301A");

    public EdicionDeTrabajadorEnCarteraTests()
    {
        _trabajador.AsignarAlias("Anita");
        _repositorio.Agregar(_trabajador);
    }

    private static IAlcanceDatosService Cartera(params Guid[] trabajadores) =>
        new AlcanceDatosServiceFalso(tieneAccesoTotal: false, trabajadorIdsVisibles: trabajadores);

    private Task<Result> Editar(Guid id, IAlcanceDatosService alcance) =>
        new EditarTrabajadorCommandHandler(_repositorio, alcance, _unitOfWork).Handle(
            new EditarTrabajadorCommand(id, "Eva", "Ruiz", new DateOnly(1990, 5, 4), "eva@example.test", "Nota", "Evita", "600000001", "Soldadora",
                _trabajador.Version), CancellationToken.None);

    private Task<Result> PonerAlias(Guid id, IAlcanceDatosService alcance) =>
        new AsignarAliasTrabajadorCommandHandler(_repositorio, alcance, _unitOfWork).Handle(
            new AsignarAliasTrabajadorCommand(id, "Evita"), CancellationToken.None);

    [Fact]
    public async Task Editar_uno_de_fuera_de_la_cartera_responde_como_uno_inexistente_y_no_cambia_nada()
    {
        var ajeno = await Editar(_trabajador.Id, Cartera(Guid.NewGuid()));
        var inexistente = await Editar(Guid.NewGuid(), Cartera(_trabajador.Id));

        ajeno.EsFallido.Should().BeTrue();
        ajeno.Error.Codigo.Should().Be("Trabajador.NoEncontrado");
        ajeno.Error.Should().Be(inexistente.Error);
        _trabajador.Should().BeEquivalentTo(new
        {
            Nombre = "Ana",
            Apellidos = "Alba",
            FechaNacimiento = (DateOnly?)null,
            Email = (string?)null,
            Observaciones = (string?)null,
            Alias = "Anita",
            Telefono = (string?)null,
            Puesto = (string?)null,
        });
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Editar_uno_de_la_cartera_guarda_lo_escrito()
    {
        var resultado = await Editar(_trabajador.Id, Cartera(_trabajador.Id));

        resultado.EsExitoso.Should().BeTrue();
        (_trabajador.Nombre, _trabajador.Apellidos, _trabajador.Alias, _trabajador.Puesto).Should().Be(("Eva", "Ruiz", "Evita", "Soldadora"));
        _unitOfWork.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task Poner_un_alias_a_uno_de_fuera_de_la_cartera_responde_como_uno_inexistente_y_conserva_el_anterior()
    {
        var ajeno = await PonerAlias(_trabajador.Id, Cartera(Guid.NewGuid()));
        var inexistente = await PonerAlias(Guid.NewGuid(), Cartera(_trabajador.Id));

        ajeno.EsFallido.Should().BeTrue();
        ajeno.Error.Codigo.Should().Be("Trabajador.NoEncontrado");
        ajeno.Error.Should().Be(inexistente.Error);
        _trabajador.Alias.Should().Be("Anita");
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Poner_un_alias_a_uno_de_la_cartera_lo_guarda()
    {
        (await PonerAlias(_trabajador.Id, Cartera(_trabajador.Id))).EsExitoso.Should().BeTrue();

        _trabajador.Alias.Should().Be("Evita");
        _unitOfWork.VecesGuardado.Should().Be(1);
    }
}
