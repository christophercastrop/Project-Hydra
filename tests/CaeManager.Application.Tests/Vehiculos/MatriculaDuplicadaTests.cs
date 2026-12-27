using CaeManager.Application.Common;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Empresas;
using CaeManager.Application.Vehiculos.Commands.CrearVehiculo;
using CaeManager.Application.Vehiculos.Commands.EditarVehiculo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Vehiculos;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.Application.Tests.Vehiculos;

/// <summary>La matrícula ya registrada en el alta y en la edición de un Vehículo: activa, en la papelera o registrada a la vez.</summary>
public class MatriculaDuplicadaTests
{
    private const string Matricula = "1234ABC";
    private const string MensajeDuplicada = "Ya existe un vehículo con esta matrícula.";
    private const string MensajePapelera = "Ya existe un Vehículo con esa matrícula en la papelera. Un Administrador puede restaurarlo desde Auditoría.";

    private readonly Empresa _empresa = new("Montajes Getafe S.L.", null);
    private readonly Guid _otraEmpresa = Guid.NewGuid();
    private readonly VehiculoRepositorioFalso _vehiculos = new();
    private readonly UnitOfWorkFalso _unidad = new();
    private readonly Vehiculo _editado;

    public MatriculaDuplicadaTests()
    {
        _editado = Vehiculo.DeEmpresa(_empresa.Id, "Furgoneta", "Transit", "9999ZZZ");
        _vehiculos.Agregar(_editado);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task La_matricula_se_compara_como_se_guarda(bool edicion)
    {
        _vehiculos.Agregar(Vehiculo.DeEmpresa(_empresa.Id, "Camión", "Atego", Matricula));

        var error = await EnviarAsync(edicion, new AlcanceDatosServiceFalso(), " 1234abc ");

        error.Should().Be(Error.Crear("Vehiculo.MatriculaDuplicada", MensajeDuplicada));
        _unidad.VecesGuardado.Should().Be(0);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Un_Vehiculo_de_la_papelera_que_se_alcanza_se_explica(bool edicion, bool tenantEntero)
    {
        AgregarEliminado(_empresa.Id);

        var error = await EnviarAsync(edicion, tenantEntero ? new AlcanceDatosServiceFalso() : Acotado(), " 1234abc ");

        error.Should().Be(Error.Crear("Vehiculo.MatriculaDuplicada", MensajePapelera));
        _editado.NumeroPlaca.Should().Be("9999ZZZ");
        _unidad.VecesGuardado.Should().Be(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Un_Vehiculo_de_la_papelera_que_no_se_alcanza_responde_como_uno_activo(bool edicion)
    {
        var eliminado = AgregarEliminado(_otraEmpresa);
        var enPapelera = await EnviarAsync(edicion, Acotado());

        _vehiculos.Vehiculos.Remove(eliminado);
        _vehiculos.Agregar(Vehiculo.DeEmpresa(_otraEmpresa, "Camión", "Atego", Matricula));
        var activo = await EnviarAsync(edicion, Acotado());

        activo.Should().Be(Error.Crear("Vehiculo.MatriculaDuplicada", MensajeDuplicada));
        enPapelera.Should().Be(activo);
    }

    [Theory]
    [InlineData(false, "Vehiculo.EmpresaNoEncontrada")]
    [InlineData(true, "Vehiculo.NoEncontrado")]
    public async Task Fuera_de_la_cartera_no_se_llega_a_consultar_la_matricula(bool edicion, string codigo)
    {
        AgregarEliminado(_empresa.Id);

        var error = await EnviarAsync(edicion, new AlcanceDatosServiceFalso(
            tieneAccesoTotal: false, empresaIdsVisibles: [], empresaIdsParaGestion: [], vehiculoIdsVisibles: []));

        error!.Codigo.Should().Be(codigo);
        _vehiculos.MatriculasConsultadasEnPapelera.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false, false, MensajeDuplicada)]
    [InlineData(false, true, MensajePapelera)]
    [InlineData(true, false, MensajeDuplicada)]
    [InlineData(true, true, MensajePapelera)]
    public async Task Una_matricula_registrada_a_la_vez_da_la_misma_respuesta_que_la_comprobacion_previa(
        bool edicion, bool seAlcanza, string mensaje)
    {
        _unidad.ExcepcionAlGuardar = new IdentidadDuplicadaException(IdentidadUnica.MatriculaVehiculo, new DbUpdateException());
        _vehiculos.AlConsultarPapelera = () =>
        {
            _vehiculos.AlConsultarPapelera = null;
            AgregarEliminado(seAlcanza ? _empresa.Id : _otraEmpresa);
        };

        var error = await EnviarAsync(edicion, Acotado());

        error.Should().Be(Error.Crear("Vehiculo.MatriculaDuplicada", mensaje));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Una_matricula_libre_se_guarda_y_la_propia_no_cuenta_como_duplicada(bool edicion)
    {
        (await EnviarAsync(edicion, Acotado())).Should().BeNull();
        (await EnviarAsync(edicion: true, Acotado(), _editado.NumeroPlaca)).Should().BeNull();
        _unidad.VecesGuardado.Should().Be(2);
    }

    private Vehiculo AgregarEliminado(Guid empresaId)
    {
        var vehiculo = Vehiculo.DeEmpresa(empresaId, "Camión", "Atego", Matricula);
        vehiculo.MarcarComoEliminado(Guid.NewGuid());
        _vehiculos.Agregar(vehiculo);
        return vehiculo;
    }

    private AlcanceDatosServiceFalso Acotado() => new(tieneAccesoTotal: false,
        empresaIdsVisibles: [_empresa.Id], empresaIdsParaGestion: [_empresa.Id], vehiculoIdsVisibles: [_editado.Id]);

    /// <summary>El error del alta o de la edición con esa matrícula, o <c>null</c> si se guardó.</summary>
    private async Task<Error?> EnviarAsync(bool edicion, AlcanceDatosServiceFalso alcance, string matricula = Matricula)
    {
        Result resultado;
        if (edicion)
        {
            resultado = await new EditarVehiculoCommandHandler(_vehiculos, alcance, _unidad).Handle(
                new EditarVehiculoCommand(_editado.Id, "Furgoneta", "Transit", matricula, _editado.Version), CancellationToken.None);
        }
        else
        {
            var empresas = new EmpresasQueryContextFalso();
            empresas.ListaEmpresas.Add(_empresa);
            resultado = await new CrearVehiculoCommandHandler(
                _vehiculos, empresas, alcance, _unidad, LimitesDePrueba.SinEmpresaPropia(), new InvalidadorAlcanceInerte()).Handle(
                new CrearVehiculoCommand(_empresa.Id, null, "Furgoneta", "Transit", matricula), CancellationToken.None);
        }
        return resultado.EsExitoso ? null : resultado.Error;
    }
}
