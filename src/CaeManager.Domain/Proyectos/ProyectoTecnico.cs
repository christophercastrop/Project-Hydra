using System.Linq.Expressions;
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
    /// Única definición de qué técnicos cuentan en un mes facturable, traducible a SQL. Va siempre con
    /// <see cref="Proyecto.ObraFacturableEnMesQueEmpiezaEl"/>: quien no llegó a empezar antes del cierre lo descarta quien une las dos.
    ///
    /// <para>
    /// La baja es el primer día que ya no se está, y <paramref name="primeraBajaQueCuenta"/> dice desde cuál se cobra el mes. La que
    /// acompaña al cierre de la obra lleva el último día abierto, así que el cierre del día 1 cuenta para quien ya estaba de alta.
    /// </para>
    ///
    /// <para>Desde enero de 2027 la baja debe ser posterior al alta incluso por cierre de obra. Si se elimina al Trabajador antes de empezar,
    /// la baja se guarda en la fecha de alta y tampoco se cobra. Los meses anteriores conservan su cálculo.</para>
    /// </summary>
    public static Expression<Func<ProyectoTecnico, bool>> FacturableEnMes(DateOnly inicio, DateOnly fin, DateOnly primeraBajaQueCuenta) => tecnico =>
        tecnico.FechaAlta <= fin
        && (tecnico.FechaBaja == null
            || ((primeraBajaQueCuenta == inicio || tecnico.FechaBaja > tecnico.FechaAlta)
                && (tecnico.FechaBaja >= primeraBajaQueCuenta
                    || (tecnico.FechaBaja >= inicio && tecnico.MotivoBaja == MotivoBajaProyectoTecnico.CierreDelProyecto))));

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
    /// Baja porque se elimina al Trabajador: ese día es el primero que ya no está, o el de su alta si aún no había empezado. Una
    /// baja ya cumplida no se toca. Una con fecha futura se adelanta, también la del cierre de un Proyecto que aún no ha llegado.
    /// </summary>
    public void DarDeBajaPorEliminacion(DateOnly fecha)
    {
        if (FechaBaja <= fecha) return;
        DarDeBaja(fecha < FechaAlta ? FechaAlta : fecha);
    }

    /// <summary>
    /// Al reabrir su Proyecto, deshace la baja que hizo el cierre a mano. Si el técnico no puede volver, la baja se queda pero
    /// deja de ser del cierre: ninguna reapertura posterior la confunde con las del cierre que deshace.
    ///
    /// <para>
    /// Con el motivo cambia lo que dice la fecha: la del cierre era el último día que estuvo y la de una desasignación es el
    /// primero que ya no está, así que pasa al día siguiente y el mes del cierre se sigue facturando igual. Los cierres anteriores
    /// a <see cref="PrimerCierreQuePasaAlDiaSiguiente"/> conservan su fecha: en sus meses la baja del día 1 aún cuenta, y moverla
    /// cobraría uno más. Tampoco se mueve la baja de quien entró después del cierre o, desde enero de 2027, el mismo día
    /// del cierre. Moverla convertiría un alta sin días facturables en una de un día.
    /// </para>
    /// </summary>
    public void DeshacerBajaPorCierre(bool puedeVolver, DateOnly fechaCierre)
    {
        if (MotivoBaja != MotivoBajaProyectoTecnico.CierreDelProyecto) return;
        if (puedeVolver)
        {
            ReactivarAlta();
            return;
        }

        MotivoBaja = MotivoBajaProyectoTecnico.Desasignado;
        if (FechaBaja != fechaCierre || fechaCierre < PrimerCierreQuePasaAlDiaSiguiente) return;
        if (FechaAlta == fechaCierre && fechaCierre > PrimerCierreQuePasaAlDiaSiguiente) return;

        FechaBaja = fechaCierre.AddDays(1);
    }

    /// <summary>El día anterior al primer mes en el que darse de baja el día 1 ya no cuenta (enero de 2027).</summary>
    private static readonly DateOnly PrimerCierreQuePasaAlDiaSiguiente = new(2026, 12, 31);

    public void ReactivarAlta()
    {
        FechaBaja = null;
        MotivoBaja = null;
    }
}
