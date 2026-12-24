using CaeManager.Domain.Comunicaciones;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Comunicaciones;

/// <param name="Version">La que tenía al decidirlo: con otra, lo decidido ya no vale.</param>
internal sealed record ConversacionParaRegistrar(Guid ConversacionId, Guid Version);

/// <summary>
/// En qué conversación consta un mensaje ya enviado desde una que, mientras salía, pudo vincularse a otra: vincular mueve los
/// mensajes que hay en ese momento, y este todavía no estaba. Lo usa <see cref="RegistroEnvioAceptado"/>.
///
/// <para>
/// Solo se sale de la conversación de origen si está <see cref="AnclaGuardadaConversacion.Absorbida"/>. La puerta del envío no deja
/// salir nada de una que ya lo esté, así que el vínculo es posterior a ella y es el último que tiene; uno más antiguo se llevó otros
/// mensajes, y la conversación se reabrió después. Desde la de destino se sigue el primer vínculo posterior al que llevó hasta
/// ella, que es el que movió también estos mensajes.
/// </para>
///
/// <para>
/// El mensaje lo ve quien ve la de destino, que puede colgar de otro buzón o de otra línea que la de origen: es lo que decidió quien
/// las vinculó. Se lee con el filtro de Tenant y la RLS del circuito, y las dos tienen que tener el mismo titular (Cliente
/// empresarial y Empresa) al registrarlo; no se compara con el que había al autorizar el envío. Vincular exige el mismo Cliente
/// empresarial, así que un titular distinto significa que una se reasignó después. Si no se cumple algo, o no se puede determinar
/// el destino, es la de origen.
/// </para>
///
/// <para>
/// Límite: los avisos de entrega de WhatsApp buscan el mensaje por la conexión de su conversación. Si la de destino es de otra, los
/// que lleguen después para este no lo encuentran, como los de cualquier otro que se llevó la vinculación.
/// </para>
/// </summary>
internal sealed class DestinoDeVinculacion(IConversacionRepository conversaciones, IComunicacionesQueryContext comunicaciones)
{
    /// <summary>Vínculos seguidos que se recorren como mucho. Cada uno lo confirma una persona: durante un envío, lo normal es uno.</summary>
    public const int MaximoVinculos = 5;

    /// <returns>Null si la conversación de origen no se ve desde este contexto.</returns>
    public async Task<ConversacionParaRegistrar?> BuscarAsync(
        Guid origenId, Guid tenantPropietarioId, CancellationToken cancellationToken)
    {
        // El ancla de cada conversación se lee antes que sus vínculos: un vínculo confirmado entre las dos lecturas renueva la
        // versión, y quien cargue la conversación después lo nota.
        if (await conversaciones.ObtenerAnclaGuardadaAsync(origenId, cancellationToken) is not { } origen)
            return null;
        var enElOrigen = new ConversacionParaRegistrar(origenId, origen.Version);
        if (!origen.Absorbida)
            return enElOrigen;

        var (actualId, actual) = (origenId, origen);
        DateTime? desdeUtc = null;
        var recorridos = new HashSet<Guid>();
        while (true)
        {
            var vinculos = (await comunicaciones.EventosConversacion.AsNoTracking()
                    .Where(e => e.TenantId == tenantPropietarioId && e.Tipo == TipoEventoConversacion.ConversacionVinculada
                        && e.ReferenciaId == actualId)
                    .Select(e => new { e.Id, DestinoId = e.ConversacionId, e.FechaUtc })
                    .ToListAsync(cancellationToken))
                .Where(v => (desdeUtc is null || v.FechaUtc >= desdeUtc) && !recorridos.Contains(v.Id))
                .ToList();
            if (vinculos.Count == 0)
                break;

            var fecha = desdeUtc is null ? vinculos.Max(v => v.FechaUtc) : vinculos.Min(v => v.FechaUtc);
            var elegidos = vinculos.Where(v => v.FechaUtc == fecha).ToList();
            // Demasiados seguidos, o dos a la vez a conversaciones distintas: no se sabe cuál es.
            if (recorridos.Count == MaximoVinculos || elegidos.Any(v => v.DestinoId != elegidos[0].DestinoId))
                return enElOrigen;

            recorridos.Add(elegidos[0].Id);
            (actualId, desdeUtc) = (elegidos[0].DestinoId, fecha);
            if (await conversaciones.ObtenerAnclaGuardadaAsync(actualId, cancellationToken) is not { } siguiente)
                return enElOrigen;
            actual = siguiente;
        }

        return actual.ClienteEmpresarialId == origen.ClienteEmpresarialId && actual.EmpresaId == origen.EmpresaId
            ? new(actualId, actual.Version)
            : enElOrigen;
    }
}