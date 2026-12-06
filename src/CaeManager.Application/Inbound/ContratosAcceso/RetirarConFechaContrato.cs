using System.Data.Common;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso;

/// <summary>
/// Lo común de las escrituras con fecha del contrato de acceso (B15b-5): sus ajustes de requisito y sus Actividades.
/// </summary>
public static class RetirarConFechaContrato
{
    /// <summary><c>exclusion_violation</c> de PostgreSQL.</summary>
    private const string ViolacionDeExclusion = "23P01";

    /// <summary>
    /// Si el guardado chocó con una restricción de exclusión sobre el periodo: dos ajustes de la misma clave, o dos veces la
    /// misma Actividad, que valdrían a la vez algún día en el contrato (migración
    /// <c>RetirarConFechaAjustesYActividadesContrato</c>), o dos «No aplica» del mismo requisito y sujeto (migración
    /// <c>ExcluyeDosNoAplicaVigentes</c>). El dominio no lo ve porque mira una sola fila; quien lo atrapa lo
    /// responde como error de negocio, no como un 500. Las tablas de estas escrituras no tienen otra restricción de exclusión,
    /// así que no hace falta el nombre de la restricción, que Application no ve (no depende de Npgsql).
    /// </summary>
    public static bool EsSolape(DbUpdateException excepcion) =>
        excepcion.InnerException is DbException { SqlState: ViolacionDeExclusion };
}
