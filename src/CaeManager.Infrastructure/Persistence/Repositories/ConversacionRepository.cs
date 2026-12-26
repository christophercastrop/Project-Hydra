using System.Security.Cryptography;
using System.Text;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Integraciones;
using CaeManager.Infrastructure.Persistence.Interceptors;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace CaeManager.Infrastructure.Persistence.Repositories;

public partial class ConversacionRepository(CaeManagerDbContext dbContext) : IConversacionRepository, IMensajesExternosIngeridos
{
    public Task<Conversacion?> ObtenerUltimaCerradaPorHiloExternoAsync(
        Guid conexionIntegracionId, string hiloExternoId, CancellationToken cancellationToken = default) =>
        dbContext.Conversaciones
            .Where(c => c.ConexionIntegracionId == conexionIntegracionId && c.HiloExternoId == hiloExternoId
                        && c.Estado == EstadoConversacion.Cerrada)
            .OrderByDescending(c => c.EstadoDesdeUtc)
            .ThenByDescending(c => c.Id)
            .FirstOrDefaultAsync(cancellationToken);

    public Task<Conversacion?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        dbContext.Conversaciones
            .Include(c => c.Mensajes).ThenInclude(m => m.Adjuntos)
            .Include(c => c.Participantes)
            .FirstOrDefaultAsync(c => c.Id == id, cancellationToken);

