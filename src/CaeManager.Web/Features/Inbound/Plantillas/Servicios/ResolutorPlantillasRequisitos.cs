using CaeManager.Application.Centros.Queries.ObtenerCentrosParaSelector;
using CaeManager.Application.Inbound.CatalogoBase.Queries;
using CaeManager.Application.Inbound.ContratosAcceso.Queries;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratosAcceso;
using CaeManager.Application.Inbound.Requisitos.Queries;
using CaeManager.Application.TiposDocumento.Queries.ObtenerTiposDocumento;
using CaeManager.Domain.Inbound.Requisitos;
using MediatR;

namespace CaeManager.Web.Features.Inbound.Plantillas.Servicios;

/// <summary>
/// Los nombres que el DTO de una plantilla no trae (solo lleva identificadores): la Actividad y el riesgo del catálogo base,
/// el Centro y el Cliente empresarial del Tenant TCE, y el tipo de documento de cada requisito. Un nombre ausente significa
/// «la Query de origen no lo devolvió al usuario»: la pantalla lo dice, no lo inventa.
/// </summary>
public sealed record ReferenciasPlantillas(
    IReadOnlyDictionary<Guid, string> Actividades,
    IReadOnlyDictionary<Guid, string> Riesgos,
    IReadOnlyDictionary<Guid, string> Centros,
    IReadOnlyDictionary<Guid, string> Clientes,
    IReadOnlyDictionary<Guid, TipoDocumentoListaDto> Tipos,
    IReadOnlySet<Guid>? TiposParaAlta = null)
{
    /// <summary>
    /// Los tipos que el dominio admite en un requisito nuevo: no archivados (<c>ParaAltaNueva</c>) y de ámbito Empresa,
    /// Trabajador o Vehículo (los de Cliente y Proyecto no se piden en un contrato de acceso). Nulo = sin dato: se ofrecen todos.
    /// </summary>
    public bool AdmiteAlta(TipoDocumentoListaDto tipo) =>
        (TiposParaAlta is null || TiposParaAlta.Contains(tipo.Id))
        && tipo.AmbitoAplicacion is Domain.Documentos.AmbitoAplicacion.Empresa or Domain.Documentos.AmbitoAplicacion.Trabajador or Domain.Documentos.AmbitoAplicacion.Vehiculo;

    public string? NombreDe(TipoPlantillaRequisitos tipo, Guid referenciaId)
    {
        var origen = tipo switch
        {
            TipoPlantillaRequisitos.PorActividad => Actividades,
            TipoPlantillaRequisitos.PorRiesgo => Riesgos,
            TipoPlantillaRequisitos.DeCentro => Centros,
            _ => Clientes,
        };
        return origen.GetValueOrDefault(referenciaId);
    }

    public IReadOnlyDictionary<Guid, string> OpcionesDe(TipoPlantillaRequisitos tipo) => tipo switch
    {
        TipoPlantillaRequisitos.PorActividad => Actividades,
        TipoPlantillaRequisitos.PorRiesgo => Riesgos,
        TipoPlantillaRequisitos.DeCentro => Centros,
        _ => Clientes,
    };
}

/// <summary>
/// Lee las referencias con las Queries que ya existen y con su autorización (<see cref="ObtenerCatalogoBaseQuery"/>,
/// <see cref="ObtenerCentrosParaSelectorQuery"/> y <see cref="ObtenerTiposDocumentoQuery"/>). No hay una lectura propia de
/// Clientes empresariales: aquí se sacan de los Centros que el usuario ve, así que un Cliente empresarial sin Centros visibles
/// no tiene nombre en esta lectura (limitación declarada, no diseño). Los que se ofrecen en el alta de una plantilla no salen
/// de aquí: los da <see cref="ObtenerPlantillasRequisitosQuery"/> con el predicado de <c>CrearPlantillaRequisitosCommand</c>.
/// </summary>
public sealed class ResolutorPlantillasRequisitos(IMediator mediator)
{
    public async Task<ReferenciasPlantillas> CargarAsync(CancellationToken cancellationToken = default)
    {
        // Una a una y sin paralelismo: las Queries comparten el contexto de datos del ámbito.
        var catalogo = await mediator.Send(new ObtenerCatalogoBaseQuery(), cancellationToken);
        var centros = await mediator.Send(new ObtenerCentrosParaSelectorQuery(), cancellationToken);
        var tipos = await mediator.Send(new ObtenerTiposDocumentoQuery(), cancellationToken);
        var tiposParaAlta = await mediator.Send(new ObtenerTiposDocumentoQuery(ParaAltaNueva: true), cancellationToken);

        var clientes = new Dictionary<Guid, string>();
        foreach (var centro in centros.Where(c => c.ClienteEmpresarialId != Guid.Empty))
            clientes.TryAdd(centro.ClienteEmpresarialId, centro.ClienteRazonSocial);

        return new ReferenciasPlantillas(
            catalogo.Actividades.ToDictionary(a => a.Id, a => a.Nombre),
            catalogo.Riesgos.ToDictionary(r => r.Id, r => r.Nombre),
            centros.GroupBy(c => c.Id).ToDictionary(g => g.Key, g => g.First().Nombre),
            clientes,
            tipos.GroupBy(t => t.Id).ToDictionary(g => g.Key, g => g.First()),
            tiposParaAlta.Select(t => t.Id).ToHashSet());
    }
}

/// <summary>Contratos de acceso visibles que usan cada plantilla del listado.</summary>
public interface IUsoDePlantillasRequisitos
{
    /// <summary>Una plantilla ausente del resultado significa «sin dato», no cero.</summary>
    Task<IReadOnlyDictionary<Guid, int>> ContratosPorPlantillaAsync(
        IReadOnlyCollection<PlantillaRequisitosResumenDto> plantillas, CancellationToken cancellationToken = default);
}

public sealed class UsoDePlantillasRequisitos(IMediator mediator) : IUsoDePlantillasRequisitos
{
    public async Task<IReadOnlyDictionary<Guid, int>> ContratosPorPlantillaAsync(
        IReadOnlyCollection<PlantillaRequisitosResumenDto> plantillas, CancellationToken cancellationToken = default)
    {
        if (plantillas.Count == 0)
            return new Dictionary<Guid, int>();

        IReadOnlyList<ContratoAccesoDto> contratos;
        try
        {
            contratos = await mediator.Send(new ObtenerContratosAccesoQuery { Plantillas = plantillas }, cancellationToken);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Una lectura de contratos fallida deja el listado de plantillas disponible y sin cifras.
            return new Dictionary<Guid, int>();
        }

        if (contratos.Any(c => c.PlantillaIds is null))
            return new Dictionary<Guid, int>();

        var usos = plantillas.Select(p => p.Id).Distinct().ToDictionary(id => id, _ => 0);
        var pares = contratos.SelectMany(c => c.PlantillaIds!.Select(id => (ContratoId: c.Id, PlantillaId: id)));
        foreach (var par in pares.Distinct())
            usos[par.PlantillaId]++;
        return usos;
    }
}

public sealed class UsoDePlantillasRequisitosNoDisponible : IUsoDePlantillasRequisitos
{
    public Task<IReadOnlyDictionary<Guid, int>> ContratosPorPlantillaAsync(
        IReadOnlyCollection<PlantillaRequisitosResumenDto> plantillas, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyDictionary<Guid, int>>(new Dictionary<Guid, int>());
}
