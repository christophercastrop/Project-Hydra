using CaeManager.Application.Common.Archivos;
using CaeManager.Application.Documentos.Commands.CrearDocumento;
using CaeManager.Application.Documentos.Commands.RenovarDocumento;
using CaeManager.Application.Tests.Asignaciones;
using CaeManager.Application.Tests.Centros;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Application.Tests.Proyectos;
using CaeManager.Application.Vehiculos;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Vehiculos;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Documentos;

/// <summary>
/// Con <c>ErrorSiYaVencio</c>, el alta y la renovación usan el plazo que tiene el tipo al guardar. Cada prueba lo acorta
/// después de la primera comprobación: al tomar el candado (Empresa), al verificar el archivo (alta de Trabajador) o al
/// comprobar la sustitución (renovación de Trabajador). El documento se emitió hace 8 meses y el plazo de partida es de 12.
/// </summary>
public class PlazoDelTipoAlGuardarTests
{
    private static readonly DateOnly Hoy = DiaDeNegocio.Hoy();
    private static readonly DateOnly Emision = Hoy.AddMonths(-8);
    private static readonly Error YaVencio = Error.Crear("Prueba.YaVencio", "El documento ya habría vencido.");

    private readonly MundoAcreditaciones _mundo = new();
    private readonly DocumentoRepositorioFalso _documentos = new();
    private readonly UnitOfWorkFalso _unidad = new();
    private readonly SerializacionAltasAcreditacionEmpresaFalsa _candado = new();
    private readonly AlcanceDatosServiceFalso _alcance = new();

    [Theory]
    [InlineData(AmbitoAplicacion.Empresa, 6, true, false)]
    [InlineData(AmbitoAplicacion.Empresa, 10, true, true)]
    [InlineData(AmbitoAplicacion.Trabajador, 6, true, false)]
    [InlineData(AmbitoAplicacion.Trabajador, 10, true, true)]
    [InlineData(AmbitoAplicacion.Empresa, 6, false, true)]
    [InlineData(AmbitoAplicacion.Trabajador, 6, false, true)]
    public async Task El_alta_usa_el_plazo_confirmado_mientras_esperaba(
        AmbitoAplicacion ambito, int mesesNuevos, bool seLePide, bool nace)
    {
        var tipo = _mundo.Tipo(RequisitoDocumental.No, ambito, "Certificado");
        var empresas = new EmpresasQueryContextFalso();
        var empresa = new Empresa("Contrata Norte S.L.", "B10380186");
        empresas.ListaEmpresas.Add(empresa);
        var deEmpresa = ambito == AmbitoAplicacion.Empresa;
        var verificador = new VerificadorQueAvisa();
        if (deEmpresa)
            _candado.AlTomarElCandado = () => CambiarPlazo(tipo, mesesNuevos);
        else
            verificador.AlVerificar = () => CambiarPlazo(tipo, mesesNuevos);
        var handler = new CrearDocumentoCommandHandler(
            _documentos, _mundo.TiposDocumentoContexto, _mundo.TrabajadoresContexto, new VehiculosVacios(),
            new ProyectosQueryContextFalso(), empresas, _unidad,
            new CaminosDeAltaAcreditacionesTests.ColaAnalisisSinUso(), new CurrentUserServiceFalso(), _mundo.Servicio(),
            new PublisherFalso(), _alcance, verificador, _candado, _mundo.GestionAutomatica(),
       new ActorAuditoriaFijoFalso(), new TransaccionDeComandoFalsa());

        var resultado = await handler.Handle(
            new CrearDocumentoCommand(deEmpresa ? null : _mundo.Trabajador().Id, null, deEmpresa ? empresa.Id : null, null, null,
                tipo.Id, Emision, null, "tenant/nuevo.pdf", null)
            {
                ErrorSiYaVencio = seLePide ? YaVencio : null
            },
            CancellationToken.None);

        _mundo.TiposDocumentoContexto.ListaTiposDocumento.Single().VigenciaMeses.Should().Be(mesesNuevos, "control: el plazo cambió durante el alta");
        resultado.EsExitoso.Should().Be(nace);
        if (nace)
        {
            // Quien no lo pide conserva el comportamiento de siempre: el plazo leído al empezar.
            _documentos.Documentos.Should().ContainSingle()
                .Which.FechaVencimiento.Should().Be(Emision.AddMonths(seLePide ? mesesNuevos : 12));
        }
        else
        {
            resultado.Error.Should().Be(YaVencio);
            _documentos.Documentos.Should().BeEmpty();
            _unidad.VecesGuardado.Should().Be(0);
        }
    }

