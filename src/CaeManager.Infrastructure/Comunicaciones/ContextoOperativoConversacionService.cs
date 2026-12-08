using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Operaciones;
using CaeManager.Domain.Notificaciones;
using CaeManager.Domain.Operaciones;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Comunicaciones;

/// <summary>Resolución acotada al Tenant propietario activo. Las dimensiones diferidas nunca conceden cobertura.</summary>
public class ContextoOperativoConversacionService(CaeManagerDbContext db, ITenantActual tenantActual,
    IDirectorioUsuariosService directorio, INotificacionUsuarioRepository notificaciones, IUnitOfWork unitOfWork)
    : IContextoOperativoConversacionService
{
    public async Task<OperacionDeConversacion?> ResolverAsync(Guid propietarioTenantId, Guid? clienteEmpresarialId,
        Guid? empresaId, CancellationToken cancellationToken)
    {
        if (tenantActual.TenantId != propietarioTenantId) return null;
        var operaciones = await CargarOperacionesVigentesAsync(propietarioTenantId, cancellationToken);
        return Resolver(operaciones, clienteEmpresarialId);
    }

    /// <summary>
    /// Misma resolución que <see cref="ResolverAsync"/> para varios hilos del mismo Tenant propietario, con una sola lectura de
    /// operaciones (la bandeja de Comunicaciones resuelve el calendario de toda la página sin una consulta por hilo). Como
    /// <see cref="ResolverAsync"/>, decide por el Cliente empresarial; la Empresa del hilo no cambia el resultado.
    /// </summary>
    public async Task<IReadOnlyDictionary<CoordenadasConversacion, OperacionDeConversacion?>> ResolverVariasAsync(
        Guid propietarioTenantId, IReadOnlyCollection<CoordenadasConversacion> coordenadas, CancellationToken cancellationToken)
    {
        var resultado = new Dictionary<CoordenadasConversacion, OperacionDeConversacion?>();
        var distintas = coordenadas.Distinct().ToList();
        if (distintas.Count == 0) return resultado;
        if (tenantActual.TenantId != propietarioTenantId)
        {
            foreach (var hilo in distintas) resultado[hilo] = null;
            return resultado;
        }
        var operaciones = await CargarOperacionesVigentesAsync(propietarioTenantId, cancellationToken);
        foreach (var hilo in distintas) resultado[hilo] = Resolver(operaciones, hilo.ClienteEmpresarialId);
        return resultado;
    }

    private async Task<List<AsignacionOperacion>> CargarOperacionesVigentesAsync(Guid propietarioTenantId, CancellationToken cancellationToken)
    {
        var ahora = DateTime.UtcNow;
        // Una operación externa sin el amparo de su DelegacionTenant de origen (revocada, caducada, revocada
        // y reactivada, o sin origen) no opera el hilo ni recibe sus avisos (AmparoDeOrigen).
        return await db.AsignacionesOperacion
            .AmparadasPorSuOrigen(db.DelegacionesTenant, ahora)
            .Where(o => o.PropietarioTenantId == propietarioTenantId
            && o.Servicio == ServicioCae.Outbound && o.Estado == EstadoAsignacion.Vigente
            && o.VigenciaDesde <= ahora && (o.VigenciaHasta == null || ahora < o.VigenciaHasta))
            .ToListAsync(cancellationToken);
    }

    private static OperacionDeConversacion? Resolver(List<AsignacionOperacion> operaciones, Guid? clienteEmpresarialId)
    {
        var externas = operaciones.Where(o => !o.EsRaiz && (clienteEmpresarialId == null
            || o.AmbitoRelacionClienteId == null || o.AmbitoRelacionClienteId == clienteEmpresarialId)).ToList();
        // Sin una dimensión que identifique el hilo, una operación parcial no determina su Operador CAE.
        if (externas.Any(o => o.AmbitoCentroId != null || o.AmbitoTrabajadorId != null || o.AmbitoProyectoId != null
                             || (clienteEmpresarialId == null && o.AmbitoRelacionClienteId != null)))
            return null;
        var candidatas = externas.Where(o => o.AmbitoRelacionClienteId == null
                                              || o.AmbitoRelacionClienteId == clienteEmpresarialId).ToList();
        if (candidatas.Count == 0) candidatas = operaciones.Where(o => o.EsRaiz).ToList();
        return candidatas.Count == 1 ? new(candidatas[0].OperadorTenantId, candidatas[0].Id) : null;
    }

    public async Task AvisarCriticaAsync(OperacionDeConversacion operacion, Guid eventoId, CancellationToken cancellationToken)
    {
        var ahora = DateTime.UtcNow;
        var propietarioTenantId = tenantActual.TenantId;
        // Se revalida también el amparo de la DelegacionTenant de origen: entre la resolución y el aviso la
        // delegación ha podido revocarse o caducar, y el aviso no sale hacia un Operador CAE externo sin ella.
        if (propietarioTenantId is null || !await db.AsignacionesOperacion
                .AmparadasPorSuOrigen(db.DelegacionesTenant, ahora)
                .AnyAsync(o =>
                o.Id == operacion.AsignacionOperacionId && o.PropietarioTenantId == propietarioTenantId
                && o.OperadorTenantId == operacion.OperadorCaeTenantId && o.Servicio == ServicioCae.Outbound
                && o.Estado == EstadoAsignacion.Vigente && o.VigenciaDesde <= ahora
                && (o.VigenciaHasta == null || ahora < o.VigenciaHasta), cancellationToken))
            throw new InvalidOperationException("La Asignación de Operación ya no está vigente.");

        // Mismo patrón del aviso de apoyo de cartera: guardar primero la operación de negocio en su
        // Tenant propietario; después, avisos genéricos en el del Operador CAE. Nunca revelan el asunto ni la Empresa.
        using (AmbitoTenantExplicito.Establecer(operacion.OperadorCaeTenantId))
        {
            var equipo = new HashSet<Guid>();
            // Decisión del 10-17: el aviso de lo crítico va a la Dirección CAE y al Coordinador CAE, no a todo
            // Gestor CAE del Operador CAE (muchos no tienen Asignación de Cartera sobre esa Empresa).
            foreach (var rol in new[] { "CoordinadorCae", "DireccionCae" })
                equipo.UnionWith(await directorio.ObtenerCuentasActivasConRolAsync(operacion.OperadorCaeTenantId, rol, cancellationToken));
            if (equipo.Count == 0) throw new InvalidOperationException("El Operador CAE no tiene destinatarios activos para el aviso.");
            var avisados = await db.NotificacionesUsuario.Where(n => n.EventoOrigenId == eventoId)
                .Select(n => n.UsuarioDestinatarioId).ToListAsync(cancellationToken);
            foreach (var personaId in equipo.Except(avisados))
                notificaciones.Agregar(new NotificacionUsuario(personaId, "Conversación Crítica",
                    "Hay una conversación Crítica que requiere atención del equipo del Operador CAE. Consulta tus conversaciones autorizadas.",
                    "/comunicaciones", "Abrir conversaciones", eventoId));
            try { await unitOfWork.SaveChangesAsync(cancellationToken); }
            catch
            {
                foreach (var entrada in db.ChangeTracker.Entries<NotificacionUsuario>()
                             .Where(e => e.State == EntityState.Added && e.Entity.EventoOrigenId == eventoId).ToList())
                    entrada.State = EntityState.Detached;
                throw;
            }
        }
    }
}
