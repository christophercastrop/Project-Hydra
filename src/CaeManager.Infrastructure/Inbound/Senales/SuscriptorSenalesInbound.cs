using CaeManager.Application.BandejaSalida;
using CaeManager.Application.Inbound.Senales;

namespace CaeManager.Infrastructure.Inbound.Senales;

/// <summary>Recupera el aviso de la subida desde el Tenant TEC, sin suplantar al autor del Documento.</summary>
public sealed class SuscriptorSenalesInbound(ISenalizadorInbound senalizador, TimeProvider reloj)
    : ISuscriptorEventoBandejaSalida
{
    public string Nombre => "Inbound.RecuperarSenalDocumento";

    public bool Atiende(string tipo) => tipo == DocumentoSubidoPorTec.TipoEstable;

    public async Task<DateTime> ProcesarAsync(EventoBandejaSalidaLeido evento, CancellationToken cancellationToken)
    {
        await senalizador.RecuperarSenalAsync(evento.Id, cancellationToken);
        return reloj.GetUtcNow().UtcDateTime;
    }
}
