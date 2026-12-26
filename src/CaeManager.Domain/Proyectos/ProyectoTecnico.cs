using CaeManager.Domain.Common;

namespace CaeManager.Domain.Proyectos;

/// <summary>
/// Relación entre un Proyecto y un Trabajador ("técnico") que presta
/// servicio en él, con fecha de alta/baja — mismo patrón que
/// <see cref="Asignaciones.Asignacion"/> (Trabajador↔Centro). No todo
/// Trabajador con Asignación activa al Centro de un Proyecto trabaja
/// necesariamente en esa obra concreta, de ahí la relación explícita:
/// alimenta la facturación "por técnico" (<see cref="Facturacion.ConceptoFacturable.TecnicoAsignadoProyecto"/>)
/// solo en una obra: quien participa en un <see cref="TipoProyecto.Evento"/> no se factura.
/// </summary>
public class ProyectoTecnico : EntidadConTenant, IVersionable
{
    public Guid ProyectoId { get; private set; }
    public Guid TrabajadorId { get; private set; }
    public DateOnly FechaAlta { get; private set; }
    public DateOnly? FechaBaja { get; private set; }

    /// <summary>
    /// Por qué se dio de baja (D-4, #2005). Nulo mientras está activo, y también en las bajas anteriores a esta
    /// columna, de las que no consta el motivo: no se rellenan a posteriori.
    /// </summary>
    public MotivoBajaProyectoTecnico? MotivoBaja { get; private set; }

    /// <summary>
    /// Auditoría Módulo 5, hueco arquitectónico: DesasignarTecnicoProyecto no
    /// llevaba protección de concurrencia — dos gestores podían dar de baja
    /// al mismo técnico con información obsoleta sin que ninguno se enterara.
    /// No hereda de <see cref="EntidadBase"/> (eso añadiría soft delete, que
    /// esta entidad no tiene — usa FechaBaja, no EstaEliminado) — mismo
    /// patrón que AsignacionOperacion/AsignacionCartera.
    /// </summary>
    public Guid Version { get; private set; } = Guid.NewGuid();

    public bool EstaActivo => FechaBaja is null;

    private ProyectoTecnico()
    {
    }

    public ProyectoTecnico(Guid proyectoId, Guid trabajadorId, DateOnly fechaAlta)
    {
        if (proyectoId == Guid.Empty)
            throw new ArgumentException("La asignación de técnico debe tener un proyecto.", nameof(proyectoId));
        if (trabajadorId == Guid.Empty)
            throw new ArgumentException("La asignación de técnico debe tener un trabajador.", nameof(trabajadorId));

        ProyectoId = proyectoId;
        TrabajadorId = trabajadorId;
        FechaAlta = fechaAlta;
    }

    public void DarDeBaja(DateOnly fechaBaja, MotivoBajaProyectoTecnico motivo = MotivoBajaProyectoTecnico.Desasignado)
    {
        if (fechaBaja < FechaAlta)
            throw new ArgumentException("La fecha de baja no puede ser anterior a la fecha de alta.", nameof(fechaBaja));
        if (!Enum.IsDefined(motivo))
            throw new ArgumentOutOfRangeException(nameof(motivo), motivo, "Motivo de baja desconocido.");

        FechaBaja = fechaBaja;
        MotivoBaja = motivo;
    }

    /// <summary>
    /// Baja que acompaña al cierre de su Proyecto, a mano o automático: en la fecha de cierre, o en su propia alta si entró
    /// después, porque una baja no puede ser anterior al alta. Una baja anterior no se reescribe.
    /// </summary>
    public void DarDeBajaPorCierre(DateOnly fechaCierre, MotivoBajaProyectoTecnico motivo)
    {
        if (!EstaActivo) return;
        DarDeBaja(fechaCierre < FechaAlta ? FechaAlta : fechaCierre, motivo);
    }

    /// <summary>
    /// Al reabrir su Proyecto, deshace la baja que hizo el cierre a mano. Si el técnico no puede volver, la baja se queda con
    /// su fecha pero deja de ser del cierre: ninguna reapertura posterior la confunde con las del cierre que deshace.
    /// </summary>
    public void DeshacerBajaPorCierre(bool puedeVolver)
    {
        if (MotivoBaja != MotivoBajaProyectoTecnico.CierreDelProyecto) return;
        if (puedeVolver) ReactivarAlta();
        else MotivoBaja = MotivoBajaProyectoTecnico.Desasignado;
    }

    public void ReactivarAlta()
    {
        FechaBaja = null;
        MotivoBaja = null;
    }
}