    [Theory]
    [InlineData(AmbitoAplicacion.Empresa, 6, false)]
    [InlineData(AmbitoAplicacion.Empresa, 10, true)]
    [InlineData(AmbitoAplicacion.Trabajador, 6, false)]
    [InlineData(AmbitoAplicacion.Trabajador, 10, true)]
    public async Task La_renovacion_usa_el_plazo_confirmado_mientras_esperaba_y_si_ya_vencio_no_sustituye(
        AmbitoAplicacion ambito, int mesesNuevos, bool sustituye)
    {
        var tipo = _mundo.Tipo(RequisitoDocumental.No, ambito, "Certificado");
        var deEmpresa = ambito == AmbitoAplicacion.Empresa;
        var anterior = deEmpresa ? _mundo.DocumentoDeEmpresa(tipo) : _mundo.DocumentoDe(_mundo.Trabajador(), tipo);
        _documentos.Documentos.Add(anterior);
        if (deEmpresa)
            _candado.AlTomarElCandado = () => CambiarPlazo(tipo, mesesNuevos);
        var handler = new RenovarDocumentoCommandHandler(
            _documentos, _mundo.TiposDocumentoContexto, _alcance, new ProyectosQueryContextFalso(),
            new CaminosDeAltaAcreditacionesTests.ColaAnalisisSinUso(), new CurrentUserServiceFalso(), _mundo.Acreditaciones,
            _mundo.Servicio(), _candado, new PublisherFalso(), _unidad, new VerificadorArchivoAlmacenadoPermisivo(),
            _mundo.GestionAutomatica(), new ActorAuditoriaFijoFalso(), new RelevoDeteccionTrabajadoresFalso());

        var resultado = await handler.Handle(
            new RenovarDocumentoCommand(anterior.Id, Emision, null, "tenant/renovado.pdf", null)
            {
                ErrorSiYaVencio = YaVencio,
                ComprobarSustitucion = deEmpresa ? null : _ =>
                {
                    CambiarPlazo(tipo, mesesNuevos);
                    return Task.FromResult<Error?>(null);
                }
            }, CancellationToken.None);

        _mundo.TiposDocumentoContexto.ListaTiposDocumento.Single().VigenciaMeses.Should().Be(mesesNuevos, "control: el plazo cambió durante la renovación");
        resultado.EsExitoso.Should().Be(sustituye);
        DocumentoOperativo.Es(anterior).Should().Be(!sustituye);
        if (sustituye)
        {
            _documentos.Documentos.Should().HaveCount(2);
            _documentos.Documentos.Single(d => d.Id == resultado.Valor).FechaVencimiento.Should().Be(Emision.AddMonths(mesesNuevos));
        }
        else
        {
            resultado.Error.Should().Be(YaVencio);
            _documentos.Documentos.Should().ContainSingle().Which.Should().BeSameAs(anterior);
            _unidad.VecesGuardado.Should().Be(0);
        }
    }

    // Otra instancia con el mismo Id, como la que trae otra lectura de la base: la que el comando ya tiene en la mano no cambia.
    private void CambiarPlazo(TipoDocumento tipo, int meses)
    {
        var editado = new TipoDocumento(tipo.Nombre, meses, true, tipo.Orden, tipo.AmbitoAplicacion, tipo.Requerido);
        typeof(Entity).GetProperty(nameof(Entity.Id))!.SetValue(editado, tipo.Id);
        _mundo.TiposDocumentoContexto.ListaTiposDocumento[_mundo.TiposDocumentoContexto.ListaTiposDocumento.IndexOf(tipo)] = editado;
    }

    private sealed class VehiculosVacios : IVehiculosQueryContext
    {
        public IQueryable<Vehiculo> Vehiculos => new Integraciones.TestAsyncQueryable<Vehiculo>(Array.Empty<Vehiculo>().AsQueryable());
    }

    private sealed class VerificadorQueAvisa : IVerificadorArchivoAlmacenado
    {
        public Action? AlVerificar { get; set; }

        public Task<bool> EsDocumentoValidoAsync(string archivoUrl, CancellationToken cancellationToken = default)
        {
            AlVerificar?.Invoke();
            return Task.FromResult(true);
        }
    }
}
