using CaeManager.Application.Common;
using CaeManager.Infrastructure.AsistenteIa;
using CaeManager.Infrastructure.DependencyInjection;
using Microsoft.Extensions.Options;

namespace CaeManager.Web.Features.AsistenteIa;

/// <summary>
/// Qué partes del asistente están configuradas en este entorno. Las consultas se
/// encienden con <c>Anthropic:ApiKey</c> o con el doble de pruebas del arnés E2E; el
/// agente de órdenes necesita además <c>Anthropic:AgenteActivo</c>. Es solo
/// presentación: cada consulta y cada escritura pasan por la comprobación de
/// instrucción de tratamiento con IA y por los Commands de Application.
/// </summary>
public sealed class DisponibilidadAsistente(
    IOptions<AnthropicOptions> anthropic,
    IEnumerable<MarcaAsistenteDePruebas> asistenteDePruebas)
{
    public bool PreguntasDisponibles =>
        !string.IsNullOrWhiteSpace(anthropic.Value.ApiKey) || asistenteDePruebas.Any();

    public bool AgenteDisponible => anthropic.Value.AgenteActivo && !string.IsNullOrWhiteSpace(anthropic.Value.ApiKey);

    public bool Alguna => PreguntasDisponibles || AgenteDisponible;

    /// <summary>
    /// Vega es de Outbound (registro de módulos de ADR-013): con papel Inbound o con una operación que ya no autoriza
    /// no se ofrecen ni el botón ni el panel, igual que se niegan las páginas de Outbound
    /// (<see cref="CriterioDePapel"/>). El botón y el panel preguntan aquí. Es presentación: lo que Vega ejecuta lo
    /// cierra Application.
    /// </summary>
    public static async Task<bool> AdmiteAlPapelActivoAsync(ICurrentUserService usuario) =>
        CriterioDePapel.AdmiteLoQueNoEsInbound(await usuario.ObtenerPapelActivoAsync());
}
