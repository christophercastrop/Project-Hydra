using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Common;

namespace CaeManager.Domain.Inbound.Configuracion;

public enum CanalAvisoInbound
{
    Correo = 1,
    InicioSesion = 2,
}

public enum MotivoDescarteAvisoInbound
{
    RevisionCambiada = 1,
    SinDestinatarios = 2,
    DestinatarioNoVigente = 3,
    HechoNoVigente = 4,
    CanalNoVigente = 5,
}

/// <summary>Resultado individual. La reserva y su caducidad pertenecen a la ocurrencia.</summary>
public sealed class EntregaAvisoInbound : EntidadConTenant, IPropiedadesSensiblesAuditoria
{
    public Guid AvisoId { get; private set; }
    public Guid UsuarioId { get; private set; }
    public CanalAvisoInbound Canal { get; private set; }
    public EstadoEntregaAvisoInbound Estado { get; private set; } = EstadoEntregaAvisoInbound.Pendiente;
    public int? Intento { get; private set; }
    public DateTime? FinalizadaEnUtc { get; private set; }
    public MotivoDescarteAvisoInbound? MotivoDescarte { get; private set; }

    IReadOnlyCollection<string> IPropiedadesSensiblesAuditoria.PropiedadesSensiblesAuditoria =>
        [nameof(AvisoId), nameof(UsuarioId)];

    internal EntregaAvisoInbound(Guid avisoId, Guid usuarioId, CanalAvisoInbound canal)
    {
        AvisoId = avisoId;
        UsuarioId = usuarioId;
        Canal = canal;
    }

    internal void Finalizar(int intento, DateTime ahoraUtc, MotivoDescarteAvisoInbound? motivo)
    {
        if (Estado != EstadoEntregaAvisoInbound.Pendiente)
            throw new InvalidOperationException("La entrega ya terminó.");
        Intento = intento;
        FinalizadaEnUtc = ahoraUtc;
        MotivoDescarte = motivo;
        Estado = motivo is null ? EstadoEntregaAvisoInbound.Entregado : EstadoEntregaAvisoInbound.Descartado;
    }
}
