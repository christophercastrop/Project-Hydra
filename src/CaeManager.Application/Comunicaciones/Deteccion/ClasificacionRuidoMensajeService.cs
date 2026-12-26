using CaeManager.Application.Documentos;
using CaeManager.Application.Reclamaciones;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Documentos;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Comunicaciones.Deteccion;

/// <summary>
/// Marca los ítems de una <see cref="SugerenciaGestionCorreo"/> que repiten un pendiente ya
/// reclamado formalmente al Cliente (ronda de reducción de ruido en Comunicaciones). Llamado desde
/// IngestaWebhookService justo después de <see cref="ISugerenciaGestionCorreoService.ProcesarAsync"/>,
/// reutilizando la misma sugerencia ya extraída — sin segunda llamada a IA. No guarda cambios — el
/// llamador ya persiste todo el mensaje ingerido en una sola operación.
/// </summary>
public interface IClasificacionRuidoMensajeService
{
    Task ProcesarAsync(
        SugerenciaGestionCorreo sugerencia, Guid clienteId, bool esNotificacionAutomatica, CancellationToken cancellationToken = default);

    /// <summary>
    /// Compara un resumen agregado de plataforma ("3 pendientes, 1 vencido, 0 rechazados") contra
    /// el último conocido para el mismo (Cliente, Plataforma) y actualiza el registro. Devuelve
    /// true si los tres contadores son idénticos a la última vez — el mensaje no aporta ninguna
    /// novedad y debe demotarse (<see cref="MotivoRuidoMensaje.ResumenSinCambios"/>); false si algo
    /// cambió (o es la primera vez que se ve esta plataforma para este Cliente), en cuyo caso el
    /// mensaje se deja visible aunque no se sepa el qué exactamente cambió.
    /// </summary>
    Task<bool> ProcesarResumenAsync(
        Guid clienteId, Guid proveedorPlataformaCaeId, ResumenAgregadoGestionDto resumen, CancellationToken cancellationToken = default);
}

