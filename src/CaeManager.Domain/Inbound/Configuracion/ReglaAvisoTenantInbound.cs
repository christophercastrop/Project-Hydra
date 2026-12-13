using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Common;

namespace CaeManager.Domain.Inbound.Configuracion;

/// <summary>Solo TodosLosCentros extiende la regla a todos los Centros del Tenant TCE.</summary>
public sealed class ReglaAvisoTenantInbound : EntidadConTenant, IPropiedadesSensiblesAuditoria
{
    private int[] _estados = [];
    private readonly List<ReglaAvisoCentroInbound> _centros = [];

    public string Nombre { get; private set; } = null!;
    public bool DeSerie { get; private set; }
    public bool Activa { get; private set; }
    public DateOnly ActivaDesde { get; private set; }
    public DisparadorAvisoInbound Disparador { get; private set; }
    public int DiasUmbral { get; private set; }
    public int RepetirCadaDias { get; private set; }
    public int[] Estados => [.. _estados];
    public DayOfWeek? DiaResumen { get; private set; }
    public bool TodosLosCentros { get; private set; }
    public IReadOnlyCollection<ReglaAvisoCentroInbound> Centros => _centros.AsReadOnly();
    public bool PorCorreo { get; private set; } = true;
    public bool AlIniciarSesion { get; private set; }
    public string Asunto { get; private set; } = null!;
    public string Cuerpo { get; private set; } = null!;
    public bool Retirada { get; private set; }
    public int Revision { get; private set; } = 1;

    IReadOnlyCollection<string> IPropiedadesSensiblesAuditoria.PropiedadesSensiblesAuditoria =>
        [nameof(Nombre), nameof(Asunto), nameof(Cuerpo)];

    private ReglaAvisoTenantInbound()
    {
    }

    private static ReglaAvisoTenantInbound Crear(Func<Guid, ReglaAvisoInbound> crear)
    {
        var fila = new ReglaAvisoTenantInbound { TodosLosCentros = true };
        fila.Aplicar(crear(fila.Id));
        fila.Asunto = fila.Nombre;
        fila.Cuerpo = fila.Disparador == DisparadorAvisoInbound.ResumenPeriodico
            ? "Revisa el resumen semanal de requerimientos del Centro {Centro}."
            : "Revisa el requerimiento «{requerimiento}» del Centro {Centro}.";
        return fila;
    }

    public static ReglaAvisoTenantInbound Propia(string nombre, PautaAvisoInbound pauta, DateOnly hoy,
        bool todosLosCentros, IEnumerable<Guid>? seleccion = null, IReadOnlySet<Guid>? visibles = null)
    {
        var regla = Crear(id => ReglaAvisoInbound.Propia(id, nombre, pauta, hoy));
        if (!todosLosCentros)
            regla.AplicarCentros(false, seleccion ?? [], visibles ?? new HashSet<Guid>(), hoy);
        return regla;
    }

    public static ReglaAvisoTenantInbound[] DeSerieIniciales(DateOnly hoy) =>
    [
        Crear(id => ReglaAvisoInbound.ResumenDeSerie(id, hoy)),
        Crear(id => ReglaAvisoInbound.VencimientoDeSerie(id, 30, hoy)),
        Crear(id => ReglaAvisoInbound.VencimientoDeSerie(id, 15, hoy)),
        Crear(id => ReglaAvisoInbound.VencimientoDeSerie(id, 7, hoy)),
        Crear(id => ReglaAvisoInbound.RechazoDeSerie(id, hoy)),
    ];

    public ReglaAvisoInbound ParaMotor() => ReglaAvisoInbound.Desde(this);

    internal PautaAvisoInbound ReconstruirPauta() => Disparador switch
    {
        DisparadorAvisoInbound.Vencimiento => PautaAvisoInbound.Vencimiento(DiasUmbral, RepetirCadaDias),
        DisparadorAvisoInbound.EstadoDelRequerimiento when RepetirCadaDias == 0 => PautaAvisoInbound.RechazoInmediato(),
        DisparadorAvisoInbound.EstadoDelRequerimiento => PautaAvisoInbound.PorEstado(RepetirCadaDias,
            Array.ConvertAll(_estados, e => (EstadoParaAvisoInbound)e)),
        DisparadorAvisoInbound.DocumentoNuevo => PautaAvisoInbound.DocumentoNuevo(),
        DisparadorAvisoInbound.ResumenPeriodico => PautaAvisoInbound.ResumenSemanal(DiaResumen!.Value),
        _ => throw new InvalidOperationException("Disparador de aviso desconocido."),
    };

    public void Editar(string nombre, PautaAvisoInbound pauta, DateOnly hoy) =>
        Cambiar(ParaMotor().Editar(nombre, pauta, hoy));

    public void CambiarEstado(bool activa, DateOnly hoy) => Cambiar(ParaMotor().CambiarEstado(activa, hoy));

