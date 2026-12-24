using System.Linq.Expressions;

namespace CaeManager.Domain.Proyectos;

/// <summary>
/// Única definición de qué obras facturan técnicos asignados en un mes. La usan las dos consultas que los cuentan: el
/// resumen de facturación por Cliente empresarial y la facturación estimada del catálogo de KPI.
///
/// <para>
/// Una obra cuenta en todos los meses hasta el de su cierre, ese incluido, aunque sus técnicos sigan sin fecha de baja;
/// desde el mes siguiente ya no. Reabrirla borra la fecha de cierre y vuelve a contar. Un Proyecto de tipo Evento no se
/// factura (decisión de producto de 2026-10-15).
/// </para>
/// </summary>
public static class ObraFacturable
{
    /// <summary>
    /// Predicado traducible a SQL: obra sin cerrar, o cerrada el día <paramref name="inicioDelMes"/> o después.
    /// </summary>
    public static Expression<Func<Proyecto, bool>> EnMesQueEmpiezaEl(DateOnly inicioDelMes) => proyecto =>
        proyecto.Tipo != TipoProyecto.Evento
        && (proyecto.FechaCierreReal == null || proyecto.FechaCierreReal >= inicioDelMes);
}
