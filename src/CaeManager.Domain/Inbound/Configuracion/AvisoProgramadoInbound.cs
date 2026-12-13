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
    public DateOnly? UltimaPasadaCompletada { get; private set; }

    public void CompletarPasada(DateOnly dia)
    {
        if (dia == default || dia < UltimaPasadaCompletada)
            throw new ArgumentOutOfRangeException(nameof(dia));
        UltimaPasadaCompletada = dia;
    }

    public static bool IncluyeGestorCae(Guid tenantTceId, Guid tenantDelGestorCaeId) =>
        tenantTceId != Guid.Empty && tenantDelGestorCaeId == tenantTceId;
}

public enum EstadoEntregaAvisoInbound
{
    Pendiente = 1,
    EnCurso = 2,
    Entregado = 3,
    Descartado = 4,
}

/// <summary>Una sola fila por ocurrencia, incluidos los reintentos. El resumen no tiene hecho individual.</summary>
public sealed class AvisoProgramadoInbound : EntidadConTenant, IPropiedadesSensiblesAuditoria
{
    private readonly List<EntregaAvisoInbound> _entregas = [];

    public IReadOnlyCollection<EntregaAvisoInbound> Entregas => _entregas.AsReadOnly();
    public int? RevisionProgramada { get; private set; }
    public MotivoDescarteAvisoInbound? MotivoDescarte { get; private set; }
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
            RevisionProgramada = regla.Revision,
            HechoId = hechoId,
            DiaPrevisto = diaPrevisto,
            ToleranciaHasta = toleranciaHasta,
        };
    }

    public void AgregarEntrega(ReglaAvisoTenantInbound regla, Guid usuarioId, CanalAvisoInbound canal)
    {
        ArgumentNullException.ThrowIfNull(regla);
        if (usuarioId == Guid.Empty)
            throw new ArgumentException("Falta la cuenta del Gestor CAE.", nameof(usuarioId));
        if (Intentos != 0 || Estado != EstadoEntregaAvisoInbound.Pendiente || regla.Id != ReglaId
            || !regla.Activa || regla.Revision != RevisionProgramada)
            throw new InvalidOperationException("El aviso ya no admite destinatarios.");
        var habilitado = canal switch
        {
            CanalAvisoInbound.Correo => regla.PorCorreo,
            CanalAvisoInbound.InicioSesion => regla.AlIniciarSesion,
            _ => false,
        };
        if (!habilitado)
            throw new ArgumentOutOfRangeException(nameof(canal));
        if (_entregas.Any(e => e.UsuarioId == usuarioId && e.Canal == canal))
            throw new InvalidOperationException("La entrega ya está programada.");
        _entregas.Add(new EntregaAvisoInbound(Id, usuarioId, canal));
    }

    // Se debe confirmar la reserva en la base antes de entregar. Estado e Intentos son tokens de concurrencia.
    public int Reservar(DateTime ahoraUtc)
    {
        ExigirUtc(ahoraUtc);
        if (Estado != EstadoEntregaAvisoInbound.Pendiente)
            throw new InvalidOperationException("El aviso no está pendiente.");
        Estado = EstadoEntregaAvisoInbound.EnCurso;
        ReservadoEnUtc = ahoraUtc;
        return ++Intentos;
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

    public void ConfirmarEntrega(Guid entregaId, int intento, DateTime ahoraUtc) =>
        Finalizar(entregaId, intento, ahoraUtc, null);

    public void DescartarEntrega(Guid entregaId, int intento, DateTime ahoraUtc, MotivoDescarteAvisoInbound motivo)
    {
        if (motivo is not (MotivoDescarteAvisoInbound.DestinatarioNoVigente
            or MotivoDescarteAvisoInbound.HechoNoVigente or MotivoDescarteAvisoInbound.CanalNoVigente))
            throw new ArgumentOutOfRangeException(nameof(motivo));
        Finalizar(entregaId, intento, ahoraUtc, motivo);
    }

    private void Finalizar(Guid entregaId, int intento, DateTime ahoraUtc, MotivoDescarteAvisoInbound? motivo)
    {
        ExigirReserva();
        ExigirUtc(ahoraUtc);
        if (intento != Intentos || ahoraUtc < ReservadoEnUtc || ahoraUtc - ReservadoEnUtc >= LimiteReserva)
            throw new InvalidOperationException("El intento de entrega no está vigente.");
        var entrega = _entregas.SingleOrDefault(e => e.Id == entregaId)
            ?? throw new ArgumentException("La entrega no pertenece al aviso.", nameof(entregaId));
        entrega.Finalizar(intento, ahoraUtc, motivo);
        if (_entregas.Any(e => e.Estado == EstadoEntregaAvisoInbound.Pendiente))
            return;
        ReservadoEnUtc = null;
        if (_entregas.All(e => e.Estado == EstadoEntregaAvisoInbound.Descartado))
        {
            Estado = EstadoEntregaAvisoInbound.Descartado;
            MotivoDescarte = MotivoDescarteAvisoInbound.SinDestinatarios;
            return;
        }
        Estado = EstadoEntregaAvisoInbound.Entregado;
        EntregadoEnUtc = ahoraUtc;
    }

    public void InvalidarPorRevision(ReglaAvisoTenantInbound regla, DateTime ahoraUtc)
    {
        ArgumentNullException.ThrowIfNull(regla);
        ExigirUtc(ahoraUtc);
        if (regla.Id != ReglaId || regla.Revision <= RevisionProgramada
            || Estado is EstadoEntregaAvisoInbound.Entregado or EstadoEntregaAvisoInbound.Descartado)
            throw new InvalidOperationException("No hay una revisión posterior para este aviso pendiente.");
        foreach (var entrega in _entregas.Where(e => e.Estado == EstadoEntregaAvisoInbound.Pendiente))
            entrega.Finalizar(Intentos, ahoraUtc, MotivoDescarteAvisoInbound.RevisionCambiada);
        Estado = EstadoEntregaAvisoInbound.Descartado;
        MotivoDescarte = MotivoDescarteAvisoInbound.RevisionCambiada;
        ReservadoEnUtc = null;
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