    public void EditarMensaje(bool porCorreo, bool alIniciarSesion, string asunto, string cuerpo)
    {
        ExigirEditable();
        ValidarAsunto(asunto);
        ArgumentException.ThrowIfNullOrWhiteSpace(cuerpo);
        if (cuerpo.EnumerateRunes().Count() > 4000 || cuerpo.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')))
            throw new ArgumentException("El cuerpo admite hasta 4000 caracteres y solo permite saltos de línea y tabuladores como controles.", nameof(cuerpo));
        if (!porCorreo && !alIniciarSesion)
            throw new ArgumentException("Selecciona al menos un canal de aviso.");
        if (PorCorreo == porCorreo && AlIniciarSesion == alIniciarSesion && Asunto == asunto && Cuerpo == cuerpo)
            return;
        PorCorreo = porCorreo;
        AlIniciarSesion = alIniciarSesion;
        Asunto = asunto;
        Cuerpo = cuerpo;
        Revision++;
    }

    private static void ValidarAsunto(string asunto)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(asunto);
        if (asunto.EnumerateRunes().Count() > 200 || asunto.Any(char.IsControl))
            throw new ArgumentException("El asunto admite hasta 200 caracteres sin caracteres de control.", nameof(asunto));
    }

    public int ContarCentrosNoVisibles(IReadOnlySet<Guid> visibles) =>
        _centros.Count(c => !visibles.Contains(c.CentroId));

    // El servidor determina la visibilidad sobre todos los Centros de Trabajo del Tenant TCE, incluidos los que no tienen vínculo.
    public void EditarCentrosVisibles(bool todosLosCentros, IEnumerable<Guid> seleccion, IReadOnlySet<Guid> visibles,
        DateOnly hoy, bool visibilidadCompleta)
    {
        ExigirEditable();
        if (TodosLosCentros && !todosLosCentros && !visibilidadCompleta)
            throw new InvalidOperationException("No puedes limitar la regla mientras haya Centros de Trabajo que no puedes ver.");
        if (AplicarCentros(todosLosCentros, seleccion, visibles, hoy))
            Revision++;
    }

    private bool AplicarCentros(bool todosLosCentros, IEnumerable<Guid> seleccion, IReadOnlySet<Guid> visibles, DateOnly hoy)
    {
        if (todosLosCentros && ContarCentrosNoVisibles(visibles) != 0)
            throw new InvalidOperationException("No puedes elegir todos los Centros mientras haya vínculos que no puedes ver.");
        var pendientes = todosLosCentros ? new HashSet<Guid>() : seleccion.ToHashSet();
        if (pendientes.Contains(Guid.Empty) || !pendientes.IsSubsetOf(visibles))
            throw new ArgumentException("La selección contiene un Centro de Trabajo no válido.", nameof(seleccion));
        if (!todosLosCentros && pendientes.Count == 0 && ContarCentrosNoVisibles(visibles) == 0)
            throw new ArgumentException("Selecciona al menos un Centro de Trabajo.", nameof(seleccion));
        var bajas = _centros.RemoveAll(c => visibles.Contains(c.CentroId) && !pendientes.Contains(c.CentroId));
        pendientes.ExceptWith(_centros.Select(c => c.CentroId));
        if (TodosLosCentros == todosLosCentros && bajas == 0 && pendientes.Count == 0)
            return false;
        TodosLosCentros = todosLosCentros;
        foreach (var centroId in pendientes)
            _centros.Add(new ReglaAvisoCentroInbound(Id, centroId, hoy));
        return true;
    }

    public void Retirar()
    {
        ParaMotor().ExigirEliminable();
        if (Retirada) return;
        Retirada = true;
        Activa = false;
        Revision++;
    }

    private void ExigirEditable()
    {
        if (Retirada)
            throw new InvalidOperationException("La regla está retirada.");
    }

    private void Cambiar(ReglaAvisoInbound regla)
    {
        ExigirEditable();
        if (regla.ActivaDesde < ActivaDesde)
            throw new InvalidOperationException("La fecha de activación no puede retroceder.");
        if (Nombre == regla.Nombre && Activa == regla.Activa && ReconstruirPauta().EquivaleA(regla.Pauta))
            return;
        Aplicar(regla);
        Revision++;
    }

    private void Aplicar(ReglaAvisoInbound regla)
    {
        Nombre = regla.Nombre;
        DeSerie = regla.DeSerie;
        Activa = regla.Activa;
        ActivaDesde = regla.ActivaDesde;
        Disparador = regla.Pauta.Disparador;
        DiasUmbral = regla.Pauta.DiasUmbral;
        RepetirCadaDias = regla.Pauta.RepetirCadaDias;
        _estados = regla.Pauta.Estados.Select(e => (int)e).Order().ToArray();
        DiaResumen = regla.Pauta.DiaResumen;
    }
}

public sealed class ReglaAvisoCentroInbound : EntidadConTenant
{
    public Guid ReglaId { get; private set; }
    public Guid CentroId { get; private set; }
    public DateOnly CreadoEl { get; private set; }

    internal ReglaAvisoCentroInbound(Guid reglaId, Guid centroId, DateOnly creadoEl)
    {
        ReglaId = reglaId;
        CentroId = centroId;
        CreadoEl = creadoEl;
    }
}
