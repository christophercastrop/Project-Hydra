using CaeManager.Application.Common;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.TiposDocumento.Commands.ActualizarLecturaIaCliente;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using FluentAssertions;
using EmpresasQueryContextFalso = CaeManager.Application.Tests.Documentos.EmpresasQueryContextFalso;

namespace CaeManager.Application.Tests.TiposDocumento;

/// <summary>El interruptor de lectura por IA de un Cliente empresarial, con cartera acotada y con acceso total.</summary>
public class ActualizarLecturaIaClienteCommandHandlerTests
{
    private readonly ConfiguracionIaDocumentoClienteRepositorioFalso _configuraciones = new();
    private readonly EmpresasQueryContextFalso _empresas = new();
    private readonly TiposDocumentoQueryContextFalso _tipos = new();
    private readonly UnitOfWorkFalso _unitOfWork = new();
    private readonly Empresa _cliente = Empresa.CrearComoCliente("Cliente", "B12345674", false, null, null);
    private readonly CaeManager.Domain.Documentos.TipoDocumento _tipo = new("Apto médico laboral", 12, true, 1, AmbitoAplicacion.Trabajador);

    public ActualizarLecturaIaClienteCommandHandlerTests()
    {
        _empresas.ListaEmpresas.Add(_cliente);
        _tipos.ListaTiposDocumento.Add(_tipo);
    }

    private static IAlcanceDatosService Cartera(params Guid[] clientes) =>
        new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: clientes);

    private Task<Result> Establecer(IAlcanceDatosService alcance, bool activa = false, Guid? cliente = null, Guid? tipo = null) =>
        new ActualizarLecturaIaClienteCommandHandler(_configuraciones, _empresas, _tipos, _unitOfWork, alcance).Handle(
            new ActualizarLecturaIaClienteCommand(cliente ?? _cliente.Id, tipo ?? _tipo.Id, activa), CancellationToken.None);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Con_cartera_acotada_no_se_cambia_el_de_un_Cliente_empresarial_de_fuera(bool yaTeniaFila)
    {
        if (yaTeniaFila)
            _configuraciones.Agregar(new ConfiguracionIaDocumentoCliente(_cliente.Id, _tipo.Id, activa: true));

        var resultado = await Establecer(Cartera(Guid.NewGuid()));

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("LecturaIa.SinAcceso");
        resultado.Error.Should().Be((await Establecer(Cartera(), cliente: Guid.NewGuid())).Error, "uno inexistente se responde igual");
        _configuraciones.Configuraciones.Select(c => c.Activa).Should().Equal(yaTeniaFila ? new[] { true } : Array.Empty<bool>());
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Con_acceso_total_un_Cliente_empresarial_o_un_tipo_que_no_existen_no_se_guardan()
    {
        var total = new AlcanceDatosServiceFalso();

        (await Establecer(total, cliente: Guid.NewGuid())).Error.Codigo.Should().Be("LecturaIa.ClienteNoEncontrado");
        (await Establecer(total, tipo: Guid.NewGuid())).Error.Codigo.Should().Be("LecturaIa.TipoDocumentoNoEncontrado");

        _configuraciones.Configuraciones.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Dentro_del_alcance_apagar_crea_la_fila_y_volver_a_encender_la_reutiliza()
    {
        (await Establecer(Cartera(_cliente.Id))).EsExitoso.Should().BeTrue();
        _configuraciones.Configuraciones.Should().ContainSingle().Which.Activa.Should().BeFalse();

        (await Establecer(new AlcanceDatosServiceFalso(), activa: true)).EsExitoso.Should().BeTrue();
        _configuraciones.Configuraciones.Should().ContainSingle().Which.Activa.Should().BeTrue();
        _unitOfWork.VecesGuardado.Should().Be(2);
    }

    [Fact]
    public async Task Encender_sin_fila_previa_no_crea_ninguna_porque_el_nivel_del_Cliente_empresarial_solo_apaga()
    {
        (await Establecer(Cartera(_cliente.Id), activa: true)).EsExitoso.Should().BeTrue();

        _configuraciones.Configuraciones.Should().BeEmpty();
    }
}
