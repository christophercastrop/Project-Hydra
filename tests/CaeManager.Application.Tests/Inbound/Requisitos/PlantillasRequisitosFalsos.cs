using CaeManager.Application.Inbound.CatalogoBase;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.Tests.Inbound.ContratosAcceso;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.Requisitos;

namespace CaeManager.Application.Tests.Inbound.Requisitos;

public class PlantillaRequisitosRepositorioFalso : IPlantillaRequisitosRepository
{
    public List<PlantillaRequisitos> Plantillas { get; } = [];

    public Task<bool> BloquearAltaPropiaAsync(PlantillaRequisitos plantilla, bool conPrevia, CancellationToken cancellationToken) =>
        Task.FromResult(Plantillas.Contains(plantilla));

    public Task<PlantillaRequisitos?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        Task.FromResult(Plantillas.FirstOrDefault(p => p.Id == id));

    public ContratosAccesoQueryContextFalso Contratos { get; } = new();

    public Task<bool> HayContratosAbiertosAsync(PlantillaRequisitos plantilla, DateOnly hoy, CancellationToken cancellationToken) =>
        Task.FromResult(ContratosDePlantilla.Abiertos(Contratos, plantilla, hoy).Any());

    public Task<bool> ExisteActivaAsync(TipoPlantillaRequisitos tipo, Guid referenciaId, CancellationToken cancellationToken = default) =>
        Task.FromResult(Plantillas.Any(p => p.Activa && p.Tipo == tipo
            && (p.ActividadId ?? p.RiesgoId ?? p.CentroId ?? p.ClienteEmpresarialId ?? p.PuestoId) == referenciaId));

    public void Agregar(PlantillaRequisitos plantilla) => Plantillas.Add(plantilla);
}

public class PlantillasRequisitosQueryContextFalso(PlantillaRequisitosRepositorioFalso repositorio) : IPlantillasRequisitosQueryContext
{
    public IQueryable<PlantillaRequisitos> PlantillasRequisitos =>
        new TestAsyncQueryable<PlantillaRequisitos>(repositorio.Plantillas.AsQueryable());

    public IQueryable<RequisitoPlantilla> RequisitosPlantilla =>
        new TestAsyncQueryable<RequisitoPlantilla>(repositorio.Plantillas.SelectMany(p => p.Requisitos).AsQueryable());

    public List<ExcepcionRequisito> Excepciones { get; } = [];
    public List<EquivalenciaDocumental> Equivalencias { get; init; } = [];
    public IQueryable<Guid> TiposDocumentoArchivadosIds { get; init; } = Array.Empty<Guid>().AsQueryable();

    public IQueryable<ExcepcionRequisito> ExcepcionesRequisito => new TestAsyncQueryable<ExcepcionRequisito>(Excepciones.AsQueryable());

    public IQueryable<EquivalenciaDocumental> EquivalenciasDocumentales =>
        new TestAsyncQueryable<EquivalenciaDocumental>(Equivalencias.AsQueryable());

    public List<AjusteRequisitoContrato> Ajustes { get; init; } = [];

    public List<Domain.Inbound.EvidenciasInbound.RevalidacionRequisitoInbound> Revalidaciones { get; } = [];
    public IQueryable<Domain.Inbound.EvidenciasInbound.RevalidacionRequisitoInbound> RevalidacionesRequisito =>
        new TestAsyncQueryable<Domain.Inbound.EvidenciasInbound.RevalidacionRequisitoInbound>(Revalidaciones.AsQueryable());

    public IQueryable<AjusteRequisitoContrato> AjustesRequisitoContrato =>
        new TestAsyncQueryable<AjusteRequisitoContrato>(Ajustes.AsQueryable());

    public IQueryable<ValidacionMaterializadaInbound> ValidacionesMaterializadas(Guid[] contratos, Guid[]? evidencias = null) =>
        new TestAsyncQueryable<ValidacionMaterializadaInbound>(Array.Empty<ValidacionMaterializadaInbound>().AsQueryable());
}

public class CatalogoBaseQueryContextFalso : ICatalogoBaseQueryContext
{
    public List<PuestoCatalogo> Puestos { get; } = [];
    public List<ActividadCatalogo> Actividades { get; } = [];
    public List<RiesgoCatalogo> Riesgos { get; } = [];
    public List<RequisitoBase> Requisitos { get; } = [];

    public IQueryable<ActividadCatalogo> CatalogoActividades => new TestAsyncQueryable<ActividadCatalogo>(Actividades.AsQueryable());
    public IQueryable<CodigoOficialActividad> CatalogoActividadesCodigosOficiales =>
        new TestAsyncQueryable<CodigoOficialActividad>(Actividades.SelectMany(a => a.CodigosOficiales).AsQueryable());
    public IQueryable<RiesgoCatalogo> CatalogoRiesgos => new TestAsyncQueryable<RiesgoCatalogo>(Riesgos.AsQueryable());
    public IQueryable<RequisitoBase> CatalogoRequisitosBase => new TestAsyncQueryable<RequisitoBase>(Requisitos.AsQueryable());
    public IQueryable<ReglaRiesgoRequisito> CatalogoReglasRiesgoRequisito =>
        new TestAsyncQueryable<ReglaRiesgoRequisito>(Enumerable.Empty<ReglaRiesgoRequisito>().AsQueryable());
    public IQueryable<PuestoCatalogo> CatalogoPuestos =>
        new TestAsyncQueryable<PuestoCatalogo>(Puestos.AsQueryable());
    public IQueryable<ReglaPuestoRequisito> CatalogoReglasPuestoRequisito =>
        new TestAsyncQueryable<ReglaPuestoRequisito>(Enumerable.Empty<ReglaPuestoRequisito>().AsQueryable());
}

/// <summary>El reloj de las pruebas no es el del sistema: aquí se fija cuándo se añadió un requisito a su plantilla y, si ya existía al guardarse
/// esa fecha, desde cuándo cuenta.</summary>
internal static class AltaDeRequisito
{
    internal static RequisitoPlantilla AnadidoEl(this RequisitoPlantilla requisito, DateOnly dia, bool conocida = true, DateOnly? migrado = null)
    {
        DateTime? alta = DiaDeNegocio.EnUtc(dia, new TimeOnly(8, 0));
        typeof(RequisitoPlantilla).GetProperty(nameof(RequisitoPlantilla.CreadoEnUtc))!
            .SetValue(requisito, DiaDeNegocio.EnUtc(migrado ?? dia, new TimeOnly(8, 0)));
        typeof(RequisitoPlantilla).GetProperty(nameof(RequisitoPlantilla.AnadidoEnUtc))!.SetValue(requisito, conocida ? alta : null);
        return requisito;
    }
}
