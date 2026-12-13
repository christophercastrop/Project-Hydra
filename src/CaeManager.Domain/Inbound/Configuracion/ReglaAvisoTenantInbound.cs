using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Common;

namespace CaeManager.Domain.Inbound.Configuracion;

/// <summary>Configuración del Tenant TCE. La misma regla puede aplicarse a varios grupos de destino.</summary>
public sealed class ReglaAvisoTenantInbound : EntidadConTenant, IPropiedadesSensiblesAuditoria
{
    private int[] _estados = [];

    public string Nombre { get; private set; } = null!;
    public bool DeSerie { get; private set; }
    public bool Activa { get; private set; }
    public DateOnly ActivaDesde { get; private set; }
    public DisparadorAvisoInbound Disparador { get; private set; }
    public int DiasUmbral { get; private set; }
    public int RepetirCadaDias { get; private set; }
    public int[] Estados => [.. _estados];
    public DayOfWeek? DiaResumen { get; private set; }
    public bool Retirada { get; private set; }
    public int Revision { get; private set; } = 1;

    IReadOnlyCollection<string> IPropiedadesSensiblesAuditoria.PropiedadesSensiblesAuditoria => [nameof(Nombre)];

    private ReglaAvisoTenantInbound()
    {
    }

    private static ReglaAvisoTenantInbound Crear(Func<Guid, ReglaAvisoInbound> crear)
    {
        var fila = new ReglaAvisoTenantInbound();
        fila.Aplicar(crear(fila.Id));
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

    public void Retirar()
    {
        ParaMotor().ExigirEliminable();
        if (Retirada) return;
        Retirada = true;
        Activa = false;
        Revision++;
    }

    private void Cambiar(ReglaAvisoInbound regla)
    {
        if (Retirada)
            throw new InvalidOperationException("La regla está retirada.");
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
