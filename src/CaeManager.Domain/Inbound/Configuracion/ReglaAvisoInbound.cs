using System.Collections.Frozen;

namespace CaeManager.Domain.Inbound.Configuracion;

public enum DisparadorAvisoInbound
{
    Vencimiento = 1,
    EstadoDelRequerimiento = 2,
    DocumentoNuevo = 3,
    ResumenPeriodico = 4,
}

public enum EstadoParaAvisoInbound
{
    Vigente = 1,
    Rechazado = 2,
    PendienteDeSubir = 3,
    Incompleto = 4,
    EnTolerancia = 5,
    PendienteDeValidar = 6,
    Vencido = 7,
}

/// <summary>Cuándo avisar (CA-19). Una repetición de cero significa una sola vez por hecho.</summary>
public sealed class PautaAvisoInbound
{
    public DisparadorAvisoInbound Disparador { get; }
    public int DiasUmbral { get; }
    public int RepetirCadaDias { get; }
    public IReadOnlySet<EstadoParaAvisoInbound> Estados { get; }
    public DayOfWeek? DiaResumen { get; }

    private PautaAvisoInbound(DisparadorAvisoInbound disparador, int diasUmbral = 0, int repetirCadaDias = 0,
        IEnumerable<EstadoParaAvisoInbound>? estados = null, DayOfWeek? diaResumen = null)
    {
        if (repetirCadaDias is < 0 or > 30)
            throw new ArgumentOutOfRangeException(nameof(repetirCadaDias));

        Disparador = disparador;
        DiasUmbral = diasUmbral;
        RepetirCadaDias = repetirCadaDias;
        Estados = (estados ?? []).ToFrozenSet();
        DiaResumen = diaResumen;
    }

    public static PautaAvisoInbound Vencimiento(int diasUmbral, int repetirCadaDias = 0)
    {
        if (diasUmbral is < 0 or > 90)
            throw new ArgumentOutOfRangeException(nameof(diasUmbral));
        return new(DisparadorAvisoInbound.Vencimiento, diasUmbral, repetirCadaDias);
    }

    public static PautaAvisoInbound PorEstado(int repetirCadaDias, params EstadoParaAvisoInbound[] estados)
    {
        if (repetirCadaDias < 1)
            throw new ArgumentOutOfRangeException(nameof(repetirCadaDias));
        if (estados.Length == 0 || estados.Any(e => e is not (EstadoParaAvisoInbound.Rechazado
            or EstadoParaAvisoInbound.Incompleto or EstadoParaAvisoInbound.PendienteDeSubir or EstadoParaAvisoInbound.EnTolerancia)))
            throw new ArgumentException("Elige al menos un estado de aviso válido.", nameof(estados));
        return new(DisparadorAvisoInbound.EstadoDelRequerimiento, repetirCadaDias: repetirCadaDias, estados: estados);
    }

    // Marcar incompleto también es un rechazo (B-22). De serie se avisa una sola vez por veredicto.
    internal static PautaAvisoInbound RechazoInmediato() =>
        new(DisparadorAvisoInbound.EstadoDelRequerimiento, estados: [EstadoParaAvisoInbound.Rechazado, EstadoParaAvisoInbound.Incompleto]);

    public static PautaAvisoInbound DocumentoNuevo() => new(DisparadorAvisoInbound.DocumentoNuevo);

    public static PautaAvisoInbound ResumenSemanal(DayOfWeek dia)
    {
        if (!Enum.IsDefined(dia) || dia is DayOfWeek.Saturday or DayOfWeek.Sunday)
            throw new ArgumentOutOfRangeException(nameof(dia));
        return new(DisparadorAvisoInbound.ResumenPeriodico, diaResumen: dia);
    }
}

/// <summary>La identidad y el origen de la regla se conservan al ajustar su pauta o pausarla.</summary>
public sealed class ReglaAvisoInbound
{
    public Guid Id { get; }
    public string Nombre { get; }
    public PautaAvisoInbound Pauta { get; }
    public bool DeSerie { get; }
    public bool Activa { get; }

    private ReglaAvisoInbound(Guid id, string nombre, PautaAvisoInbound pauta, bool deSerie, bool activa = true)
    {
        if (id == Guid.Empty)
            throw new ArgumentException("Falta el identificador de la regla.", nameof(id));
        ArgumentException.ThrowIfNullOrWhiteSpace(nombre);
        ArgumentNullException.ThrowIfNull(pauta);
        Id = id;
        Nombre = nombre.Trim();
        Pauta = pauta;
        DeSerie = deSerie;
        Activa = activa;
    }

    public static ReglaAvisoInbound Propia(Guid id, string nombre, PautaAvisoInbound pauta) =>
        new(id, nombre, pauta, deSerie: false);

    public static ReglaAvisoInbound VencimientoDeSerie(Guid id, int dias)
    {
        if (dias is not (30 or 15 or 7))
            throw new ArgumentOutOfRangeException(nameof(dias));
        return new(id, $"Vencimiento a {dias} días", PautaAvisoInbound.Vencimiento(dias), deSerie: true);
    }

    public static ReglaAvisoInbound ResumenDeSerie(Guid id) =>
        new(id, "Resumen semanal", PautaAvisoInbound.ResumenSemanal(DayOfWeek.Monday), deSerie: true);

    public static ReglaAvisoInbound RechazoDeSerie(Guid id) =>
        new(id, "Rechazo inmediato", PautaAvisoInbound.RechazoInmediato(), deSerie: true);

    public ReglaAvisoInbound Editar(string nombre, PautaAvisoInbound pauta)
    {
        if (DeSerie && (nombre != Nombre || pauta.Disparador != Pauta.Disparador))
            throw new InvalidOperationException("Las reglas de serie conservan su nombre y su disparador.");
        return new(Id, nombre, pauta, DeSerie, Activa);
    }

    public ReglaAvisoInbound CambiarEstado(bool activa) => new(Id, Nombre, Pauta, DeSerie, activa);

    public void ExigirEliminable()
    {
        if (DeSerie)
            throw new InvalidOperationException("Las reglas de serie se pueden pausar, pero no eliminar.");
    }
}
