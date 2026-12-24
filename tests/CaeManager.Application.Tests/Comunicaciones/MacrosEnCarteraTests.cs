using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.Commands.CrearMacro;
using CaeManager.Application.Comunicaciones.Commands.EditarMacro;
using CaeManager.Application.Comunicaciones.Commands.EliminarMacro;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Empresas;
using FluentAssertions;
using EmpresaRepositorioFalso = CaeManager.Application.Tests.Documentos.EmpresaRepositorioFalso;

namespace CaeManager.Application.Tests.Comunicaciones;

/// <summary>Una macro sigue la cartera por los dos lados: el Cliente empresarial que tiene y aquel al que se la quiere llevar.</summary>
public class MacrosEnCarteraTests
{
    private sealed class Macros : IMacroRespuestaRepository
    {
        public List<MacroRespuesta> Lista { get; } = [];

        public Task<MacroRespuesta?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult(Lista.FirstOrDefault(m => m.Id == id));

        public void Agregar(MacroRespuesta macro) => Lista.Add(macro);
    }

    private readonly Macros _macros = new();
    private readonly EmpresaRepositorioFalso _empresas = new();
    private readonly UnitOfWorkFalso _unitOfWork = new();
    private readonly Empresa _propio = Empresa.CrearComoCliente("Cliente propio", "B12345674", false, null, null);
    private readonly Empresa _ajeno = Empresa.CrearComoCliente("Cliente ajeno", "A58818501", false, null, null);

    public MacrosEnCarteraTests() => _empresas.Empresas.AddRange([_propio, _ajeno]);

    private IAlcanceDatosService Cartera() => new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [_propio.Id]);

    private MacroRespuesta Macro(Guid? clienteId)
    {
        var macro = new MacroRespuesta("Saludo", "<p>Hola</p>", clienteId);
        _macros.Agregar(macro);
        return macro;
    }

    private Task<Result> Editar(MacroRespuesta macro, Guid? destino) => Editar(macro.Id, destino, macro.Version);

    private Task<Result> Editar(Guid id, Guid? destino, Guid version) =>
        new EditarMacroCommandHandler(_macros, _empresas, Cartera(), _unitOfWork).Handle(
            new EditarMacroCommand(id, "Nuevo", "<p>Nuevo</p>", destino, version), CancellationToken.None);

    private Task<Result<Guid>> Crear(Guid? clienteId) =>
        new CrearMacroCommandHandler(_macros, _empresas, Cartera(), _unitOfWork).Handle(
            new CrearMacroCommand("Nueva", "<p>Nueva</p>", clienteId), CancellationToken.None);

    private Task<Result> Eliminar(Guid id) =>
        new EliminarMacroCommandHandler(_macros, Cartera(), _unitOfWork).Handle(
            new EliminarMacroCommand(id, Guid.NewGuid()), CancellationToken.None);

    private void SigueComoEstaba(MacroRespuesta macro, Guid? clienteId)
    {
        (macro.Titulo, macro.CuerpoHtml, macro.ClienteId, macro.EstaEliminado).Should().Be(("Saludo", "<p>Hola</p>", clienteId, false));
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Editar_la_de_un_Cliente_empresarial_de_fuera_responde_como_una_inexistente_aunque_se_quiera_traer()
    {
        var macro = Macro(_ajeno.Id);

        var resultado = await Editar(macro, _propio.Id);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("MacroRespuesta.NoEncontrada");
        resultado.Error.Should().Be((await Editar(Guid.NewGuid(), _propio.Id, macro.Version)).Error);
        SigueComoEstaba(macro, _ajeno.Id);
    }

    [Fact]
    public async Task Llevar_una_propia_a_un_Cliente_empresarial_de_fuera_responde_como_a_uno_inexistente()
    {
        var macro = Macro(_propio.Id);

        var resultado = await Editar(macro, _ajeno.Id);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Cliente.NoEncontrado");
        resultado.Error.Should().Be((await Editar(macro, Guid.NewGuid())).Error);
        SigueComoEstaba(macro, _propio.Id);
    }

    [Fact]
    public async Task Editar_una_propia_dentro_de_la_cartera_la_guarda()
    {
        var macro = Macro(_propio.Id);

        (await Editar(macro, _propio.Id)).EsExitoso.Should().BeTrue();

        (macro.Titulo, macro.CuerpoHtml, macro.ClienteId).Should().Be(("Nuevo", "<p>Nuevo</p>", (Guid?)_propio.Id));
        _unitOfWork.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task Crear_una_para_un_Cliente_empresarial_de_fuera_responde_como_para_uno_inexistente_y_no_guarda()
    {
        var resultado = await Crear(_ajeno.Id);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Cliente.NoEncontrado");
        resultado.Error.Should().Be((await Crear(Guid.NewGuid())).Error);
        _macros.Lista.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Crear_una_del_Tenant_o_de_un_Cliente_empresarial_de_la_cartera_se_admite()
    {
        (await Crear(null)).EsExitoso.Should().BeTrue();
        (await Crear(_propio.Id)).EsExitoso.Should().BeTrue();

        _macros.Lista.Select(m => m.ClienteId).Should().Equal(new Guid?[] { null, _propio.Id });
        _unitOfWork.VecesGuardado.Should().Be(2);
    }

    [Fact]
    public async Task Eliminar_una_de_fuera_responde_como_una_inexistente_y_la_propia_se_elimina()
    {
        var ajena = Macro(_ajeno.Id);
        var propia = Macro(_propio.Id);

        var resultado = await Eliminar(ajena.Id);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("MacroRespuesta.NoEncontrada");
        resultado.Error.Should().Be((await Eliminar(Guid.NewGuid())).Error);
        SigueComoEstaba(ajena, _ajeno.Id);

        (await Eliminar(propia.Id)).EsExitoso.Should().BeTrue();
        propia.EstaEliminado.Should().BeTrue();
        _unitOfWork.VecesGuardado.Should().Be(1);
    }
}
