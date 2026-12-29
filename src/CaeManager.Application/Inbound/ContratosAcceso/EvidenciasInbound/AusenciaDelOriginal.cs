using CaeManager.Application.Common;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;

/// <summary>
/// La marca <see cref="VeredictoInbound.OriginalFaltaDesdeUtc"/> de un veredicto en ventana, para quien acaba de listar su
/// Documento original. Es token de concurrencia: cerrar un veredicto con una marca que otro ya cambió no escribe.
/// </summary>
internal static class AusenciaDelOriginal
{
    /// <summary>El original se lista: si antes faltó, la cuenta vuelve a cero.</summary>
    public static async Task OlvidarAsync(
        Guid veredictoId, IVeredictosInboundQueryContext lectura, IVeredictoInboundRepository veredictos, IUnitOfWork unitOfWork,
        IDescarteCambiosPendientes descarteCambios, CancellationToken ct)
    {
        if (!await lectura.VeredictosInbound.AnyAsync(v => v.Id == veredictoId && v.OriginalFaltaDesdeUtc != null, ct))
            return;

        // Otra vía puede confirmar la ausencia entre la relectura y el guardado. La presencia
        // observada también interrumpe ese plazo, siempre que el veredicto siga en ventana.
        while (await veredictos.ReleerAsync(veredictoId, ct) is
            { Estado: EstadoVeredictoInbound.EnVentana, OriginalFaltaDesdeUtc: not null } veredicto)
        {
            veredicto.AnotarOriginalPresente();
            if (await GuardarAsync(veredictoId, unitOfWork, descarteCambios, ct))
                return;
        }
    }

    /// <returns>False si otra vía llegó antes y aquí no se ha escrito nada.</returns>
    public static async Task<bool> GuardarAsync(Guid veredictoId, IUnitOfWork unitOfWork, IDescarteCambiosPendientes descarteCambios, CancellationToken ct)
    {
        try
        {
            await unitOfWork.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException excepcion) when (VeredictoInboundErrores.LoCambioOtraVia(excepcion, veredictoId))
        {
            // Otra vía cerró el veredicto o cambió la marca entre la lectura y el guardado: vale lo suyo.
            descarteCambios.DescartarCambiosPendientes();
            return false;
        }
    }
}
