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

    /// <summary>Tras un hueco, el valor anterior ya no es una observación de la cobertura actual.</summary>
    public void InterrumpirCobertura()
    {
        if (Estado is null)
            return;

        Estado = null;
        Causa = null;
        Vencimiento = null;
        Revision++;
    }

    /// <summary>
    /// Devuelve la transición que hay que guardar, o nada si no cambia o el requisito solo conserva el estado actual. La
    /// retirada (<paramref name="estado"/> nulo, sin causa ni vencimiento) deja la proyección sin estado y también escribe
    /// su fila de historial, para que la consulta a fecha no devuelva el estado anterior en los días posteriores
    /// (DECISION_LOG, B-3 corregida el 2026-12-12).
    /// </summary>
    public CambioCumplimientoInbound? Aplicar(
        string? estado, string? causa, DateOnly? vencimiento, DateOnly fecha, bool revelaSalud = false)
    {
        if (ContratoAccesoId == Guid.Empty || ParticipacionId == Guid.Empty
            || EmpresaContratistaId == Guid.Empty || TipoDocumentoId == Guid.Empty)
            throw new InvalidOperationException(
                "El cumplimiento requiere identificar el contrato de acceso, la Participación, la Empresa contratista y el tipo de documento.");
        if (estado is null && (causa is not null || vencimiento is not null))
            throw new ArgumentException("La retirada de un requisito no admite causa ni vencimiento.");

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
        return SoloEstadoActual ? null : new CambioCumplimientoInbound(this, fecha);
    }
}

/// <summary>Una transición observada. La revisión ordena los cambios del mismo día de negocio.</summary>
public sealed class CambioCumplimientoInbound : EntidadConTenant
{
    public Guid EstadoCumplimientoId { get; private set; }
    public int Revision { get; private set; }
    public DateOnly FechaEfecto { get; private set; }
    public string? Estado { get; private set; }
    public string? Causa { get; private set; }
    public DateOnly? Vencimiento { get; private set; }

    // El escritor anterior omite esta marca. La base fecha entonces el cambio al insertarlo.
    public bool FechadoAlProcesar { get; private set; } = true;

    private CambioCumplimientoInbound() { }

    internal CambioCumplimientoInbound(EstadoCumplimientoInbound estado, DateOnly fecha)
    {
        EstadoCumplimientoId = estado.Id;
        Revision = estado.Revision;
        FechaEfecto = fecha;
        Estado = estado.Estado;
        Causa = estado.Causa;
        Vencimiento = estado.Vencimiento;
    }
}
