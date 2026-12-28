using CaeManager.Application.Common;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Application.TiposDocumento.Commands.CrearTipoDocumento;
using CaeManager.Application.TiposDocumento.Commands.EditarTipoDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using FluentAssertions;

namespace CaeManager.Application.Tests.TiposDocumento;

/// <summary>Un catálogo no admite dos tipos cuyo nombre solo cambie en las mayúsculas o en los espacios exteriores.</summary>
public class NombreDeTipoDocumentoSinRepetirTests
{
    private readonly TipoDocumentoRepositorioFalso _repositorio = new();

    [Theory]
    [InlineData("EPI", false)]
    [InlineData("epi", false)]
    [InlineData(" Epi ", false)]
    [InlineData("Épi", true)]
    [InlineData("EPI 2", true)]
    public async Task Crear_no_admite_el_nombre_de_otro_tipo(string nombre, bool admite)
    {
        Agregar("EPI");

        var resultado = await new CrearTipoDocumentoCommandHandler(_repositorio, new TipoDocumentoCentroRepositorioFalso(),
                new CentrosQueryContextFalso(), new AlcanceDatosServiceFalso(), new UnitOfWorkFalso(),
                new CurrentUserServiceFalso(rol: "Administrador"), new InvalidadorAlcanceInerte())
            .Handle(new CrearTipoDocumentoCommand(nombre, null, false, 1, AmbitoAplicacion.Trabajador, RequisitoDocumental.No,
                NaturalezaJuridica.RequisitoCliente, null, null, null, null, null, [], null), CancellationToken.None);

        resultado.EsExitoso.Should().Be(admite);
        _repositorio.Tipos.Should().HaveCount(admite ? 2 : 1);
        if (!admite)
            resultado.Error.Codigo.Should().Be("TipoDocumento.NombreDuplicado");
    }

    [Fact]
    public async Task Editar_corrige_las_mayusculas_del_propio_tipo()
    {
        var tipo = Agregar("epi");

        (await EditarAsync(tipo, "EPI")).EsExitoso.Should().BeTrue();

        tipo.Nombre.Should().Be("EPI");
    }

    [Fact]
    public async Task Editar_no_admite_pasar_al_nombre_de_otro_tipo()
    {
        Agregar("EPI");
        var tipo = Agregar("Casco");

        (await EditarAsync(tipo, "epi")).Error.Codigo.Should().Be("TipoDocumento.NombreDuplicado");

        tipo.Nombre.Should().Be("Casco");
    }

    [Fact]
    public async Task Un_catalogo_que_ya_tenia_la_pareja_se_edita_y_se_arregla()
    {
        Agregar("EPI");
        var tipo = Agregar("epi");

        (await EditarAsync(tipo, "epi", orden: 7)).EsExitoso.Should().BeTrue("sin tocar el nombre se edita lo demás");
        (await EditarAsync(tipo, " epi ", orden: 7)).EsExitoso.Should().BeTrue("se guarda sin los espacios: es el mismo nombre");
        tipo.Orden.Should().Be(7);
        (await EditarAsync(tipo, "Epi")).EsFallido.Should().BeTrue("seguiría siendo el nombre del otro");
        (await EditarAsync(tipo, "Casco")).EsExitoso.Should().BeTrue();
    }

    private TipoDocumento Agregar(string nombre)
    {
        var tipo = new TipoDocumento(nombre, null, false, 1, AmbitoAplicacion.Trabajador);
        _repositorio.Agregar(tipo);
        return tipo;
    }

    private Task<Result> EditarAsync(TipoDocumento tipo, string nombre, int orden = 1) =>
        new EditarTipoDocumentoCommandHandler(_repositorio, new TipoDocumentoCentroRepositorioFalso(), new CentrosQueryContextFalso(),
                new AltaAcreditacionesPlataformaServiceFalso(), new AlcanceDatosServiceFalso(), new UnitOfWorkFalso(),
                new SerializacionAltasAcreditacionEmpresaFalsa(), new CurrentUserServiceFalso(rol: "Administrador"))
            .Handle(new EditarTipoDocumentoCommand(tipo.Id, nombre, null, false, orden, RequisitoDocumental.No,
                NaturalezaJuridica.RequisitoCliente, null, null, null, null, null, [], []), CancellationToken.None);
}
