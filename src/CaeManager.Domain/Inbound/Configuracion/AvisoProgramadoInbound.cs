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
    public DateOnly? PrimeraPasadaIntentada { get; private set; }
    public string? HuellaReglasCompletadas { get; private set; }
    public DateOnly? UltimaPasadaCompletada { get; private set; }

    public void IniciarPasada(DateOnly dia)
    {
        if (dia == default)
            throw new ArgumentOutOfRangeException(nameof(dia));
        PrimeraPasadaIntentada ??= dia;
    }

    public void CompletarPasada(DateOnly dia, string? huella = null)
    {
        if (dia == default || dia < UltimaPasadaCompletada)
            throw new ArgumentOutOfRangeException(nameof(dia));
        UltimaPasadaCompletada = dia;
        HuellaReglasCompletadas = huella;
    }

    public static bool IncluyeGestorCae(Guid tenantTceId, Guid tenantDelGestorCaeId) =>
        tenantTceId != Guid.Empty && tenantDelGestorCaeId == tenantTceId;
}

// Una entrega confirmada conserva su pauta aunque después cambie la programación.
public sealed record PautaProgramadaInbound(DisparadorAvisoInbound Disparador, int DiasUmbral,
    int RepetirCadaDias, int[] Estados, DayOfWeek? DiaResumen)
{
    internal PautaAvisoInbound Reconstruir() => Disparador switch
    {
        DisparadorAvisoInbound.Vencimiento => PautaAvisoInbound.Vencimiento(DiasUmbral, RepetirCadaDias),
        DisparadorAvisoInbound.EstadoDelRequerimiento when RepetirCadaDias == 0 => PautaAvisoInbound.RechazoInmediato(),
        DisparadorAvisoInbound.EstadoDelRequerimiento => PautaAvisoInbound.PorEstado(RepetirCadaDias,
            Array.ConvertAll(Estados, e => (EstadoParaAvisoInbound)e)),
        DisparadorAvisoInbound.DocumentoNuevo => PautaAvisoInbound.DocumentoNuevo(),
        DisparadorAvisoInbound.ResumenPeriodico => PautaAvisoInbound.ResumenSemanal(DiaResumen!.Value),
        _ => throw new InvalidOperationException("Disparador de aviso desconocido."),
    };
}

public enum EstadoEntregaAvisoInbound
{
    Pendiente = 1,
    EnCurso = 2,
    Entregado = 3,
    Descartado = 4,
}

/// <summary>Una fila no invalidada por ocurrencia, incluidos los reintentos. El resumen no tiene hecho individual.</summary>
public sealed class AvisoProgramadoInbound : EntidadConTenant, IPropiedadesSensiblesAuditoria
{
    private readonly List<EntregaAvisoInbound> _entregas = [];

    public IReadOnlyCollection<EntregaAvisoInbound> Entregas => _entregas.AsReadOnly();
    public int? RevisionProgramada { get; private set; }
    public MotivoDescarteAvisoInbound? MotivoDescarte { get; private set; }
    public Guid GrupoDestinoId { get; private set; }
    public Guid ReglaId { get; private set; }
    public PautaProgramadaInbound? PautaProgramada { get; private set; }
    public Guid[]? CentrosOrigen { get; private set; }
    public Guid? HechoId { get; private set; }
    public DateOnly DiaPrevisto { get; private set; }
    public DateOnly? ToleranciaHasta { get; private set; }
    public EstadoEntregaAvisoInbound Estado { get; private set; } = EstadoEntregaAvisoInbound.Pendiente;
    public int Intentos { get; private set; }
    public DateTime? ReservadoEnUtc { get; private set; }
    public DateTime? EntregadoEnUtc { get; private set; }

    public static readonly TimeSpan LimiteReserva = TimeSpan.FromHours(3);

    IReadOnlyCollection<string> IPropiedadesSensiblesAuditoria.PropiedadesSensiblesAuditoria =>
        [nameof(GrupoDestinoId), nameof(HechoId), nameof(CentrosOrigen)];

    private AvisoProgramadoInbound()
    {
    }

    public static AvisoProgramadoInbound Programar(Guid grupoDestinoId, ReglaAvisoTenantInbound regla,
        Guid? hechoId, DateOnly diaPrevisto, DateOnly? toleranciaHasta = null, IEnumerable<Guid>? centrosOrigen = null)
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
            RevisionProgramada = regla.RevisionProgramacion,
            PautaProgramada = regla.CapturarPauta(),
            CentrosOrigen = centrosOrigen?.Distinct().ToArray(),
            HechoId = hechoId,
            DiaPrevisto = diaPrevisto,
            ToleranciaHasta = toleranciaHasta,
        };
    }

    /// <summary>
    /// Los Centros de Trabajo que motivaron el aviso son los únicos que pueden seguir acreditándolo.
    /// Los avisos anteriores a registrar la procedencia no la tienen y admiten cualquiera de su regla.
    /// </summary>
    public bool PuedeAcreditarlo(Guid centroId) => CentrosOrigen is null || CentrosOrigen.Contains(centroId);

    public void AgregarEntrega(ReglaAvisoTenantInbound regla, Guid usuarioId, CanalAvisoInbound canal)
    {
        ArgumentNullException.ThrowIfNull(regla);
        if (usuarioId == Guid.Empty)
            throw new ArgumentException("Falta la cuenta del Gestor CAE.", nameof(usuarioId));
        if (Intentos != 0 || Estado != EstadoEntregaAvisoInbound.Pendiente || regla.Id != ReglaId
            || !regla.Activa || regla.RevisionProgramacion != RevisionProgramada)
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
        if (_entregas.Count == 0)
            throw new InvalidOperationException("Un aviso sin entregas solo se puede descartar por falta de destinatarios.");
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

    public void DescartarSinDestinatarios()
    {
        if (Estado != EstadoEntregaAvisoInbound.Pendiente || _entregas.Count != 0)
            throw new InvalidOperationException("Solo se puede descartar un aviso pendiente sin entregas.");
        Estado = EstadoEntregaAvisoInbound.Descartado;
        MotivoDescarte = MotivoDescarteAvisoInbound.SinDestinatarios;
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
