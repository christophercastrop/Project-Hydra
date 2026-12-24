using CaeManager.Application.Clientes.Commands.EliminarClientes;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas.Commands.EliminarEmpresa;
using CaeManager.Application.Empresas.Commands.EliminarEmpresas;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Empresas;

/// <summary>Dar de baja una Empresa, sola o en lote, sigue el alcance de gestión: la de fuera responde igual que una que no existe.</summary>
public class BajaDeEmpresasEnCarteraTests
{
    private readonly Guid _usuario = Guid.NewGuid();
    private readonly EmpresaRepositorioFalso _repositorio = new();
    private readonly UnitOfWorkFalso _unitOfWork = new();
    private readonly Empresa _enCartera = new("Montajes en cartera S.L.", "B12345674");
    private readonly Empresa _fuera = new("Montajes de fuera S.L.", "B87654323");

    public BajaDeEmpresasEnCarteraTests()
    {
        _repositorio.Agregar(_enCartera);
        _repositorio.Agregar(_fuera);
    }

    private IAlcanceDatosService Cartera() => new AlcanceDatosServiceFalso(tieneAccesoTotal: false, empresaIdsVisibles: [_enCartera.Id]);

    private IAlcanceDatosService SoloLectura() => new AlcanceDatosServiceFalso(
        tieneAccesoTotal: false, empresaIdsVisibles: [_enCartera.Id], empresaIdsParaGestion: []);

    private Task<Result<ResultadoEliminacionLoteDto>> EliminarLote(IAlcanceDatosService alcance, params Guid[] ids) =>
        new EliminarEmpresasCommandHandler(
            _repositorio, alcance, _unitOfWork, new CurrentUserServiceFalso(_usuario),
            LimitesDePrueba.SinEmpresaPropia(), new InvalidadorAlcanceInerte())
            .Handle(new EliminarEmpresasCommand(ids), CancellationToken.None);

    private Task<Result> Eliminar(Guid id, IAlcanceDatosService alcance) =>
        new EliminarEmpresaCommandHandler(
            _repositorio, alcance, _unitOfWork, new CurrentUserServiceFalso(_usuario),
            LimitesDePrueba.SinEmpresaPropia(), new InvalidadorAlcanceInerte())
            .Handle(new EliminarEmpresaCommand(id), CancellationToken.None);

    [Fact]
    public async Task Una_de_fuera_de_la_cartera_responde_como_una_inexistente_y_no_se_da_de_baja()
    {
        var deFuera = await Eliminar(_fuera.Id, Cartera());
        var inexistente = await Eliminar(Guid.NewGuid(), Cartera());

        deFuera.EsFallido.Should().BeTrue();
        deFuera.Error.Codigo.Should().Be("Empresa.NoEncontrada");
        deFuera.Error.Should().Be(inexistente.Error);
        _fuera.EstaEliminado.Should().BeFalse();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Verla_sin_poder_gestionarla_no_permite_darla_de_baja()
    {
        var resultado = await Eliminar(_enCartera.Id, SoloLectura());

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Empresa.NoEncontrada");
        _enCartera.EstaEliminado.Should().BeFalse();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Verla_sin_poder_gestionarla_tampoco_permite_darla_de_baja_en_un_lote()
    {
        var resultado = await EliminarLote(SoloLectura(), _enCartera.Id);

        resultado.Valor.Eliminados.Should().Be(0);
        resultado.Valor.IdsEliminados.Should().BeEmpty();
        resultado.Valor.Errores.Should().ContainSingle();
        _enCartera.EstaEliminado.Should().BeFalse();
    }

    [Fact]
    public async Task Una_de_la_cartera_se_da_de_baja_y_se_guarda()
    {
        (await Eliminar(_enCartera.Id, Cartera())).EsExitoso.Should().BeTrue();

        _enCartera.EstaEliminado.Should().BeTrue();
        _unitOfWork.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task Un_lote_con_una_de_fuera_solo_da_de_baja_la_de_la_cartera_y_cuenta_la_otra_como_inexistente()
    {
        var conLaDeFuera = await EliminarLote(Cartera(), _enCartera.Id, _fuera.Id);
        var conInexistente = await EliminarLote(Cartera(), Guid.NewGuid());

        conLaDeFuera.Valor.IdsEliminados.Should().Equal(_enCartera.Id);
        conLaDeFuera.Valor.Errores.Should().ContainSingle().And.Equal(conInexistente.Valor.Errores);
        _enCartera.EstaEliminado.Should().BeTrue();
        _fuera.EstaEliminado.Should().BeFalse();
    }
}
