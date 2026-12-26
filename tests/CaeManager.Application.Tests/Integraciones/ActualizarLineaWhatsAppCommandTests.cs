using CaeManager.Application.Common;
using CaeManager.Application.Integraciones.Commands.ActualizarLineaWhatsApp;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Domain.Integraciones;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Integraciones;

/// <summary>
/// La versión que se compara al editar una línea es la de su conexión, así que cada edición la renueva aunque los datos que
/// cambian sean de la línea. Con el rastreo real, en <c>EdicionDeUnaLineaDeWhatsAppEnDosCircuitosTests</c> (Web.Tests).
/// </summary>
public class ActualizarLineaWhatsAppCommandTests
{
    private readonly ConexionIntegracionRepositorioFalso _conexiones = new() { SimularRastreo = true };
    private readonly LineaWhatsAppRepositorioFalso _lineas = new();
    private readonly UnitOfWorkFalso _unitOfWork = new();
    private readonly ConexionIntegracion _conexion = new("+34600000001", "Línea", proveedor: ProveedorIntegracion.WhatsApp);
    private readonly LineaWhatsApp _linea;

    public ActualizarLineaWhatsAppCommandTests()
    {
        _linea = new LineaWhatsApp(_conexion.Id, "111", "waba-1", "+34600000001", "token", ModoAsignacionLinea.GestorFijo, Guid.NewGuid());
        _conexiones.Agregar(_conexion);
        _lineas.Agregar(_linea);
    }

    [Fact]
    public void La_edicion_requiere_la_version_de_la_conexion()
    {
        var validador = new ActualizarLineaWhatsAppCommandValidator();
        var edicion = new ActualizarLineaWhatsAppCommand(
            _linea.Id, Guid.Empty, null, ModoAsignacionLinea.GestorFijo, _linea.ComercialAsignadoId, [], null);

        validador.Validate(edicion).Errors.Should().ContainSingle().Which.PropertyName.Should().Be(nameof(edicion.Version));
        validador.Validate(edicion with { Version = _conexion.Version }).IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task Editar_la_linea_renueva_la_version_y_la_segunda_edicion_con_la_antigua_recibe_el_conflicto()
    {
        var versionLeidaPorLosDos = _conexion.Version;
        var primero = Guid.NewGuid();

        (await EditarAsync(versionLeidaPorLosDos, primero)).EsExitoso.Should().BeTrue();
        _conexion.Version.Should().NotBe(versionLeidaPorLosDos);
        var segunda = await EditarAsync(versionLeidaPorLosDos, Guid.NewGuid());

        segunda.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        segunda.Error.Mensaje.Should().Contain("esta línea de WhatsApp");
        _linea.ComercialAsignadoId.Should().Be(primero, "la segunda edición no pisa a la primera");
    }

    [Fact]
    public async Task Dos_guardados_seguidos_con_la_version_releida_se_aplican_los_dos()
    {
        var versionInicial = _conexion.Version;
        var segundo = Guid.NewGuid();

        (await EditarAsync(versionInicial, Guid.NewGuid())).EsExitoso.Should().BeTrue();
        var versionReleida = _conexion.Version;
        versionReleida.Should().NotBe(versionInicial);
        (await EditarAsync(versionReleida, segundo)).EsExitoso.Should().BeTrue();

        _conexion.Version.Should().NotBe(versionReleida);
        _linea.ComercialAsignadoId.Should().Be(segundo);
    }

    /// <summary>El circuito ya tenía cargada la conexión cuando otra persona la guardó; la pantalla releyó después la versión nueva.</summary>
    [Fact]
    public async Task Quien_trae_la_version_vigente_no_recibe_el_conflicto_aunque_el_circuito_tuviera_cargada_la_anterior()
    {
        await _conexiones.ObtenerPorIdAsync(_conexion.Id);
        var vigente = _conexiones.SustituirEnBase(_conexion.Id, _ => { });
        vigente.Version.Should().NotBe(_conexion.Version, "control del instrumento");

        var resultado = await EditarAsync(vigente.Version, Guid.NewGuid());

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Codigo : null);
    }

    private Task<CaeManager.Domain.Common.Result> EditarAsync(Guid version, Guid gestorFijo) =>
        new ActualizarLineaWhatsAppCommandHandler(
                _lineas, _conexiones, new DirectorioUsuariosServiceFalso(), new CurrentUserServiceFalso(rol: "Administrador"), _unitOfWork)
            .Handle(new ActualizarLineaWhatsAppCommand(_linea.Id, version, null, ModoAsignacionLinea.GestorFijo, gestorFijo, [], null),
                CancellationToken.None);
}
