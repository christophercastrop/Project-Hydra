using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Common;

namespace CaeManager.Domain.Inbound.Configuracion;

/// <summary>
/// GestoresCaeInternos agrupa solo a Gestores CAE del propio Tenant TCE, nunca a los de un Operador CAE externo.
/// No almacena personas ni contactos del Tenant TEC.
/// </summary>
public sealed class GrupoDestinoAvisoInbound : EntidadConTenant
{
    public const string GestoresInternos = "GestoresCaeInternos";
    public string Destino { get; private set; } = GestoresInternos;

    public static bool IncluyeGestorCae(Guid tenantTceId, Guid tenantDelGestorCaeId) =>
        tenantTceId != Guid.Empty && tenantDelGestorCaeId == tenantTceId;
}

public enum EstadoEntregaAvisoInbound
{
    Pendiente = 1,
    EnCurso = 2,
    Entregado = 3,
}

/// <summary>Una sola fila por ocurrencia, incluidos los reintentos. El resumen no tiene hecho individual.</summary>
public sealed class AvisoProgramadoInbound : EntidadConTenant, IPropiedadesSensiblesAuditoria
{
    public Guid GrupoDestinoId { get; private set; }
    public Guid ReglaId { get; private set; }
    public Guid? HechoId { get; private set; }
    public DateOnly DiaPrevisto { get; private set; }
    public DateOnly? ToleranciaHasta { get; private set; }
    public EstadoEntregaAvisoInbound Estado { get; private set; } = EstadoEntregaAvisoInbound.Pendiente;
    public int Intentos { get; private set; }
    public DateTime? ReservadoEnUtc { get; private set; }
    public DateTime? EntregadoEnUtc { get; private set; }

    public static readonly TimeSpan LimiteReserva = TimeSpan.FromHours(3);

    IReadOnlyCollection<string> IPropiedadesSensiblesAuditoria.PropiedadesSensiblesAuditoria =>
        [nameof(GrupoDestinoId), nameof(HechoId)];

    private AvisoProgramadoInbound()
    {
    }

    public static AvisoProgramadoInbound Programar(Guid grupoDestinoId, ReglaAvisoTenantInbound regla,
        Guid? hechoId, DateOnly diaPrevisto, DateOnly? toleranciaHasta = null)
    {
        ArgumentNullException.ThrowIfNull(regla);
        if (grupoDestinoId == Guid.Empty)
            throw new ArgumentException("Falta el grupo de destino.", nameof(grupoDestinoId));
        if (!regla.Activa || diaPrevisto < regla.ActivaDesde)
            throw new InvalidOperationException("La regla no está activa para el día previsto.");
        var resumen = regla.Disparador == DisparadorAvisoInbound.ResumenPeriodico;
        if (hechoId == Guid.Empty || resumen != (hechoId is null))
            throw new ArgumentException("Solo el resumen se programa sin hecho.", nameof(hechoId));
        if (toleranciaHasta < diaPrevisto || (resumen && toleranciaHasta is not null))
            throw new ArgumentOutOfRangeException(nameof(toleranciaHasta));
        return new()
        {
            GrupoDestinoId = grupoDestinoId,
            ReglaId = regla.Id,
            HechoId = hechoId,
            DiaPrevisto = diaPrevisto,
            ToleranciaHasta = toleranciaHasta,
        };
    }

    // Se debe confirmar la reserva en la base antes de entregar. Estado e Intentos son tokens de concurrencia.
    public void Reservar(DateTime ahoraUtc)
    {
        ExigirUtc(ahoraUtc);
        if (Estado != EstadoEntregaAvisoInbound.Pendiente)
            throw new InvalidOperationException("El aviso no está pendiente.");
        Estado = EstadoEntregaAvisoInbound.EnCurso;
        ReservadoEnUtc = ahoraUtc;
        Intentos++;
    }

    public void LiberarTrasFallo(DateTime ahoraUtc)
    {
        ExigirReserva();
        ExigirUtc(ahoraUtc);
        if (ahoraUtc - ReservadoEnUtc!.Value < LimiteReserva)
            throw new InvalidOperationException("La reserva sigue vigente.");
        ReservadoEnUtc = null;
        Estado = EstadoEntregaAvisoInbound.Pendiente;
    }

    public void ConfirmarEntrega(DateTime ahoraUtc)
    {
        ExigirReserva();
        ExigirUtc(ahoraUtc);
        if (ahoraUtc < ReservadoEnUtc)
            throw new InvalidOperationException("La entrega es anterior a la reserva.");
        ReservadoEnUtc = null;
        Estado = EstadoEntregaAvisoInbound.Entregado;
        EntregadoEnUtc = ahoraUtc;
    }

    private static void ExigirUtc(DateTime ahoraUtc)
    {
        if (ahoraUtc.Kind != DateTimeKind.Utc)
            throw new ArgumentException("La entrega requiere una fecha UTC.", nameof(ahoraUtc));
    }

    private void ExigirReserva()
    {
        if (Estado != EstadoEntregaAvisoInbound.EnCurso)
            throw new InvalidOperationException("El aviso no está reservado.");
    }
}
