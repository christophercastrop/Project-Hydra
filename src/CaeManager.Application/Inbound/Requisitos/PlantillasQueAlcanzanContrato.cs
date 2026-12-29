using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.Requisitos.Queries;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Requisitos;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.Requisitos;

/// <summary>
/// Las plantillas que alcanzan a un contrato de acceso: una plantilla activa, la de su Centro, la de exigencias de su Cliente
/// empresarial, la de una de sus Actividades o la de uno de sus riesgos Validados. Es la única definición de ese criterio en
/// Application: la usan el recuento de usos (<see cref="PorContratoAsync"/>), los ajustes de requisito y el «No aplica»
/// (B-16), con <see cref="FiltrarAsync"/>, y la resolución por
/// capas de la aptitud (<c>ValoradorRequisitoInbound</c>), con <see cref="Filtrar"/> y <see cref="Alcanza"/>. Lo que cambia entre
/// ellos no es el criterio, sino qué Actividades del contrato le pasan: <see cref="FiltrarAsync"/> descarta solo la anulada, porque
/// no vale ningún día, y cuenta una cerrada con último día o una que aún no ha empezado en cualquier fecha; la aptitud pasa solo las
/// que cuentan en el día valorado (<c>ValoradorRequisitoInbound.ActividadCuentaEn</c>, L3 de B15b-5).
/// </summary>
internal static class PlantillasQueAlcanzanContrato
{
    /// <summary>Solo para el Trabajador de la lectura autorizada. Los riesgos del Perfil no requieren
    /// validación previa y nunca sustituyen a los riesgos validados del contrato.</summary>
    internal static IQueryable<PlantillaRequisitos> Individuales(
        IQueryable<PlantillaRequisitos> plantillas, PerfilLeidoParaSimulacion perfil)
    {
        var actividades = perfil.ActividadIds.ToArray();
        var riesgos = perfil.RiesgoIds.ToArray();
        return plantillas.Where(p => p.TenantId == perfil.TenantTceId && p.Activa && !p.EstaEliminado
            && (p.Tipo == TipoPlantillaRequisitos.PorPuesto && p.PuestoId == perfil.PuestoId
                || p.Tipo == TipoPlantillaRequisitos.PorActividad && p.ActividadId.HasValue && actividades.Contains(p.ActividadId.Value)
                || p.Tipo == TipoPlantillaRequisitos.PorRiesgo && p.RiesgoId.HasValue && riesgos.Contains(p.RiesgoId.Value)));
    }

    /// <summary>
    /// Filtra <paramref name="plantillas"/> a las que alcanzan a <paramref name="contrato"/>. No aplica la visibilidad: quien
    /// llama pasa ya las plantillas que quien escribe ve (<see cref="PlantillaRequisitosAutorizacion.AplicarA"/>).
    /// </summary>
    public static async Task<IQueryable<PlantillaRequisitos>> FiltrarAsync(
        IQueryable<PlantillaRequisitos> plantillas, IContratosAccesoQueryContext contratosContext, ContratoAcceso contrato,
        CancellationToken cancellationToken)
    {
        var actividadIds = await ActividadesNoAnuladas(contratosContext)
            .Where(a => a.ContratoAccesoId == contrato.Id)
            .Select(a => a.ActividadId)
            .ToListAsync(cancellationToken);
        var riesgoIds = await RiesgosValidados(contratosContext)
            .Where(r => r.ContratoAccesoId == contrato.Id)
            .Select(r => r.RiesgoId)
            .ToListAsync(cancellationToken);
        return Filtrar(plantillas, [contrato.CentroId], [contrato.ClienteEmpresarialId], actividadIds, riesgoIds);
    }

    private static IQueryable<ActividadContrato> ActividadesNoAnuladas(IContratosAccesoQueryContext contexto) =>
        contexto.ActividadesContrato.Where(a => !(a.CerradaEnUtc != null && a.VigenteHasta == null));

    private static IQueryable<RiesgoContrato> RiesgosValidados(IContratosAccesoQueryContext contexto) =>
        contexto.RiesgosContrato.Where(r => r.Validado);

