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
    /// ese sujeto. Para un certificado de aptitud no exigido, la base comprueba la excepción en
    /// <c>app_inbound_certificado_aptitud_sin_pedir</c> al leer, al bloquear el original y al aceptar la evidencia.
    /// La excepción permanece cerrada hasta el visto bueno de protección de datos. Requiere un bloqueo actual
    /// y una emisión posterior al último «No apto». Se conserva el filtro de destinatario del original y,
    /// si hay niveles que lo piden, también se comprueba su ámbito. El tipo ya se ha comprobado.
    /// </summary>
    public static async Task<bool> AdmiteDecisionAsync(
        IContratosAccesoQueryContext contratosContext, IPlantillasRequisitosQueryContext plantillasContext,
        ITiposDocumentoQueryContext tiposContext, Guid contratoId, DocumentoInboundDto original, Guid tipoDocumentoId,
        DateOnly hoy, CancellationToken cancellationToken, bool materializaDecisionAnterior = false)
    {
        if (!Enum.IsDefined(original.AmbitoOriginal)) return false;
        var contrato = await contratosContext.ContratosAcceso.AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == contratoId, cancellationToken);
        if (contrato is null) return false;
        var niveles = await NivelesQueLoPidenAsync(contratosContext, plantillasContext, tiposContext, contrato,
            original.TrabajadorId, tipoDocumentoId, hoy, cancellationToken);
        // La lectura ya comprobó la excepción del certificado. Si se pide, respeta también su ámbito.
        if (niveles.Count == 0) return original.SoloConclusionAptitud;
        // La materialización no vuelve a decidir. CA-16 contrasta la fecha del veredicto con el alta
        // del específico, también bajo bloqueo. Una decisión nueva debe cubrir todos los niveles.
        return materializaDecisionAnterior || niveles.All(n => AmbitoOriginalInbound.Cubre(original.AmbitoOriginal, n.AmbitoPedido));
    }
}
