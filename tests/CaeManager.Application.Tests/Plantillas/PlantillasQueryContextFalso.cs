using CaeManager.Application.Plantillas;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Plantillas;

namespace CaeManager.Application.Tests.Plantillas;

public class PlantillasQueryContextFalso : IPlantillasQueryContext
{
    public List<PlantillaDocumento> ListaPlantillasDocumento { get; } = [];
    public List<PlantillaDocumentoVersion> ListaPlantillasDocumentoVersion { get; } = [];
    public List<PlantillaElemento> ListaPlantillasElemento { get; } = [];
    public List<ConocimientoDeteccionCampo> ListaConocimientosDeteccionCampo { get; } = [];
    public List<DocumentoGenerado> ListaDocumentosGenerados { get; } = [];
    public List<LoteGeneracionDocumento> ListaLotesGeneracionDocumento { get; } = [];
    public List<ItemGeneracionDocumento> ListaItemsGeneracionDocumento { get; } = [];

    /// <summary>Cuántas consultas se han abierto sobre cualquiera de las colecciones de este contexto.</summary>
    public int Lecturas { get; private set; }

    private TestAsyncQueryable<T> Leer<T>(List<T> lista)
    {
        Lecturas++;
        return new TestAsyncQueryable<T>(lista.AsQueryable());
    }

    public IQueryable<PlantillaDocumento> PlantillasDocumento => Leer(ListaPlantillasDocumento);
    public IQueryable<PlantillaDocumentoVersion> PlantillasDocumentoVersion => Leer(ListaPlantillasDocumentoVersion);
    public IQueryable<PlantillaElemento> PlantillasElemento => Leer(ListaPlantillasElemento);
    public IQueryable<ConocimientoDeteccionCampo> ConocimientosDeteccionCampo => Leer(ListaConocimientosDeteccionCampo);
    public IQueryable<DocumentoGenerado> DocumentosGenerados => Leer(ListaDocumentosGenerados);
    public IQueryable<LoteGeneracionDocumento> LotesGeneracionDocumento => Leer(ListaLotesGeneracionDocumento);
    /// <summary>
    /// Se llama justo antes de cada lectura de <see cref="ItemsGeneracionDocumento"/> con su número de orden (1, 2...),
    /// para simular otro circuito que cambia los ítems entre dos lecturas del mismo handler (intercalado TOCTOU).
    /// </summary>
    public Action<int>? AntesDeLeerItems { get; set; }

    private int _lecturasDeItems;

    public IQueryable<ItemGeneracionDocumento> ItemsGeneracionDocumento
    {
        get
        {
            AntesDeLeerItems?.Invoke(++_lecturasDeItems);
            return Leer(ListaItemsGeneracionDocumento);
        }
    }

    public Guid ConFirmaObligatoria(RolFirmantePlantilla rol = RolFirmantePlantilla.Trabajador)
    {
        var version = AgregarExterna([FuenteDatoPlantilla.TrabajadorDni]);
        ListaPlantillasElemento.RemoveAll(e => e.PlantillaDocumentoVersionId == version && e.Tipo == TipoElementoPlantilla.Firma);
        ListaPlantillasElemento.Add(new PlantillaElemento(
            version, TipoElementoPlantilla.Firma, 1, 0, 0, 10, 10, "Firma", obligatorio: true, rolFirmante: rol));
        return version;
    }

    /// <summary>Una plantilla con una versión cuyos campos salen de <paramref name="fuentes"/>. Devuelve la versión.</summary>
    public Guid AgregarExterna(
        FuenteDatoPlantilla[] fuentes, Guid? centroId = null, Guid? clienteId = null, OrigenPlantilla origen = OrigenPlantilla.Externa)
    {
        var plantilla = new PlantillaDocumento(
            origen, "Entrega de EPI", AmbitoAplicacion.Trabajador, FormatoOrigenPlantilla.PdfConCampos, Guid.NewGuid(), centroId: centroId, clienteId: clienteId);
        var version = new PlantillaDocumentoVersion(plantilla.Id, 1, "plantilla.pdf", new string('a', 64));
        ListaPlantillasDocumento.Add(plantilla);
        ListaPlantillasDocumentoVersion.Add(version);
        ListaPlantillasElemento.AddRange(fuentes.Select(fuente => new PlantillaElemento(
            version.Id, TipoElementoPlantilla.Texto, 1, 0, 0, 10, 10, fuente.ToString(), fuente,
            valorConstante: fuente == FuenteDatoPlantilla.Constante ? "Conforme" : null)));
        ListaPlantillasElemento.Add(new PlantillaElemento(
            version.Id, TipoElementoPlantilla.Firma, 1, 0, 0, 10, 10, "Firma", rolFirmante: Enum.GetValues<RolFirmantePlantilla>()[0]));
        return version.Id;
    }
}
