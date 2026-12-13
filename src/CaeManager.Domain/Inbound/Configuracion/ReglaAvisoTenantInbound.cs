using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Common;

namespace CaeManager.Domain.Inbound.Configuracion;

/// <summary>Configuración del Tenant TCE para sus Gestores CAE internos. Sin vínculos se aplica a todos los Centros.</summary>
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
        var fila = new ReglaAvisoTenantInbound();
        fila.Aplicar(crear(fila.Id));
        fila.Asunto = fila.Nombre;
        fila.Cuerpo = fila.Disparador == DisparadorAvisoInbound.ResumenPeriodico
            ? "Revisa el resumen semanal de requerimientos del Centro {Centro}."
            : "Revisa el requerimiento «{requerimiento}» del Centro {Centro}.";
        return fila;
    }

    public static ReglaAvisoTenantInbound Propia(string nombre, PautaAvisoInbound pauta, DateOnly hoy) =>
        Crear(id => ReglaAvisoInbound.Propia(id, nombre, pauta, hoy));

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
        ArgumentException.ThrowIfNullOrWhiteSpace(asunto);
        ArgumentException.ThrowIfNullOrWhiteSpace(cuerpo);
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

    public int ContarCentrosNoVisibles(IReadOnlySet<Guid> visibles) =>
        _centros.Count(c => !visibles.Contains(c.CentroId));

    // El servidor aporta los Centros visibles. Una ausencia en la selección solo da de baja un vínculo visible.
    public void EditarCentrosVisibles(IEnumerable<Guid> seleccion, IReadOnlySet<Guid> visibles)
    {
        ExigirEditable();
        var pendientes = seleccion.ToHashSet();
        if (pendientes.Contains(Guid.Empty) || !pendientes.IsSubsetOf(visibles))
            throw new ArgumentException("La selección contiene un Centro de Trabajo no válido.", nameof(seleccion));
        var bajas = _centros.RemoveAll(c => visibles.Contains(c.CentroId) && !pendientes.Contains(c.CentroId));
        pendientes.ExceptWith(_centros.Select(c => c.CentroId));
        if (bajas == 0 && pendientes.Count == 0)
            return;
        foreach (var centroId in pendientes)
            _centros.Add(new ReglaAvisoCentroInbound(Id, centroId));
        Revision++;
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

    internal ReglaAvisoCentroInbound(Guid reglaId, Guid centroId)
    {
        ReglaId = reglaId;
        CentroId = centroId;
    }
}
