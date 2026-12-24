using CaeManager.Application.Plantillas.Queries.ObtenerLotesEnCursoDeVersion;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Proyectos;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Plantillas;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Plantillas;

/// <summary>Los lotes que la pantalla ofrece continuar: los de esa versión con pendientes, y solo si se ven enteros.</summary>
public class ObtenerLotesEnCursoDeVersionQueryHandlerTests
{
    private static readonly DateTime Ayer = new(2026, 12, 23, 9, 0, 0, DateTimeKind.Utc);

    private readonly PlantillasQueryContextFalso _contexto = new();
    private readonly PlantillaDocumentoVersion _version;

    public ObtenerLotesEnCursoDeVersionQueryHandlerTests()
    {
        var plantilla = new PlantillaDocumento(
            OrigenPlantilla.Externa, "Ficha de riesgos", AmbitoAplicacion.Trabajador, FormatoOrigenPlantilla.PdfVisual, Guid.NewGuid());
        _version = new PlantillaDocumentoVersion(plantilla.Id, 1, "url.pdf", new string('a', 64));
        _contexto.ListaPlantillasDocumento.Add(plantilla);
        _contexto.ListaPlantillasDocumentoVersion.Add(_version);
    }

    private LoteGeneracionDocumento Lote(Guid versionId, DateTime creado, params ItemDePrueba[] items)
    {
        var lote = new LoteGeneracionDocumento(versionId, items.Length, Guid.NewGuid(), creado);
        _contexto.ListaLotesGeneracionDocumento.Add(lote);
        foreach (var dato in items)
        {
            var item = new ItemGeneracionDocumento(lote.Id, dato.TrabajadorId);
            if (dato.Generado)
            {
                item.MarcarCompletado(Guid.NewGuid());
                lote.RegistrarItemCompletado(creado);
            }

            _contexto.ListaItemsGeneracionDocumento.Add(item);
        }

        return lote;
    }

    private sealed record ItemDePrueba(Guid TrabajadorId, bool Generado = false);

    private static ItemDePrueba Pendiente(Guid? trabajadorId = null) => new(trabajadorId ?? Guid.NewGuid());

    private static ItemDePrueba Generado(Guid? trabajadorId = null) => new(trabajadorId ?? Guid.NewGuid(), Generado: true);

    private Task<IReadOnlyList<LoteEnCursoDto>> ConsultarAsync(AlcanceDatosServiceFalso? alcance = null) =>
        new ObtenerLotesEnCursoDeVersionQueryHandler(
                _contexto, new DocumentosQueryContextFalso(), new ProyectosQueryContextFalso(), alcance ?? new AlcanceDatosServiceFalso())
            .Handle(new ObtenerLotesEnCursoDeVersionQuery(_version.Id), CancellationToken.None);

    [Fact]
    public async Task Devuelve_los_lotes_de_la_version_con_pendientes_y_los_mas_recientes_primero()
    {
        var antiguo = Lote(_version.Id, Ayer, Generado(), Pendiente(), Pendiente());
        var reciente = Lote(_version.Id, Ayer.AddHours(2), Pendiente());
        Lote(_version.Id, Ayer.AddHours(3), Generado());
        Lote(Guid.NewGuid(), Ayer.AddHours(4), Pendiente());

        var lotes = await ConsultarAsync();

        lotes.Should().Equal(
            new LoteEnCursoDto(reciente.Id, Ayer.AddHours(2), 1, 1),
            new LoteEnCursoDto(antiguo.Id, Ayer, 3, 2));
    }

    [Fact]
    public async Task Un_Gestor_CAE_solo_recibe_los_lotes_cuyos_Trabajadores_ve_todos()
    {
        var (visible, oculto) = (Guid.NewGuid(), Guid.NewGuid());
        var entero = Lote(_version.Id, Ayer, Pendiente(visible));
        Lote(_version.Id, Ayer.AddHours(1), Pendiente(visible), Pendiente(oculto));

        var lotes = await ConsultarAsync(new AlcanceDatosServiceFalso(tieneAccesoTotal: false, trabajadorIdsVisibles: [visible]));

        lotes.Should().ContainSingle().Which.LoteId.Should().Be(entero.Id);
    }

    [Fact]
    public async Task Un_lote_con_un_documento_generado_que_no_se_ve_no_se_ofrece()
    {
        var (uno, dos) = (Guid.NewGuid(), Guid.NewGuid());
        var entero = Lote(_version.Id, Ayer, Pendiente(uno));
        Lote(_version.Id, Ayer.AddHours(1), Generado(uno), Pendiente(dos));

        var lotes = await ConsultarAsync(new AlcanceDatosServiceFalso(tieneAccesoTotal: false, trabajadorIdsVisibles: [uno, dos]));

        lotes.Should().ContainSingle().Which.LoteId.Should().Be(entero.Id);
    }
}
