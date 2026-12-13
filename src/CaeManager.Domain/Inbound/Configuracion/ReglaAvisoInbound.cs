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
        ArgumentNullException.ThrowIfNull(estados);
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

    internal bool EquivaleA(PautaAvisoInbound otra) =>
        Disparador == otra.Disparador && DiasUmbral == otra.DiasUmbral && RepetirCadaDias == otra.RepetirCadaDias
        && DiaResumen == otra.DiaResumen && Estados.SetEquals(otra.Estados);
}

/// <summary>
/// La identidad y el origen se conservan al ajustar la pauta o pausar la regla.
/// La repetición de una regla de vencimiento de serie termina al llegar a la siguiente ola activa.
/// </summary>
public sealed class ReglaAvisoInbound
{
    public Guid Id { get; }
    public string Nombre { get; }
    public PautaAvisoInbound Pauta { get; }
    public bool DeSerie { get; }
    public bool Activa { get; }
    public bool TodosLosCentros { get; }
    private readonly FrozenDictionary<Guid, DateOnly> _altasPorCentro;

    // Cambiar la pauta mueve ActivaDesde a hoy e impide regenerar avisos de días anteriores.
    // Cambiar el canal o el mensaje conserva ActivaDesde y permite volver a programar un aviso
    // pendiente de esos días. Editar solo el texto no cambia la revisión de programación.
    // El día de alta del vínculo es inclusivo. No mueve ActivaDesde para los demás Centros.
    // Sin vínculos cargados, una selección parcial no cubre ningún Centro.
    public bool AplicaEl(Guid? centroId, DateOnly dia) =>
        Activa && dia >= ActivaDesde && (TodosLosCentros
            || (centroId is { } id && _altasPorCentro.TryGetValue(id, out var alta) && dia >= alta));

    /// <summary>Día de Madrid del alta, la última reanudación o el último cambio de pauta, incluido.</summary>
    public DateOnly ActivaDesde { get; }

    private ReglaAvisoInbound(Guid id, string nombre, PautaAvisoInbound pauta, DateOnly activaDesde,
        bool deSerie, bool todosLosCentros, bool activa = true, FrozenDictionary<Guid, DateOnly>? altasPorCentro = null)
    {
        if (id == Guid.Empty)
            throw new ArgumentException("Falta el identificador de la regla.", nameof(id));
        if (!EsNombreValido(nombre))
            throw new ArgumentException("El nombre de la regla es obligatorio y admite hasta 200 caracteres sin caracteres de control.", nameof(nombre));
        ArgumentNullException.ThrowIfNull(pauta);
        Id = id;
        Nombre = nombre.Trim();
        Pauta = pauta;
        DeSerie = deSerie;
        Activa = activa;
        ActivaDesde = activaDesde;
        TodosLosCentros = todosLosCentros;
        _altasPorCentro = altasPorCentro ?? FrozenDictionary<Guid, DateOnly>.Empty;
    }

    public static bool EsNombreValido(string nombre) =>
        !string.IsNullOrWhiteSpace(nombre) && nombre.EnumerateRunes().Count() <= 200 && !nombre.Any(char.IsControl);

    internal static ReglaAvisoInbound Desde(ReglaAvisoTenantInbound fila) =>
        new(fila.Id, fila.Nombre, fila.ReconstruirPauta(), fila.ActivaDesde, fila.DeSerie, fila.TodosLosCentros,
            fila.Activa, fila.Centros.ToFrozenDictionary(c => c.CentroId, c => c.CreadoEl));

    public ReglaAvisoInbound ParaEntregaConfirmada(PautaProgramadaInbound pauta, DateOnly dia, Guid[]? centrosOrigen) =>
        new(Id, Nombre, pauta.Reconstruir(), dia, DeSerie, centrosOrigen is null && TodosLosCentros, Activa,
            centrosOrigen?.ToFrozenDictionary(id => id, _ => dia) ?? _altasPorCentro);

    public static ReglaAvisoInbound Propia(Guid id, string nombre, PautaAvisoInbound pauta, DateOnly activaDesde) =>
        new(id, nombre, pauta, activaDesde, deSerie: false, todosLosCentros: true);

    public static ReglaAvisoInbound VencimientoDeSerie(Guid id, int dias, DateOnly activaDesde)
    {
        if (dias is not (30 or 15 or 7))
            throw new ArgumentOutOfRangeException(nameof(dias));
        return new(id, $"Vencimiento a {dias} días", PautaAvisoInbound.Vencimiento(dias), activaDesde,
            deSerie: true, todosLosCentros: true);
    }

    public static ReglaAvisoInbound ResumenDeSerie(Guid id, DateOnly activaDesde) =>
        new(id, "Resumen semanal", PautaAvisoInbound.ResumenSemanal(DayOfWeek.Monday), activaDesde,
            deSerie: true, todosLosCentros: true);

    public static ReglaAvisoInbound RechazoDeSerie(Guid id, DateOnly activaDesde) =>
        new(id, "Rechazo inmediato", PautaAvisoInbound.RechazoInmediato(), activaDesde,
            deSerie: true, todosLosCentros: true);

    public ReglaAvisoInbound Editar(string nombre, PautaAvisoInbound pauta, DateOnly hoy)
    {
        ArgumentNullException.ThrowIfNull(pauta);
        var editada = new ReglaAvisoInbound(Id, nombre, pauta, Pauta.EquivaleA(pauta) ? ActivaDesde : hoy, DeSerie, TodosLosCentros,
            Activa, _altasPorCentro);
        if (DeSerie && (editada.Nombre != Nombre || pauta.Disparador != Pauta.Disparador))
            throw new InvalidOperationException("Las reglas de serie conservan su nombre y su disparador.");
        return editada;
    }

    public ReglaAvisoInbound CambiarEstado(bool activa, DateOnly hoy) =>
        new(Id, Nombre, Pauta, activa && !Activa ? hoy : ActivaDesde, DeSerie, TodosLosCentros, activa, _altasPorCentro);

    public void ExigirEliminable()
    {
        if (DeSerie)
            throw new InvalidOperationException("Las reglas de serie se pueden pausar, pero no eliminar.");
    }
}
