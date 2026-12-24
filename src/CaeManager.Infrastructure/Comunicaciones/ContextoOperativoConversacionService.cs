using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Operaciones;
using CaeManager.Application.Usuarios;
using CaeManager.Domain.Common;
using CaeManager.Domain.Notificaciones;
using CaeManager.Domain.Operaciones;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Comunicaciones;

/// <summary>Resolución acotada al Tenant propietario activo. Las dimensiones diferidas nunca conceden cobertura.</summary>
public class ContextoOperativoConversacionService(CaeManagerDbContext db, ITenantActual tenantActual,
    IDirectorioUsuariosService directorio, INotificacionUsuarioRepository notificaciones, IUnitOfWork unitOfWork,
    ITransaccionDeComando transaccion)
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
        // Dentro de una transacción ajena, un fallo al guardar los avisos solo desharía ese guardado: quien la abrió podría
        // confirmar el evento sin avisos. Sin tocar nada, sigue pendiente y lo recoge el proceso de fondo.
        if (db.Database.CurrentTransaction is not null)
            throw new InvalidOperationException("El aviso de una conversación Crítica necesita su propia transacción.");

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

        // Se lee antes de abrir la transacción: dentro de ella la conexión conserva el Tenant propietario y la RLS no deja
        // ver las filas del Tenant del Operador CAE.
        var equipo = new HashSet<Guid>();
        List<Guid> avisados;
        using (AmbitoTenantExplicito.Establecer(operacion.OperadorCaeTenantId))
        {
            // Decisión del 10-17: el aviso de lo crítico va a la Dirección CAE y al Coordinador CAE, no a todo
            // Gestor CAE del Operador CAE (muchos no tienen Asignación de Cartera sobre esa Empresa).
            foreach (var rol in new[] { "CoordinadorCae", "DireccionCae" })
                equipo.UnionWith(await directorio.ObtenerCuentasActivasConRolAsync(operacion.OperadorCaeTenantId, rol, cancellationToken));
            // Decisión del 2026-12-24: sin ninguna de esas cuentas, al Administrador del Tenant del Operador CAE, que puede
            // darlas de alta. Nunca al del Tenant propietario cuando el Operador CAE es externo.
            if (equipo.Count == 0)
                equipo.UnionWith(await directorio.ObtenerCuentasActivasConRolAsync(
                    operacion.OperadorCaeTenantId, AutoridadSobreCuentas.Administrador, cancellationToken));
            if (equipo.Count == 0) throw new InvalidOperationException("El Operador CAE no tiene destinatarios activos para el aviso.");
            avisados = await db.NotificacionesUsuario.Where(n => n.EventoOrigenId == eventoId)
                .Select(n => n.UsuarioDestinatarioId).ToListAsync(cancellationToken);
        }

        await transaccion.EjecutarAsync(async ct =>
        {
            // Si quien llama ya la tiene cargada, EF devuelve esa copia y el guardado compara la versión que él leyó.
            var conversacion = await db.Conversaciones.SingleOrDefaultAsync(
                c => c.TenantId == propietarioTenantId && c.AvisoCriticaPendienteId == eventoId, ct);
            // Otro proceso ya avisó de este evento, o la conversación dejó de ser Crítica.
            if (conversacion is null) return Result.Exito();

            // La versión no basta: un reintento de la transacción vuelve a cargar la conversación, ya reasignada.
            var operaciones = await CargarOperacionesVigentesAsync(conversacion.TenantId, ct);
            if (Resolver(operaciones, conversacion.ClienteId) != operacion)
                throw new InvalidOperationException("El Operador CAE del aviso ya no lleva la conversación.");

            // Primero la conversación: el guardado compara su versión y retiene su fila hasta el final de la transacción.
            // Quien la reasigna a la vez choca con este guardado o espera a que el aviso esté confirmado.
            conversacion.ConfirmarAvisoCritica(eventoId);
            await unitOfWork.SaveChangesAsync(ct);

            // Avisos genéricos en el Tenant del Operador CAE. Nunca revelan el asunto ni la Empresa.
            using (AmbitoTenantExplicito.Establecer(operacion.OperadorCaeTenantId))
            {
                foreach (var personaId in equipo.Except(avisados))
                    notificaciones.Agregar(new NotificacionUsuario(personaId, "Conversación Crítica",
                        "Hay una conversación Crítica que requiere atención del equipo del Operador CAE. Consulta tus conversaciones autorizadas.",
                        "/comunicaciones", "Abrir conversaciones", eventoId));
                await unitOfWork.SaveChangesAsync(ct);
            }
            return Result.Exito();
        }, cancellationToken);
    }
}
