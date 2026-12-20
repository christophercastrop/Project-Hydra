using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.FormulariosCentro;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Plantillas;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Inbound.FormulariosCentro;

public class PublicacionFormularioCentroTests
{
    private readonly DateTime _ahora = new(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc);
    private readonly Guid _usuario = Guid.NewGuid();
    private readonly PlantillaRequisitos _centro = PlantillaRequisitos.ParaCentro(Guid.NewGuid());
    private readonly TipoDocumento _tipo = new("Declaración del Centro", null, false, 0,
        AmbitoAplicacion.Trabajador, sensibilidad: SensibilidadDocumental.DatosPersonales);
    private readonly PlantillaDocumento _plantilla;
    private readonly PlantillaDocumentoVersion _version;
    private readonly RequisitoPlantilla _requisito;
    private readonly PlantillaElemento _nombre;

    public PublicacionFormularioCentroTests()
    {
        _tipo.EstablecerGrupo(GrupoTipoDocumento.FormacionPrl);
        _requisito = _centro.AnadirRequisito(_tipo, null, new AtributosRequisito(
            OrigenRequisito.PropioTenant, ModoVigenciaRequisito.LaPoneElDocumento, null, null, true, "Firmado",
            DestinatarioRequisito.Todos, TiposContratacion.Todos, [], AmbitoDocumentoRequisito.EspecificoCentro));
        _plantilla = new(OrigenPlantilla.Externa, "Declaración", AmbitoAplicacion.Trabajador, FormatoOrigenPlantilla.PdfVisual,
            _tipo.Id, centroId: _centro.CentroId);
        _version = new(_plantilla.Id, 1, "original.pdf", new string('A', 64));
        _nombre = new(_version.Id, TipoElementoPlantilla.Texto, 1, 10, 10, 100, 15, "Nombre", FuenteDatoPlantilla.TrabajadorNombreCompleto);
        _version.EstablecerElementos([_nombre]);
        _version.Confirmar(_usuario, _ahora);
        _plantilla.EstablecerVersionActual(_version.Id);
    }

    private PublicacionFormularioCentro Publicar(string idioma = "es-ES") =>
        PublicacionFormularioCentro.Publicar(_centro, _requisito.Id, _tipo, _plantilla, _version,
            idioma, [], [_nombre.Id], 10, 20, _usuario, _ahora);

    [Fact]
    public void La_retirada_es_irreversible_y_solo_afecta_a_la_publicacion_elegida()
    {
        var castellano = Publicar();
        var catalan = Publicar("ca");
        castellano.Idioma.Should().Be("es-es");
        castellano.HuellaSha256.Should().Be(new string('a', 64));
        castellano.Columnas[0] = Guid.Empty;
        castellano.Columnas.Should().Equal(_nombre.Id);
        Assert.Throws<ArgumentException>(() => castellano.Retirar(_usuario, _ahora.AddSeconds(-1)));
        castellano.Retirar(_usuario, _ahora);
        castellano.SigueVigente(_centro, _tipo, _plantilla, _version).Should().BeFalse();
        Assert.Throws<InvalidOperationException>(() => castellano.Retirar(_usuario, _ahora));
        catalan.SigueVigente(_centro, _tipo, _plantilla, _version).Should().BeTrue();
    }

    [Theory]
    [InlineData("otraVersion")]
    [InlineData("retirada")]
    [InlineData("archivada")]
    public void Una_publicacion_deja_de_ser_utilizable_si_cambia_su_origen(string cambio)
    {
        var publicacion = Publicar();
        switch (cambio)
        {
            case "otraVersion": _plantilla.EstablecerVersionActual(Guid.NewGuid()); break;
            case "retirada": _centro.RetirarRequisito(_requisito.Id); break;
            case "archivada": _plantilla.Archivar(); break;
        }
        publicacion.SigueVigente(_centro, _tipo, _plantilla, _version).Should().BeFalse();
        Assert.Throws<InvalidOperationException>(() => Publicar());
    }

    [Theory]
    [InlineData("../es")]
    [InlineData("es--ES")]
    [InlineData("")]
    [InlineData("es ")]
    public void El_idioma_es_una_clave_y_no_una_ruta(string idioma) =>
        Assert.ThrowsAny<ArgumentException>(() => Publicar(idioma));

    [Fact]
    public void La_publicacion_no_permite_una_fuente_que_el_Tenant_TEC_no_deba_leer()
    {
        foreach (var fuente in new FuenteDatoPlantilla?[] { null, FuenteDatoPlantilla.ClienteCif, FuenteDatoPlantilla.EmpresaContactoCae })
        {
            var version = new PlantillaDocumentoVersion(_plantilla.Id, 2, "otra.pdf", new string('b', 64));
            version.EstablecerElementos([new PlantillaElemento(version.Id, TipoElementoPlantilla.Texto,
                1, 10, 10, 100, 15, "Dato", fuente)]);
            version.Confirmar(_usuario, _ahora);
            _plantilla.EstablecerVersionActual(version.Id);
            Assert.Throws<InvalidOperationException>(() => PublicacionFormularioCentro.Publicar(_centro, _requisito.Id,
                _tipo, _plantilla, version, "es", [], [], null, null, _usuario, _ahora));
        }
    }

    [Fact]
    public void Se_rechazan_los_campos_de_otra_version_y_las_filas_solapadas()
    {
        foreach (var (id, paso) in new[] { (Guid.NewGuid(), 20d), (_nombre.Id, 10d), (_nombre.Id, double.NaN) })
            Assert.Throws<InvalidOperationException>(() => PublicacionFormularioCentro.Publicar(_centro, _requisito.Id,
                _tipo, _plantilla, _version, "es", [], [id], 5, paso, _usuario, _ahora));
    }
}
