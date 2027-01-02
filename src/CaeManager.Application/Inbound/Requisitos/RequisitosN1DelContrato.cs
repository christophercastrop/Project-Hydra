using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Requisitos;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.Requisitos;

/// <summary>Comprueba todas las capas del contrato autorizado sin exponer filas de otras carteras.</summary>
public static class RequisitosN1DelContrato
{
    internal static async Task<bool> RebajaAlIncluirAsync(
        IPlantillasRequisitosQueryContext plantillas, IContratosAccesoQueryContext contexto, ContratoAcceso contrato,
        Guid tipoId, AtributosInclusionRequisito atributos, CancellationToken ct)
    {
        var alcanzan = await PlantillasQueAlcanzanContrato.FiltrarAsync(plantillas.PlantillasRequisitos, contexto, contrato, ct);
        var filas = await plantillas.RequisitosPlantilla
            .Where(r => r.Activo && r.TipoDocumentoId == tipoId && r.NivelOrigen == NivelExigencia.N1)
            .Join(alcanzan, r => r.PlantillaId, p => p.Id, (r, _) => r).ToListAsync(ct);
        return filas.Any(r => !r.HistorialEdiciones.ParaContrato(r, contrato.OrdenAltaRequisitos).ConservaExigenciaN1(atributos));
    }

    public static async Task<bool> RebajaAlProrrogarAsync(
        IPlantillasRequisitosQueryContext plantillas, IContratosAccesoQueryContext contexto, ContratoAcceso contrato,
        AjusteRequisitoContrato ajuste, CancellationToken ct)
    {
        if (ajuste.Clase == ClaseAjusteRequisito.Incluir)
        {
            var atributos = new AtributosInclusionRequisito(ajuste.ModoVigencia!.Value, ajuste.VigenciaMeses,
                ajuste.ToleranciaDias, ajuste.BloqueaAcceso!.Value, ajuste.TiposContratacion!.Value,
                ajuste.BloqueaPago!.Value, ajuste.Criterio, ajuste.AmbitoDocumento!.Value);
            return await RebajaAlIncluirAsync(plantillas, contexto, contrato, ajuste.TipoDocumentoId!.Value, atributos, ct);
        }

        var fila = await plantillas.RequisitosPlantilla.FirstOrDefaultAsync(r => r.Id == ajuste.RequisitoId && r.Activo, ct);
        if (fila is null)
            return ajuste.NivelOrigenRequisito == NivelExigencia.N1;
        var vigente = fila.HistorialEdiciones.ParaContrato(fila, contrato.OrdenAltaRequisitos);
        return ajuste.RebajaN1(vigente);
    }
}
