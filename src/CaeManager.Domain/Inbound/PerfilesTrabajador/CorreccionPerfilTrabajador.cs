using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.CatalogoBase;

namespace CaeManager.Domain.Inbound.PerfilesTrabajador;

/// <summary>
/// Sustitución completa del Perfil del Trabajador para un contrato del Tenant TCE propietario.
/// Los identificadores de origen corresponden al Tenant TEC. La corrección nunca contiene el convenio.
/// Cada cambio añade una revisión, incluso si sustituye otra prevista para mañana.
/// La corrección sobrevive a la anonimización del Trabajador en el Tenant TEC.
/// Antes de abrir la escritura (IN-43.3) debe decidirse su conservación en el Tenant TCE.
/// </summary>
public sealed class CorreccionPerfilTrabajador : EntidadConTenant, IPropiedadesSensiblesAuditoria
{
    private Guid[] _actividadIds = [];
    private Guid[] _riesgoIds = [];

    public Guid ContratoAccesoId { get; private set; }
    public Guid TenantOrigenId { get; private set; }
    public Guid TrabajadorOrigenId { get; private set; }
    public bool Retirada { get; private set; }
    public int Revision { get; private set; }
    public DateOnly VigenteDesde { get; private set; }
    public Guid PuestoId { get; private set; }
    public Guid[] ActividadIds => [.. _actividadIds];
    public Guid[] RiesgoIds => [.. _riesgoIds];

    IReadOnlyCollection<string> IPropiedadesSensiblesAuditoria.PropiedadesSensiblesAuditoria =>
        [nameof(TrabajadorOrigenId), nameof(PuestoId), nameof(ActividadIds), nameof(RiesgoIds)];

    private CorreccionPerfilTrabajador()
    {
    }

    /// <summary>El día de negocio de Madrid lo aporta quien llama.</summary>
    public static CorreccionPerfilTrabajador Corregir(
        Guid contratoAccesoId, Guid tenantOrigenId, Guid trabajadorOrigenId, PuestoCatalogo puesto,
        IReadOnlyCollection<Guid> actividadIds, IReadOnlyCollection<Guid> riesgoIds, DateOnly hoy)
    {
        if (contratoAccesoId == Guid.Empty || tenantOrigenId == Guid.Empty || trabajadorOrigenId == Guid.Empty)
            throw new ArgumentException("Indica el contrato de acceso, el Tenant TEC y el Trabajador.");
        ArgumentNullException.ThrowIfNull(puesto);
        if (!puesto.Activo)
            throw new InvalidOperationException("Un puesto retirado no admite una corrección nueva.");

        return new CorreccionPerfilTrabajador
        {
            ContratoAccesoId = contratoAccesoId,
            TenantOrigenId = tenantOrigenId,
            TrabajadorOrigenId = trabajadorOrigenId,
            Revision = 1,
            VigenteDesde = hoy,
            PuestoId = puesto.Id,
            _actividadIds = Referencias(actividadIds, nameof(actividadIds)),
            _riesgoIds = Referencias(riesgoIds, nameof(riesgoIds)),
        };
    }

    /// <summary>Se cambia sobre la última revisión, incluida la prevista para mañana.</summary>
    public CorreccionPerfilTrabajador Cambiar(
        PuestoCatalogo puesto, IReadOnlyCollection<Guid> actividadIds, IReadOnlyCollection<Guid> riesgoIds, DateOnly hoy)
    {
        var manana = hoy.AddDays(1);
        if (manana < VigenteDesde)
            throw new InvalidOperationException("La corrección no puede retroceder a una fecha anterior a la última revisión.");
        var siguiente = Corregir(ContratoAccesoId, TenantOrigenId, TrabajadorOrigenId, puesto, actividadIds, riesgoIds, manana);
        siguiente.Revision = checked(Revision + 1);
        return siguiente;
    }

    /// <summary>Una revisión de retirada conserva el historial sin hacer efectiva una revisión anterior.</summary>
    public CorreccionPerfilTrabajador Retirar(DateOnly hoy)
    {
        if (Retirada || hoy.AddDays(1) < VigenteDesde)
            throw new InvalidOperationException("La corrección no admite esa retirada.");
        return new CorreccionPerfilTrabajador
        {
            ContratoAccesoId = ContratoAccesoId,
            TenantOrigenId = TenantOrigenId,
            TrabajadorOrigenId = TrabajadorOrigenId,
            Revision = checked(Revision + 1),
            VigenteDesde = hoy.AddDays(1),
            PuestoId = PuestoId,
            Retirada = true
        };
    }

    private static Guid[] Referencias(IReadOnlyCollection<Guid> ids, string parametro)
    {
        ArgumentNullException.ThrowIfNull(ids, parametro);
        if (ids.Contains(Guid.Empty))
            throw new ArgumentException("Cada referencia del catálogo debe tener identificador.", parametro);
        return ids.Distinct().Order().ToArray();
    }
}
