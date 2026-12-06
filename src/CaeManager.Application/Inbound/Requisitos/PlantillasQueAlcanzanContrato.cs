using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Requisitos;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.Requisitos;

/// <summary>
/// Las plantillas que alcanzan a un contrato de acceso: una plantilla activa, la de su Centro, la de exigencias de su Cliente
/// empresarial, la de una de sus Actividades o la de uno de sus riesgos Validados. Una Actividad anulada no cuenta, porque no
/// vale ningún día; una cerrada con último día o una que aún no ha empezado sí, en cualquier fecha: a diferencia de la
/// selección de capas de la aptitud (<c>ValoradorRequisitoInbound.CapasPorContratoAsync</c> con <c>ActividadCuentaEn</c>, L3 de
/// B15b-5), no mira si la Actividad vale hoy. Lo usan los ajustes de requisito y el «No aplica» (B-16); la resolución por capas
/// conserva su propia copia (ver el atajo de abajo).
/// </summary>
internal static class PlantillasQueAlcanzanContrato
{
    /// <summary>
    /// Filtra <paramref name="plantillas"/> a las que alcanzan a <paramref name="contrato"/>. No aplica la visibilidad: quien
    /// llama pasa ya las plantillas que quien escribe ve (<see cref="PlantillaRequisitosAutorizacion.AplicarA"/>).
    /// </summary>
    public static async Task<IQueryable<PlantillaRequisitos>> FiltrarAsync(
        IQueryable<PlantillaRequisitos> plantillas, IContratosAccesoQueryContext contratosContext, ContratoAcceso contrato,
        CancellationToken cancellationToken)
    {
        var actividadIds = await contratosContext.ActividadesContrato
            .Where(a => a.ContratoAccesoId == contrato.Id && !(a.CerradaEnUtc != null && a.VigenteHasta == null))
            .Select(a => a.ActividadId)
            .ToListAsync(cancellationToken);
        var riesgoIds = await contratosContext.RiesgosContrato
            .Where(r => r.ContratoAccesoId == contrato.Id && r.Validado)
            .Select(r => r.RiesgoId)
            .ToListAsync(cancellationToken);
        var (centroId, clienteEmpresarialId) = (contrato.CentroId, contrato.ClienteEmpresarialId);
        // shortcut: ValoradorRequisitoInbound.CapasDeAsync conserva su propia copia de este criterio; pasa a usar esta cuando IN-43 permita tocarlo
        return plantillas
            .Where(p => p.Activa
                && (p.Tipo == TipoPlantillaRequisitos.DeCentro && p.CentroId == centroId
                    || p.Tipo == TipoPlantillaRequisitos.ExigenciasClienteEmpresarial && p.ClienteEmpresarialId == clienteEmpresarialId
                    || p.Tipo == TipoPlantillaRequisitos.PorActividad && p.ActividadId != null && actividadIds.Contains(p.ActividadId.Value)
                    || p.Tipo == TipoPlantillaRequisitos.PorRiesgo && p.RiesgoId != null && riesgoIds.Contains(p.RiesgoId.Value)));
    }
}
