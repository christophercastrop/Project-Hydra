using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Common;

namespace CaeManager.Domain.Alertas;

/// <summary>Una reserva sin confirmar puede haber llegado al servidor de correo. No caduca dentro del día.</summary>
public sealed class EntregaResumenVencimientos(DateOnly diaNegocio, string huellaDestinatario)
    : EntidadConTenant, IPropiedadesSensiblesAuditoria
{
    // La huella identifica al mismo destinatario dentro del Tenant propietario.
    IReadOnlyCollection<string> IPropiedadesSensiblesAuditoria.PropiedadesSensiblesAuditoria =>
        [nameof(HuellaDestinatario)];

    public DateOnly DiaNegocio { get; private set; } = diaNegocio;
    public string HuellaDestinatario { get; private set; } = huellaDestinatario;
    public bool Confirmada { get; private set; }

    public bool Reintentable { get; private set; }

    public void ReservarDeNuevo()
    {
        if (!Reintentable || Confirmada) throw new InvalidOperationException("La entrega no admite otro intento.");
        Reintentable = false;
    }

    public void Finalizar(bool aceptado)
    {
        if (Confirmada || Reintentable) throw new InvalidOperationException("El intento ya terminó.");
        Confirmada = aceptado;
        Reintentable = !aceptado;
    }
}