    public async Task<Conversacion?> ObtenerActualPorIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await SoltarCargadasSinCambiosAsync(id, cancellationToken);
        return await ObtenerPorIdAsync(id, cancellationToken);
    }

    public Task<AnclaGuardadaConversacion?> ObtenerAnclaGuardadaAsync(Guid id, CancellationToken cancellationToken = default) =>
        dbContext.Conversaciones.AsNoTracking()
            .Where(c => c.Id == id)
            .Select(c => new AnclaGuardadaConversacion(
                c.ClienteId, c.EmpresaId, c.ConexionIntegracionId, c.Version, c.Estado, c.EstadoDesdeUtc,
                dbContext.EventosConversacion.Any(e => e.Tipo == TipoEventoConversacion.ConversacionVinculada && e.ReferenciaId == c.Id)
                && !dbContext.Mensajes.Any(m => m.ConversacionId == c.Id && m.Direccion == DireccionMensaje.Entrante)))
            .FirstOrDefaultAsync(cancellationToken);

    public bool HayCambiosPendientes() => dbContext.ChangeTracker.HasChanges();

    public bool TieneCambiosPendientes(Guid id)
    {
        var entradas = dbContext.ChangeTracker.Entries().ToList();
        if (EntradasPorConversacion(entradas).Any(e => e.ConversacionId == id && e.Entrada.State != EntityState.Unchanged))
            return true;

        // Un Adjunto se puede cargar sin su Mensaje (AdjuntoMensajeRepository), y entonces no se sabe de qué conversación es.
        var mensajes = entradas.Select(e => e.Entity).OfType<Mensaje>().Select(m => m.Id).ToHashSet();
        return entradas.Any(e => e.State != EntityState.Unchanged && e.Entity is AdjuntoMensaje a && !mensajes.Contains(a.MensajeId));
    }

    /// <summary>
    /// Un UPDATE que deja la misma <c>Version</c>, con la original en el WHERE (<see cref="ConcurrenciaOptimistaInterceptor"/>
    /// no la renueva). Bloquea la fila hasta confirmar: el guardado simultáneo de otra persona espera y encuentra la misma versión.
    /// </summary>
    public void ExigirMismaVersionAlGuardar(Conversacion conversacion)
    {
        dbContext.Entry(conversacion).Property(c => c.Version).IsModified = true;
        dbContext.VersionesQueSoloSeComparan.Add(conversacion);
    }

    /// <summary>Marcar la versión como modificada, sin pedir que solo se compare, basta: el interceptor la renueva.</summary>
    public void RenovarVersionAlGuardar(Conversacion conversacion)
    {
        dbContext.VersionesQueSoloSeComparan.Remove(conversacion);
        dbContext.Entry(conversacion).Property(c => c.Version).IsModified = true;
    }

    public void GuardarSoloLoAnadido(Conversacion conversacion)
    {
        dbContext.VersionesQueSoloSeComparan.Remove(conversacion);
        // Antes de deshacer: detecta los hijos nuevos y lo que añadirlos haya cambiado en la raíz.
        dbContext.ChangeTracker.DetectChanges();
        foreach (var propiedad in dbContext.Entry(conversacion).Properties.Where(p => p.IsModified).ToList())
        {
            propiedad.CurrentValue = propiedad.OriginalValue;
            propiedad.IsModified = false;
        }
    }

    /// <summary>
    /// Desacopla el agregado cargado, para que la consulta siguiente lo materialice de nuevo: EF no reemplaza los valores
    /// de una instancia rastreada, y <c>ReloadAsync</c> de la raíz no trae mensajes nuevos ni quita los que se fueron. Se
    /// desacopla entero, y no hijo a hijo, porque un hijo suelto seguiría en la colección de su raíz rastreada y el
    /// siguiente DetectChanges lo volvería a adjuntar (ver <see cref="ConcurrenciaContexto"/>). Alcanza también a la otra
    /// conversación cargada cuyos mensajes ya cuelgan de esta en la base (vincular los movió). Un agregado con algo
    /// pendiente de guardar no se toca, y el resto del contexto tampoco: por eso no se usa <c>ChangeTracker.Clear</c>.
    /// </summary>
    private async Task SoltarCargadasSinCambiosAsync(Guid id, CancellationToken cancellationToken)
    {
        // Entries() detecta cambios: una mutación aún sin detectar cuenta como pendiente.
        var entradas = dbContext.ChangeTracker.Entries().ToList();
        var conversacionPorMensaje = entradas.Select(e => e.Entity).OfType<Mensaje>().ToDictionary(m => m.Id, m => m.ConversacionId);

        var afectadas = new HashSet<Guid> { id };
        var deOtras = conversacionPorMensaje.Where(m => m.Value != id).Select(m => m.Key).ToList();
        if (deOtras.Count > 0)
        {
            var movidos = await dbContext.Mensajes.AsNoTracking()
                .Where(m => m.ConversacionId == id && deOtras.Contains(m.Id))
                .Select(m => m.Id)
                .ToListAsync(cancellationToken);
            afectadas.UnionWith(movidos.Select(m => conversacionPorMensaje[m]));
        }

        foreach (var agregado in EntradasPorConversacion(entradas)
                     .Where(e => afectadas.Contains(e.ConversacionId))
                     .GroupBy(e => e.ConversacionId))
        {
            if (agregado.Any(e => e.Entrada.State != EntityState.Unchanged))
                continue;
            foreach (var (entrada, _) in agregado)
                entrada.State = EntityState.Detached;
        }
    }

    /// <summary>Lo rastreado que forma parte de una conversación (raíz, Mensajes, Adjuntos, Participantes y cambios de estado), con la suya.</summary>
    private static List<(EntityEntry Entrada, Guid ConversacionId)> EntradasPorConversacion(IReadOnlyCollection<EntityEntry> entradas)
    {
        var conversacionPorMensaje = entradas.Select(e => e.Entity).OfType<Mensaje>().ToDictionary(m => m.Id, m => m.ConversacionId);
        return entradas
            .Select(e => (Entrada: e, ConversacionId: e.Entity switch
            {
                Conversacion c => c.Id,
                Mensaje m => m.ConversacionId,
                AdjuntoMensaje a => conversacionPorMensaje.TryGetValue(a.MensajeId, out var deMensaje) ? deMensaje : (Guid?)null,
                ParticipanteConversacion p => p.ConversacionId,
                CambioEstadoConversacion cambio => cambio.ConversacionId,
                _ => null
            }))
            .Where(e => e.ConversacionId is not null)
            .Select(e => (e.Entrada, e.ConversacionId!.Value))
            .ToList();
    }

    public Task<Conversacion?> ObtenerPorHiloExternoAsync(
        Guid conexionIntegracionId, string hiloExternoId, CancellationToken cancellationToken = default) =>
        dbContext.Conversaciones
            .Include(c => c.Mensajes).ThenInclude(m => m.Adjuntos)
            .Include(c => c.Participantes)
            .FirstOrDefaultAsync(c => c.ConexionIntegracionId == conexionIntegracionId && c.HiloExternoId == hiloExternoId
                                     && c.Estado != EstadoConversacion.Cerrada, cancellationToken);

    public void AvisarDeArchivosSinGuardar(Mensaje mensaje, int cuantos)
    {
        for (var archivo = 0; archivo < cuantos; archivo++)
            Avisar(mensaje, TipoEventoConversacion.AdjuntosSinGuardar);
    }

    public void AvisarDeCorreoSinCompletar(Mensaje mensaje) => Avisar(mensaje, TipoEventoConversacion.CorreoSinCompletar);

    private void Avisar(Mensaje mensaje, TipoEventoConversacion tipo) =>
        dbContext.EventosConversacion.Add(new EventoConversacion(mensaje.ConversacionId, tipo, mensaje.Id, mensaje.FechaUtc));

    public async Task<(Conversacion Conversacion, Mensaje Mensaje, IReadOnlyList<EntidadConTenant> Avisos)?> ObtenerConCorreoSinCompletarAsync(
        string mensajeExternoId, CancellationToken cancellationToken = default)
    {
        var aviso = await dbContext.EventosConversacion
            .Where(e => e.Tipo == TipoEventoConversacion.CorreoSinCompletar
                && dbContext.Mensajes.Any(m => m.Id == e.ReferenciaId
                    && m.ConversacionId == e.ConversacionId && m.MensajeExternoId == mensajeExternoId))
            .FirstOrDefaultAsync(cancellationToken);
        if (aviso is null)
            return null;

        var conversacion = await dbContext.Conversaciones
            .Include(c => c.Mensajes).ThenInclude(m => m.Adjuntos)
            .Include(c => c.Participantes)
            .SingleAsync(c => c.Id == aviso.ConversacionId, cancellationToken);
        return (conversacion, conversacion.Mensajes.Single(m => m.Id == aviso.ReferenciaId), [aviso]);
    }

    public async Task<(Conversacion Conversacion, Mensaje Mensaje, IReadOnlyList<EntidadConTenant> Avisos)?> ObtenerConArchivosSinGuardarAsync(
        string mensajeExternoId, CancellationToken cancellationToken = default)
    {
        var mensaje = await dbContext.Mensajes.Include(m => m.Adjuntos)
            .FirstOrDefaultAsync(m => m.MensajeExternoId == mensajeExternoId, cancellationToken);
        if (mensaje is null)
            return null;

        var avisos = await dbContext.EventosConversacion
            .Where(e => e.ConversacionId == mensaje.ConversacionId
                && e.Tipo == TipoEventoConversacion.AdjuntosSinGuardar && e.ReferenciaId == mensaje.Id)
            .ToListAsync(cancellationToken);
        if (avisos.Count == 0)
            return null;

        var conversacion = await dbContext.Conversaciones.SingleAsync(c => c.Id == mensaje.ConversacionId, cancellationToken);
        return (conversacion, mensaje, avisos);
    }

    public void RetirarAvisos(IEnumerable<EntidadConTenant> avisos) =>
        dbContext.EventosConversacion.RemoveRange(avisos.Cast<EventoConversacion>());

    public Task<bool> ExisteMensajeExternoAsync(Guid conexionIntegracionId, string mensajeExternoId, CancellationToken cancellationToken = default) =>
        (from m in dbContext.Mensajes
         join c in dbContext.Conversaciones on m.ConversacionId equals c.Id
         where m.MensajeExternoId == mensajeExternoId
               && (c.ConexionIntegracionId == conexionIntegracionId
                   || OtrasConexionesDelMismoBuzon(conexionIntegracionId).Contains(c.ConexionIntegracionId))
         select m).AnyAsync(cancellationToken);

    /// <summary>
    /// Las demás conexiones de Microsoft 365 del mismo buzón: conectarlo de nuevo crea otra conexión, y sus correos conservan el
    /// Id. El mismo buzón es el de la misma identidad; si alguna conexión no la tiene guardada, el de la misma dirección.
    /// </summary>
    private IQueryable<Guid?> OtrasConexionesDelMismoBuzon(Guid conexionIntegracionId) =>
        from esta in dbContext.ConexionesIntegracion
        from otra in dbContext.ConexionesIntegracion
        where esta.Id == conexionIntegracionId && otra.Id != esta.Id
            && esta.Proveedor == ProveedorIntegracion.Microsoft365 && otra.Proveedor == ProveedorIntegracion.Microsoft365
            && (esta.IdentidadBuzon == null || otra.IdentidadBuzon == null
                ? esta.BuzonEmail.ToLower() == otra.BuzonEmail.ToLower()
                : esta.IdentidadBuzon == otra.IdentidadBuzon)
        select (Guid?)otra.Id;

    public async Task<IReadOnlySet<string>> ObtenerMensajesExternosExistentesAsync(
        Guid conexionIntegracionId, IReadOnlyCollection<string> mensajeExternoIds, CancellationToken cancellationToken = default)
    {
        if (mensajeExternoIds.Count == 0)
            return new HashSet<string>(StringComparer.Ordinal);

        var existentes = await (
            from m in dbContext.Mensajes
            join c in dbContext.Conversaciones on m.ConversacionId equals c.Id
            where m.MensajeExternoId != null && mensajeExternoIds.Contains(m.MensajeExternoId)
                  && (c.ConexionIntegracionId == conexionIntegracionId
                      || OtrasConexionesDelMismoBuzon(conexionIntegracionId).Contains(c.ConexionIntegracionId))
            select m.MensajeExternoId!).Distinct().ToListAsync(cancellationToken);
        return existentes.ToHashSet(StringComparer.Ordinal);
    }

    public async Task<bool> ReservarAcuseAsync(
        Guid tenantId, Guid conexionIntegracionId, string remitente, DateTime ahoraUtc, TimeSpan intervalo,
        CancellationToken cancellationToken = default)
    {
        var huella = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(remitente.Trim().ToLowerInvariant())));
        var vigenteDesdeUtc = ahoraUtc - intervalo;

        // ON CONFLICT … DO UPDATE … WHERE bloquea la fila y evalúa la condición sobre su última versión confirmada: de
        // dos sentencias simultáneas, la segunda no actualiza nada (0 filas). Va en su propia sentencia, sin SaveChanges,
        // para quedar confirmada antes de enviar. La política de RLS comprueba el Tenant de la fila.
        return await dbContext.Database.ExecuteSqlAsync($"""
            INSERT INTO "ReservasAcuseBuzon" ("TenantId", "ConexionIntegracionId", "HuellaRemitente", "ReservadaEnUtc")
            VALUES ({tenantId}, {conexionIntegracionId}, {huella}, {ahoraUtc})
            ON CONFLICT ("TenantId", "ConexionIntegracionId", "HuellaRemitente")
            DO UPDATE SET "ReservadaEnUtc" = EXCLUDED."ReservadaEnUtc"
            WHERE "ReservasAcuseBuzon"."ReservadaEnUtc" < {vigenteDesdeUtc}
            """, cancellationToken) == 1;
    }

    public Task<Conversacion?> ObtenerAbiertaPorTelefonoAsync(
        Guid conexionIntegracionId, string telefonoContacto, CancellationToken cancellationToken = default) =>
        dbContext.Conversaciones
            .Include(c => c.Mensajes).ThenInclude(m => m.Adjuntos)
            .Include(c => c.Participantes)
            .Where(c => c.Canal == CanalConversacion.WhatsApp
                        && c.ConexionIntegracionId == conexionIntegracionId
                        && c.TelefonoContacto == telefonoContacto
                        && c.Estado != EstadoConversacion.Cerrada)
            .OrderByDescending(c => c.FechaUltimoMensajeUtc)
            .FirstOrDefaultAsync(cancellationToken);

    public Task<Mensaje?> ObtenerMensajePorExternoIdAsync(Guid conexionIntegracionId, string mensajeExternoId, CancellationToken cancellationToken = default) =>
        (from m in dbContext.Mensajes
         join c in dbContext.Conversaciones on m.ConversacionId equals c.Id
         where c.ConexionIntegracionId == conexionIntegracionId && m.MensajeExternoId == mensajeExternoId
         select m).FirstOrDefaultAsync(cancellationToken);

    public async Task<IReadOnlyDictionary<Guid, int>> ContarWhatsAppVivasPorEjecutivoAsync(
        IReadOnlyCollection<Guid> ejecutivoIds, CancellationToken cancellationToken = default) =>
        await dbContext.Conversaciones
            .Where(c => c.Canal == CanalConversacion.WhatsApp
                        && TransicionesEstadoConversacion.EstadosVivos.Contains(c.Estado)
                        && c.EjecutivoAsignadoId != null && ejecutivoIds.Contains(c.EjecutivoAsignadoId.Value))
            .GroupBy(c => c.EjecutivoAsignadoId!.Value)
            .Select(g => new { g.Key, Total = g.Count() })
            .ToDictionaryAsync(g => g.Key, g => g.Total, cancellationToken);

    public async Task<IReadOnlyList<Conversacion>> ObtenerAbiertasPorClienteAsync(
        Guid clienteId, Guid excluirConversacionId, CancellationToken cancellationToken = default) =>
        await dbContext.Conversaciones
            .AsNoTracking()
            .Where(c => c.ClienteId == clienteId && c.Id != excluirConversacionId
                        && TransicionesEstadoConversacion.EstadosVivos.Contains(c.Estado))
            .OrderByDescending(c => c.FechaUltimoMensajeUtc)
            .ToListAsync(cancellationToken);

    public void Agregar(Conversacion conversacion) => dbContext.Conversaciones.Add(conversacion);
}
