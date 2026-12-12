using CaeManager.Application.Inbound.Requisitos.Queries;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.TiposDocumento;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.Requisitos;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.Requisitos;

public class BuscarRequisitosParecidosQueryTests
{
    private readonly TiposDocumentoQueryContextFalso _tipos = new();
    private readonly CatalogoBaseQueryContextFalso _catalogo = new();

    [Fact]
    public async Task En_un_catalogo_grande_ordena_por_puntuacion_nombre_e_id_y_corta_en_diez()
    {
        for (var i = 0; i < 500; i++)
        {
            var tipo = Tipo($"Seguro de maquinaria {i}");
            _tipos.ListaTiposDocumento.Add(tipo);
            _tipos.ListaTiposDocumentoAlias.Add(new TipoDocumentoAlias(tipo.Id, $"Póliza {i}"));
        }

        var parciales = Enumerable.Range(1, 8).Select(i => Tipo($"Formación en prevención sector {i}")).ToArray();
        _tipos.ListaTiposDocumento.AddRange(parciales.Reverse());
        var archivado = Tipo("Formación en prevención");
        archivado.Archivar(null);
        _tipos.ListaTiposDocumento.Add(archivado);
        _catalogo.Requisitos.Add(new RequisitoBase("pendiente", "Formación en prevención", "Fundamento",
            NivelExigencia.N1, pendienteRevisionLegal: true));

        var porAlias = Tipo("Curso inicial");
        _tipos.ListaTiposDocumento.Add(porAlias);
        _tipos.ListaTiposDocumentoAlias.Add(new TipoDocumentoAlias(porAlias.Id, "Prevención"));
        _tipos.ListaTiposDocumentoAlias.Add(new TipoDocumentoAlias(porAlias.Id, "Formación en prevención"));
        var porNombre = new RequisitoBase("formacion", "Formación en prevención", "Fundamento", NivelExigencia.N1);
        _catalogo.Requisitos.Add(porNombre);

        // El mismo nombre en dos ámbitos. El orden de entrada es el inverso del desempate por Id.
        var iguales = new[] { Tipo("Formación"), Tipo("Formación", AmbitoAplicacion.Trabajador) }
            .OrderBy(t => t.Id).ToArray();
        _tipos.ListaTiposDocumento.AddRange(iguales.Reverse());

        var resultado = await BuscarAsync();

        var esperados = new List<RequisitoParecidoDto>
        {
            new(OrigenSugerencia.TipoDocumentoDelTenant, porAlias.Id, porAlias.Nombre, "Formación en prevención", 1),
            new(OrigenSugerencia.CatalogoBase, porNombre.Id, porNombre.Nombre, porNombre.Nombre, 1),
        };
        esperados.AddRange(iguales.Select(t => Sugerencia(t, 0.9)));
        esperados.AddRange(parciales.Take(6).Select(t => Sugerencia(t, 0.9)));
        resultado.Should().Equal(esperados);
    }

    [Fact]
    public async Task Incluye_el_umbral_de_medio_punto_y_desempata_por_id_entre_ambitos()
    {
        var iguales = new[] { Tipo("Formación técnica"), Tipo("Formación técnica", AmbitoAplicacion.Trabajador) }
            .OrderBy(t => t.Id).ToArray();
        _tipos.ListaTiposDocumento.AddRange(iguales.Reverse());
        _tipos.ListaTiposDocumento.Add(Tipo("Seguro de maquinaria"));

        (await BuscarAsync()).Should().Equal(iguales.Select(t => Sugerencia(t, 0.5)));
        (await BuscarAsync(AmbitoAplicacion.Trabajador)).Should().Equal(
            Sugerencia(iguales.Single(t => t.AmbitoAplicacion == AmbitoAplicacion.Trabajador), 0.5));
    }

    private Task<IReadOnlyList<RequisitoParecidoDto>> BuscarAsync(AmbitoAplicacion? ambito = null) =>
        new BuscarRequisitosParecidosQueryHandler(_tipos, _catalogo, new AlcanceDatosServiceFalso(), new AutorizacionInboundQuePermite())
            .Handle(new("formacion prevencion", ambito), CancellationToken.None);

    private static TipoDocumento Tipo(string nombre, AmbitoAplicacion ambito = AmbitoAplicacion.Empresa) =>
        new(nombre, null, false, 0, ambito);

    private static RequisitoParecidoDto Sugerencia(TipoDocumento tipo, double puntuacion) =>
        new(OrigenSugerencia.TipoDocumentoDelTenant, tipo.Id, tipo.Nombre, tipo.Nombre, puntuacion);
}
