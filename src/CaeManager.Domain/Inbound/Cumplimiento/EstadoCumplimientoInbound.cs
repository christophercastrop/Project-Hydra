using CaeManager.Domain.Common;

namespace CaeManager.Domain.Inbound.Cumplimiento;

/// <summary>Último valor observado de un requisito de una participación en el Tenant TCE.</summary>
public sealed class EstadoCumplimientoInbound : EntidadConTenant
{
    public Guid ContratoAccesoId { get; private set; }
    public Guid ParticipacionId { get; private set; }
    public Guid EmpresaContratistaId { get; private set; }
    /// <summary>El id de origen del Trabajador, o <see cref="Guid.Empty"/> para la Empresa contratista.</summary>
    public Guid TrabajadorOrigenId { get; private set; }
    public Guid TipoDocumentoId { get; private set; }
    /// <summary>Código del valorador. Nulo desde que el requisito deja de formar parte de la proyección.</summary>
    public string? Estado { get; private set; }
    public string? Causa { get; private set; }
    public DateOnly? Vencimiento { get; private set; }
    public int Revision { get; private set; }
    /// <summary>Protección persistente ante cambios en los tipos o la retirada del requisito.</summary>
    public bool SoloEstadoActual { get; private set; }

    private EstadoCumplimientoInbound() { }

    public EstadoCumplimientoInbound(Guid contratoId, Guid participacionId, Guid empresaContratistaId,
        Guid trabajadorOrigenId, Guid tipoDocumentoId)
    {
        ContratoAccesoId = contratoId;
        ParticipacionId = participacionId;
        EmpresaContratistaId = empresaContratistaId;
        TrabajadorOrigenId = trabajadorOrigenId;
        TipoDocumentoId = tipoDocumentoId;
    }

    public CambioCumplimientoInbound? Aplicar(
        string? estado, string? causa, DateOnly? vencimiento, DateOnly fecha, bool revelaSalud = false, bool guardarHistorial = true)
    {
        var soloEstadoActual = SoloEstadoActual || revelaSalud;
        if (soloEstadoActual)
        {
            causa = null;
            vencimiento = null;
        }

        if (Estado == estado && Causa == causa && Vencimiento == vencimiento && SoloEstadoActual == soloEstadoActual)
            return null;

        Estado = estado;
        Causa = causa;
        Vencimiento = vencimiento;
        SoloEstadoActual = soloEstadoActual;
        Revision++;
        return SoloEstadoActual || !guardarHistorial ? null : new CambioCumplimientoInbound(this, fecha, estado, causa, vencimiento);
    }

    public CambioCumplimientoInbound? RegistrarCambioHistorico(string? estado, string? causa, DateOnly? vencimiento, DateOnly fecha)
    {
        if (SoloEstadoActual)
            return null;

        Revision++;
        return new CambioCumplimientoInbound(this, fecha, estado, causa, vencimiento);
    }
}

/// <summary>Una transición observada o reconstruida. La revisión ordena los cambios del mismo día de negocio.</summary>
public sealed class CambioCumplimientoInbound : EntidadConTenant
{
    public Guid EstadoCumplimientoId { get; private set; }
    public int Revision { get; private set; }
    public DateOnly FechaEfecto { get; private set; }
    public string? Estado { get; private set; }
    public string? Causa { get; private set; }
    public DateOnly? Vencimiento { get; private set; }

    private CambioCumplimientoInbound() { }

    internal CambioCumplimientoInbound(EstadoCumplimientoInbound fila, DateOnly fecha, string? estado, string? causa, DateOnly? vencimiento)
    {
        EstadoCumplimientoId = fila.Id;
        Revision = fila.Revision;
        FechaEfecto = fecha;
        Estado = estado;
        Causa = causa;
        Vencimiento = vencimiento;
    }
}
