using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.Visitas.Queries.ObtenerPaqueteDocumentalVisita;
using CaeManager.Domain.Comunicaciones;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Comunicaciones.Queries.ObtenerAdjuntoParaDescarga;

/// <summary>
/// Resuelve un adjunto para el endpoint de descarga. Antes de devolver el <c>ArchivoUrl</c>,
/// <see cref="AccesoATriage"/> exige un rol efectivo admitido por la bandeja de Comunicaciones,
/// incluso en hilos anclados, y comprueba la visibilidad de la conversación con
/// <see cref="AlcanceDatosServiceExtensions.ConversacionVisibleAsync"/> (Issue #18, auditoría
/// módulo 6, SEG-9, ASVS 4.0.3 V4.1.3 y V4.2.1).
///
/// <para>
/// Cada entrega queda en la auditoría antes de devolver la referencia, y si no
/// se puede registrar no se entrega (ASVS 4.0.3 V7.1.3 y V7.2.2). Va por
/// <see cref="IRegistroAccesoDatoSensibleService"/> y no por el registro de
/// Documentos sensibles porque un adjunto no tiene <c>TipoDocumentoId</c> del
/// que sacar una categoría: la fila dice qué adjunto se pidió y quién lo pidió.
/// La fila se escribe antes de abrir el archivo, así que un archivo ausente deja
/// fila sin entrega, y cada petición Range de un visor deja la suya.
/// </para>
///
/// <para>
/// Sin rol efectivo no se entrega nada, tampoco en un hilo anclado. Es el caso de
/// Soporte TALVEG en una Sesión Privilegiada: <c>cae_app_soporte</c> no puede
/// escribir en <c>RegistrosAuditoria</c>, y lo que no se puede registrar no se
/// entrega. Mejor un 404 decidido aquí que un 500 por un 42501.
/// </para>
///
/// <para>
/// El paquete documental que TALVEG adjunta por sí mismo al hilo al crear una Visita sigue la misma regla de rol que su descarga
/// (<see cref="ObtenerPaqueteDocumentalVisitaQueryHandler.RolesQueObtienenElPaquete"/>): Consulta lee el hilo y ve que
/// está, pero no obtiene el lote. Se reconoce por el mensaje que lo lleva, no por el nombre del archivo: saliente y con el
/// dominio reservado de <see cref="RemitentesSinEnvioReal.DominioReservado"/>, que solo escribe TALVEG. Un correo entrante
/// que diga venir de ese dominio no es el paquete. Un correo que una persona envía desde un buzón conectado es contenido
/// del hilo, con sus adjuntos, y sigue la regla general de la conversación.
/// </para>
/// </summary>
[AreaDelEncargo("Comunicaciones")]
public record ObtenerAdjuntoParaDescargaQuery(Guid Id) : IRequest<AdjuntoParaDescargaDto?>;

public record AdjuntoParaDescargaDto(string NombreArchivo, string TipoContenido, string ArchivoUrl);

public class ObtenerAdjuntoParaDescargaQueryHandler(
    IComunicacionesQueryContext comunicacionesContext,
    IAlcanceDatosService alcanceDatos,
    ICurrentUserService currentUserService,
    IRegistroAccesoDatoSensibleService registroAcceso)
    : IRequestHandler<ObtenerAdjuntoParaDescargaQuery, AdjuntoParaDescargaDto?>
{
    public async Task<AdjuntoParaDescargaDto?> Handle(ObtenerAdjuntoParaDescargaQuery request, CancellationToken cancellationToken)
    {
        var fila = await (
            from adjunto in comunicacionesContext.AdjuntosMensaje
            join mensaje in comunicacionesContext.Mensajes on adjunto.MensajeId equals mensaje.Id
            join conversacion in comunicacionesContext.Conversaciones on mensaje.ConversacionId equals conversacion.Id
            where adjunto.Id == request.Id
            select new
            {
                adjunto.Id,
                adjunto.NombreArchivo,
                adjunto.TipoContenido,
                adjunto.ArchivoUrl,
                conversacion.ClienteId,
                conversacion.EmpresaId,
                conversacion.ConexionIntegracionId,
                EsPaqueteDeVisita = mensaje.Direccion == DireccionMensaje.Saliente
                    && mensaje.Remitente.EndsWith(RemitentesSinEnvioReal.DominioReservado),
            })
            .FirstOrDefaultAsync(cancellationToken);

        if (fila is null) return null;
        if (!await AccesoATriage.AdjuntoAlcanzableAsync(alcanceDatos, currentUserService, fila.ClienteId, fila.EmpresaId, fila.ConexionIntegracionId, cancellationToken)) return null;
        if (fila.EsPaqueteDeVisita
            && (await currentUserService.ObtenerRolEfectivoAsync() is not { } rol
                || !ObtenerPaqueteDocumentalVisitaQueryHandler.RolesQueObtienenElPaquete.Contains(rol))) return null;

        await registroAcceso.RegistrarAsync(nameof(AdjuntoMensaje), fila.Id, cancellationToken);

        return new AdjuntoParaDescargaDto(fila.NombreArchivo, fila.TipoContenido, fila.ArchivoUrl);
    }
}