public class ClasificacionRuidoMensajeService(
    IReclamacionesQueryContext reclamacionesContext,
    IDocumentosQueryContext documentosContext,
    IClasificacionRuidoDetalleGestionRepository repositorio,
    IUltimoResumenNotificacionPlataformaRepository resumenRepositorio) : IClasificacionRuidoMensajeService
{
    /// <summary>Lo que se reclamó hace más tiempo ya no explica un aviso de hoy: es una petición nueva.</summary>
    public const int DiasEnQueUnaReclamacionCuenta = 30;

    public async Task<bool> ProcesarResumenAsync(
        Guid clienteId, Guid proveedorPlataformaCaeId, ResumenAgregadoGestionDto resumen, CancellationToken cancellationToken = default)
    {
        var ultimo = await resumenRepositorio.ObtenerAsync(clienteId, proveedorPlataformaCaeId, cancellationToken);
        var ahora = DateTime.UtcNow;

        if (ultimo is null)
        {
            resumenRepositorio.Agregar(new UltimoResumenNotificacionPlataforma(
                clienteId, proveedorPlataformaCaeId, resumen.Pendientes, resumen.Vencidos, resumen.Rechazados, ahora));
            return false;
        }

        var sinCambios = ultimo.CoincideCon(resumen.Pendientes, resumen.Vencidos, resumen.Rechazados);
        ultimo.Actualizar(resumen.Pendientes, resumen.Vencidos, resumen.Rechazados, ahora);
        return sinCambios;
    }

    public async Task ProcesarAsync(
        SugerenciaGestionCorreo sugerencia, Guid clienteId, bool esNotificacionAutomatica, CancellationToken cancellationToken = default)
    {
        // Nunca se demota un correo humano — solo mensajes ya identificados como
        // notificación automática de una plataforma conocida (Fase 1).
        if (!esNotificacionAutomatica || sugerencia.Detalles.Count == 0)
            return;

        var desde = DateTime.UtcNow.AddDays(-DiasEnQueUnaReclamacionCuenta);
        var reclamacionIds = await reclamacionesContext.ReclamacionesDocumentales
            .Where(r => r.ClienteId == clienteId && r.FechaEnvioUtc >= desde)
            .Select(r => r.Id)
            .ToListAsync(cancellationToken);

        if (reclamacionIds.Count == 0)
            return;

        // Dos formas de línea (ReclamacionDocumentalDocumento): un Documento que existía (el par sale de él) y un documento que
        // faltaba (el par se guardó en la propia línea). Las dos son «lo que se reclamó»: la notificación de la plataforma que
        // repite una petición de documento ausente también es una repetición.
        // Cada línea cuenta mientras lo que se pidió siga sin resolverse:
        // · Un Documento que existía cuenta mientras se podría volver a reclamar (las mismas dos selecciones que usa el envío) y
        //   nadie haya dado de alta después otro del mismo Trabajador y Tipo. Una alta no siempre sustituye al anterior: entonces
        //   conviven los dos, y el aviso que llega después puede hablar del nuevo.
        // · Uno que faltaba, mientras no haya ninguno operativo de ese Trabajador y Tipo.
        // Las demás líneas de la misma reclamación siguen contando.
        var hoy = DiaDeNegocio.Hoy();
        var aunReclamables = documentosContext.Documentos.Reclamables(hoy).Select(d => new { d.Id, d.TrabajadorId, d.TipoDocumentoId })
            .Concat(documentosContext.Documentos.SinConfirmarSinFecha().Select(d => new { d.Id, d.TrabajadorId, d.TipoDocumentoId }));

        var conDocumento = await (
            from linea in reclamacionesContext.ReclamacionesDocumentalesDocumento
            where reclamacionIds.Contains(linea.ReclamacionDocumentalId)
            join reclamacion in reclamacionesContext.ReclamacionesDocumentales on linea.ReclamacionDocumentalId equals reclamacion.Id
            join documento in aunReclamables on linea.DocumentoId equals documento.Id
            where !documentosContext.Documentos.Where(DocumentoOperativo.Expresion)
                .Any(otro => otro.Id != documento.Id && otro.TrabajadorId == documento.TrabajadorId
                    && otro.TipoDocumentoId == documento.TipoDocumentoId && otro.CreadoEnUtc > reclamacion.FechaEnvioUtc)
            select new DocumentoReclamadoDto(linea.Id, documento.TrabajadorId, documento.TipoDocumentoId))
            .ToListAsync(cancellationToken);

        var queFaltaban = await reclamacionesContext.ReclamacionesDocumentalesDocumento
            .Where(rd => reclamacionIds.Contains(rd.ReclamacionDocumentalId) && rd.DocumentoId == null
                && !documentosContext.Documentos.Where(DocumentoOperativo.Expresion)
                    .Any(d => d.TrabajadorId == rd.TrabajadorId && d.TipoDocumentoId == rd.TipoDocumentoId))
            .Select(rd => new DocumentoReclamadoDto(rd.Id, rd.TrabajadorId, rd.TipoDocumentoId))
            .ToListAsync(cancellationToken);

        var documentosReclamados = conDocumento.Concat(queFaltaban).ToList();

        var detalles = sugerencia.Detalles
            .Select(d => new DetalleParaClasificarDto(d.Id, d.TrabajadorId, d.TipoDocumentoId))
            .ToList();

        foreach (var (detalleId, reclamacionDocumentalDocumentoId) in ResolverRepeticiones(detalles, documentosReclamados))
            repositorio.Agregar(new ClasificacionRuidoDetalleGestion(detalleId, reclamacionDocumentalDocumentoId));
    }

    public record DetalleParaClasificarDto(Guid DetalleId, Guid? TrabajadorId, Guid? TipoDocumentoId);

    public record DocumentoReclamadoDto(Guid ReclamacionDocumentalDocumentoId, Guid? TrabajadorId, Guid? TipoDocumentoId);

    /// <summary>
    /// Extraído como método puro y estático (mismo patrón que
    /// <c>ObtenerBandejaGestorQueryHandler.Fusionar</c>) para poder probar el matching sin EF Core.
    /// Un ítem sin Trabajador o sin TipoDocumento resuelto nunca puede correlacionar — la IA no
    /// pudo identificarlo con certeza, así que tampoco hay con qué comparar.
    /// </summary>
    public static IReadOnlyDictionary<Guid, Guid> ResolverRepeticiones(
        IReadOnlyList<DetalleParaClasificarDto> detalles, IReadOnlyList<DocumentoReclamadoDto> documentosReclamados)
    {
        var resultado = new Dictionary<Guid, Guid>();

        foreach (var detalle in detalles)
        {
            if (detalle.TrabajadorId is null || detalle.TipoDocumentoId is null)
                continue;

            var coincidencia = documentosReclamados.FirstOrDefault(d =>
                d.TrabajadorId == detalle.TrabajadorId && d.TipoDocumentoId == detalle.TipoDocumentoId);

            if (coincidencia is not null)
                resultado[detalle.DetalleId] = coincidencia.ReclamacionDocumentalDocumentoId;
        }

        return resultado;
    }
}
