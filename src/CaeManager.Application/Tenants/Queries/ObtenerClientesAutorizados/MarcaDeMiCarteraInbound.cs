using CaeManager.Application.Operaciones;
using CaeManager.Domain.Operaciones;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Tenants.Queries.ObtenerClientesAutorizados;

/// <summary>
/// La marca «es de mi cartera» de las entradas Inbound del selector (<see cref="ClienteAutorizadoDto.EsDeMiCartera"/>;
/// Q25, opción B, PR-4 del diseño; IN-D6). En la opción B la Asignación de Cartera Inbound deja de intervenir en la
/// autorización y el alcance y se queda como cola por defecto: este es su lector de presentación, aparte para que el
/// ratchet de catálogos de asignación (<c>AccesoRestringidoACatalogosDeAsignacionTests</c>) autorice solo esta consulta
/// y no el handler entero. No decide qué entradas salen: eso lo decide
/// <see cref="TenantsBeneficiariosAutorizados.OperacionesInboundQueAutorizan"/>, y aquí solo se pinta.
/// </summary>
internal static class MarcaDeMiCarteraInbound
{
    /// <summary>
    /// Los Tenants en los que la persona tiene una Asignación de Cartera vigente (vigencia semiabierta, como
    /// <see cref="AsignacionResponsabilidad.EstaVigenteEn"/>) colgada de una de <paramref name="operacionesQueAutorizan"/>,
    /// las Asignaciones de Operación Inbound que ya deciden las entradas (vigentes, amparadas, no raíz, del Operador CAE
    /// de origen y sin suspensión). Una cartera de otra persona, de otro Operador CAE, no vigente, de otro servicio o
    /// colgada de una Asignación de Operación que no autoriza la entrada no marca.
    /// </summary>
    public static async Task<HashSet<Guid>> TenantsAsync(
        IOperacionesQueryContext operaciones, IQueryable<AsignacionOperacion> operacionesQueAutorizan,
        Guid usuarioId, Guid tenantOrigenId, DateTime ahora, CancellationToken cancellationToken) =>
        // Acotada a mano a la posición de quien llama (los catálogos de asignación están fuera del filtro global de
        // Tenant): su propia cartera (UsuarioId) y su Operador CAE de origen (OperadorTenantId), y al servicio Inbound
        // por el Servicio de su Asignación de Operación (ADR-013 § 4.6). El OperadorTenantId de la cartera se copia de su
        // operación en el dominio (AsignacionCartera), sin FK ni CHECK que lo ate: la FK solo ata
        // (AsignacionOperacionId, PropietarioTenantId). El filtro es la posición del Operador CAE que exige el ratchet, y
        // hace falta: la política RLS de los catálogos también deja ver, por PropietarioTenantId, las carteras de
        // cualquier Operador CAE sobre el Tenant activo, y es este filtro el que las excluye.
        (await (from cartera in operaciones.AsignacionesCartera
                join operacion in operaciones.AsignacionesOperacion on cartera.AsignacionOperacionId equals operacion.Id
                where operacion.Servicio == ServicioCae.Inbound
                      && cartera.UsuarioId == usuarioId
                      && cartera.OperadorTenantId == tenantOrigenId
                      && cartera.Estado == EstadoAsignacion.Vigente
                      && cartera.VigenciaDesde <= ahora
                      && (cartera.VigenciaHasta == null || ahora < cartera.VigenciaHasta)
                      && operacionesQueAutorizan.Any(autoriza => autoriza.Id == operacion.Id)
                select cartera.PropietarioTenantId)
            .ToListAsync(cancellationToken))
        .ToHashSet();
}