    /// <summary>El criterio de FiltrarAsync en lote para las plantillas y los contratos visibles del listado.</summary>
    public static async Task<Dictionary<Guid, Guid[]>> PorContratoAsync(
        IContratosAccesoQueryContext contexto, IReadOnlyList<ContratoAcceso> contratos,
        IReadOnlyCollection<PlantillaRequisitosResumenDto> plantillas, CancellationToken cancellationToken)
    {
        var ids = contratos.Select(c => c.Id).ToList();
        var actividades = (await ActividadesNoAnuladas(contexto)
            .Where(a => ids.Contains(a.ContratoAccesoId))
            .Select(a => new { a.ContratoAccesoId, a.ActividadId })
            .Distinct().ToListAsync(cancellationToken)).ToLookup(a => a.ContratoAccesoId, a => a.ActividadId);
        var riesgos = (await RiesgosValidados(contexto)
            .Where(r => ids.Contains(r.ContratoAccesoId))
            .Select(r => new { r.ContratoAccesoId, r.RiesgoId })
            .Distinct().ToListAsync(cancellationToken)).ToLookup(r => r.ContratoAccesoId, r => r.RiesgoId);

        var activas = plantillas.Where(p => p.Activa).ToList();
        return contratos.ToDictionary(c => c.Id, c =>
        {
            var actividadIds = actividades[c.Id].ToHashSet();
            var riesgoIds = riesgos[c.Id].ToHashSet();
            return activas.Where(p => (p.Tipo != TipoPlantillaRequisitos.DeCentro || p.ReferenciaId == c.CentroId)
                    && Alcanza(p.Tipo, p.ReferenciaId, p.ReferenciaId, p.ReferenciaId, c.ClienteEmpresarialId, actividadIds, riesgoIds))
                .Select(p => p.Id).Distinct().ToArray();
        });
    }

    /// <summary>
    /// Filtra <paramref name="plantillas"/> a las activas que alcanzan a algún contrato de los Centros
    /// <paramref name="centroIds"/>: las de esos Centros, la de exigencias de uno de sus Clientes empresariales, la de una de sus
    /// Actividades o la de uno de sus riesgos Validados. Con un solo contrato es exactamente lo que le alcanza; con varios es la
    /// unión. Se reparte después por Centro y con <see cref="Alcanza"/>. No aplica la visibilidad.
    /// Con <paramref name="conRetiradas"/>, también las que ya no están activas.
    /// </summary>
    public static IQueryable<PlantillaRequisitos> Filtrar(
        IQueryable<PlantillaRequisitos> plantillas, List<Guid> centroIds, List<Guid> clienteEmpresarialIds, List<Guid> actividadIds,
        List<Guid> riesgoIdsValidados, bool conRetiradas = false) =>
        plantillas
            .Where(p => (conRetiradas || p.Activa)
                && (p.Tipo == TipoPlantillaRequisitos.DeCentro && p.CentroId != null && centroIds.Contains(p.CentroId.Value)
                    || p.Tipo == TipoPlantillaRequisitos.ExigenciasClienteEmpresarial
                    && p.ClienteEmpresarialId != null && clienteEmpresarialIds.Contains(p.ClienteEmpresarialId.Value)
                    || p.Tipo == TipoPlantillaRequisitos.PorActividad && p.ActividadId != null && actividadIds.Contains(p.ActividadId.Value)
                    || p.Tipo == TipoPlantillaRequisitos.PorRiesgo && p.RiesgoId != null
                    && riesgoIdsValidados.Contains(p.RiesgoId.Value)));

    /// <summary>
    /// De una plantilla activa ya acotada al Centro del contrato, si le alcanza por el
    /// Cliente empresarial, las Actividades y los riesgos Validados de ese contrato.
    /// </summary>
    public static bool Alcanza(
        TipoPlantillaRequisitos tipo, Guid? clienteEmpresarialId, Guid? actividadId, Guid? riesgoId,
        Guid clienteEmpresarialDelContrato, IReadOnlyCollection<Guid> actividadIdsDelContrato,
        IReadOnlyCollection<Guid> riesgoIdsValidadosDelContrato) => tipo switch
        {
            TipoPlantillaRequisitos.DeCentro => true,
            TipoPlantillaRequisitos.PorPuesto => false,
            TipoPlantillaRequisitos.ExigenciasClienteEmpresarial => clienteEmpresarialId == clienteEmpresarialDelContrato,
            TipoPlantillaRequisitos.PorActividad => actividadId is { } actividad && actividadIdsDelContrato.Contains(actividad),
            TipoPlantillaRequisitos.PorRiesgo => riesgoId is { } riesgo && riesgoIdsValidadosDelContrato.Contains(riesgo),
            _ => false,
        };
}
