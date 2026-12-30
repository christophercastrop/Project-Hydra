using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.LecturaInbound;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Requisitos;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;

/// <summary>
/// Qué tipos de documento pide hoy un contrato de acceso a un sujeto (un Trabajador o la Empresa contratista), con la misma
/// resolución por capas que la aptitud (<see cref="ExigenciasDelCentro.Pedidos"/>): un tipo cuenta si algún requisito vigente
/// lo pide, bloquee o no, o si es un equivalente activo suyo. No hay otra regla de «pedido».
/// </summary>
internal static class TiposPedidosInbound
{
    /// <summary>Los niveles que hoy piden ese tipo, o uno al que es equivalente, a ese sujeto. Vacío: no se pide.</summary>
    public static async Task<IReadOnlyList<NivelExigido>> NivelesQueLoPidenAsync(
        IContratosAccesoQueryContext contratosContext, IPlantillasRequisitosQueryContext plantillasContext,
        ITiposDocumentoQueryContext tiposContext, ContratoAcceso contrato, Guid? trabajadorId, Guid tipoDocumentoId,
        DateOnly hoy, CancellationToken cancellationToken)
    {
        var exigencias = (await ValoradorRequisitoInbound.PrepararExigenciasAsync(contratosContext, plantillasContext, tiposContext,
            null, [contrato], hoy, false, cancellationToken, soloDefinicion: true,
            sujetos: trabajadorId is { } id ? [(contrato.Id, id)] : []))(hoy);
        var entidad = trabajadorId is null ? EntidadRequisito.Empresa : EntidadRequisito.Trabajador;
        return exigencias.Pedidos(contrato.Id, contrato.PaisEmpresaContratista, entidad, trabajadorId)
            .SelectMany(r => r.Niveles).Where(n => n.TiposQueLoCubren.Contains(tipoDocumentoId)).ToList();
    }

    /// <summary>
    /// ¿Admite el contrato una decisión, validar o rechazar, sobre este original con este tipo propio? Solo si hoy lo pide a
    /// ese sujeto. El certificado de aptitud, el tipo con la marca «solo conclusión de aptitud», no se vuelve a mirar aquí: si la
    /// base lo ha entregado, ya ha decidido que se puede leer, y ella es el único punto que dice si hace falta pedirlo
    /// (<c>app_inbound_certificado_aptitud_sin_pedir</c>). El tipo ya se ha comprobado: existe, no está archivado y es del ámbito
    /// del sujeto.
    /// </summary>
    public static async Task<bool> AdmiteDecisionAsync(
        IContratosAccesoQueryContext contratosContext, IPlantillasRequisitosQueryContext plantillasContext,
        ITiposDocumentoQueryContext tiposContext, Guid contratoId, DocumentoInboundDto original, Guid tipoDocumentoId,
        DateOnly hoy, CancellationToken cancellationToken)
    {
        if (original.SoloConclusionAptitud)
            return true;
        var contrato = await contratosContext.ContratosAcceso.AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == contratoId, cancellationToken);
        return contrato is not null && (await NivelesQueLoPidenAsync(contratosContext, plantillasContext, tiposContext, contrato,
            original.TrabajadorId, tipoDocumentoId, hoy, cancellationToken)).Count > 0;
    }
}
