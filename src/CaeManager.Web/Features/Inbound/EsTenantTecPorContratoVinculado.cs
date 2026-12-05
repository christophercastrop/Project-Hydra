using CaeManager.Application.Inbound.ConsentimientoLectura.Queries.TieneContratoAccesoVinculado;
using CaeManager.Web.Components.Layout;
using MediatR;

namespace CaeManager.Web.Features.Inbound;

/// <summary>
/// Implementación de <see cref="IEsTenantTecInbound"/> (puerto del Núcleo): pregunta a
/// <see cref="TieneContratoAccesoVinculadoQuery"/> si el Tenant activo tiene al menos un contrato de acceso vinculado, en cualquier
/// estado (bloqueo de usabilidad n.º 4, opción A, 2026-12-05). Pasa por MediatR, así que el despacho comparte la puerta de acceso a
/// datos del ámbito y los behaviors de siempre (Encargo de administración incluido).
///
/// <para>
/// Falla cerrado: si la Query falla (sin contexto firmado, por ejemplo) o la deniega cualquier behavior, responde <c>false</c> y el
/// grupo no aparece, sin registrar nada. Una cancelación sí se propaga: no es una respuesta. Es presentación, no autoridad.
/// </para>
/// </summary>
public sealed class EsTenantTecPorContratoVinculado(IMediator mediador) : IEsTenantTecInbound
{
    public async Task<bool> EsAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            return await mediador.Send(new TieneContratoAccesoVinculadoQuery(), cancellationToken);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }
}
