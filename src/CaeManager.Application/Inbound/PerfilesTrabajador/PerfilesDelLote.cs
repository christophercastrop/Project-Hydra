using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Requisitos;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.PerfilesTrabajador;

/// <summary>Solo pares ya visibles para el consumidor. La base vuelve a comprobar la asignación y el consentimiento.</summary>
public interface ILotePerfilesAsignados
{
    Task<IReadOnlyList<PerfilLeidoParaSimulacion>> LeerPerfilesAsync(
        (Guid Contrato, Guid Trabajador)[] pares, CancellationToken ct);
}

public sealed record PlantillaDeProceso(Guid ContratoId, Guid TrabajadorId, Guid PlantillaId);

public interface IPlantillasDeProceso
{
    Task<bool> EsProcesoAsync();
    Task<List<PlantillaDeProceso>> LeerPlantillasAsync((Guid Contrato, Guid Trabajador)[] pares, CancellationToken ct);
}

internal static class PerfilesDelLote
{
    internal static Task<bool> HayPlantillasIndividualesAsync(IQueryable<PlantillaRequisitos> plantillas, CancellationToken ct) =>
        plantillas.AsNoTracking().AnyAsync(p => p.Activa && !p.EstaEliminado
            && (p.PuestoId.HasValue || p.ActividadId.HasValue || p.RiesgoId.HasValue), ct);

    internal static async Task<Dictionary<(Guid Contrato, Guid Trabajador), IReadOnlyList<RequisitoEnCapa>>> CapasAsync(
        IPlantillasRequisitosQueryContext plantillas, IReadOnlyList<ContratoAcceso> contratos,
        IEnumerable<(Guid Contrato, Guid Trabajador)> sujetos, RequisitoPlantilla? propuesta, CancellationToken ct)
    {
        Dictionary<(Guid, Guid), IReadOnlyList<RequisitoEnCapa>> resultado = [];
        var porId = contratos.ToDictionary(c => c.Id);
        var pares = sujetos.Where(p => porId.ContainsKey(p.Contrato) && p.Trabajador != Guid.Empty).Distinct().ToArray();
        if (pares.Length == 0 || plantillas is not ILotePerfilesAsignados lector)
            return resultado;

        if (plantillas is IPlantillasDeProceso proceso && await proceso.EsProcesoAsync())
        {
            var filas = await proceso.LeerPlantillasAsync(pares, ct);
            if (filas.Count == 0)
                return resultado;
            var ids = filas.Select(f => f.PlantillaId).Distinct().ToArray();
            var porPlantilla = await plantillas.PlantillasRequisitos.AsNoTracking()
                .Where(p => p.Activa && ids.Contains(p.Id)).Include(p => p.Requisitos).ToDictionaryAsync(p => p.Id, ct);
            foreach (var grupo in filas.GroupBy(f => (f.ContratoId, f.TrabajadorId)))
            {
                var contrato = porId[grupo.Key.ContratoId];
                resultado.Add(grupo.Key, grupo.Select(f => porPlantilla[f.PlantillaId])
                    .Where(p => p.TenantId == contrato.TenantId)
                    .SelectMany(p => p.Requisitos.Where(r => r.Activo && r.TenantId == contrato.TenantId
                            && r.Entidad == EntidadRequisito.Trabajador)
                        .Select(r => new RequisitoEnCapa(r.HistorialEdiciones.ParaContrato(r, contrato.OrdenAltaRequisitos), p.Tipo)))
                    .ToList());
            }
            return resultado;
        }

        // Sin una plantilla individual aplicable, «Aptos hoy» tampoco necesita abrir
        // perfiles en el Tenant de origen. Cada lectura efectiva conserva su traza.
        if (!await HayPlantillasIndividualesAsync(plantillas.PlantillasRequisitos, ct))
            return resultado;

        var perfiles = await lector.LeerPerfilesAsync(pares, ct);
        if (perfiles.Count == 0)
            return resultado;

        var puestos = perfiles.Select(p => p.PuestoId).Distinct().ToArray();
        var actividades = perfiles.SelectMany(p => p.ActividadIds).Distinct().ToArray();
        var riesgos = perfiles.SelectMany(p => p.RiesgoIds).Distinct().ToArray();
        var candidatas = await plantillas.PlantillasRequisitos.AsNoTracking()
            .Where(p => p.Activa && !p.EstaEliminado
                && (p.PuestoId.HasValue && puestos.Contains(p.PuestoId.Value)
                    || p.ActividadId.HasValue && actividades.Contains(p.ActividadId.Value)
                    || p.RiesgoId.HasValue && riesgos.Contains(p.RiesgoId.Value)))
            .Include(p => p.Requisitos).ToListAsync(ct);
        var pedidos = pares.ToHashSet();
        foreach (var perfil in perfiles)
        {
            var clave = (perfil.ContratoAccesoId, perfil.TrabajadorId);
            if (!pedidos.Contains(clave) || porId[clave.ContratoAccesoId].TenantId != perfil.TenantTceId
                || perfil.TenantTecId == Guid.Empty || perfil.TenantTecId == perfil.TenantTceId)
                throw new InvalidOperationException("El Perfil no corresponde al contrato de acceso.");
            var contrato = porId[perfil.ContratoAccesoId];
            resultado.Add(clave, ResolucionRequisitosPorCapas.Individuales(perfil, contrato.OrdenAltaRequisitos, candidatas)
                .Select(c => propuesta is not null && propuesta.Id == c.Requisito.Id && propuesta.TenantId == contrato.TenantId
                    ? c with { Requisito = propuesta } : c).ToList());
        }
        return resultado;
    }
}
