using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Documentos.PaqueteDocumental;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.Visitas.GestionPorCorreo;
using CaeManager.Application.Visitas.PaqueteDocumental;
using CaeManager.Application.Visitas.Queries.ObtenerSolicitudAccesoCorreo;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Visitas.Queries.ObtenerPaqueteDocumentalVisita;

/// <summary>
/// Zip con la documentación de una Visita para descargarlo y adjuntarlo a mano al
/// correo de solicitud de acceso (P1-X1). Misma selección que el paquete que se adjunta
/// a una conversación de buzón (<see cref="IPaqueteDocumentalVisitaService"/>): solo
/// vigentes, uno por titular y tipo, primero cobertura hasta el último día y luego emisión.
/// Se excluyen los vencidos, los pendientes de firma obligatoria y los tipos excluidos por el Centro.
///
/// <para>
/// Solo para una Visita a un Centro que requiere gestión CAE y se gestiona por correo
/// (<see cref="CanalCorreoDeCentro"/>). Autorización idéntica a la del texto del correo
/// (<see cref="ObtenerSolicitudAccesoCorreoQueryHandler"/>): alcance de <b>gestión</b>
/// sobre el Centro, como <c>CrearVisita</c> (#889); fuera de alcance, lo mismo que una
/// Visita inexistente. Decisión del 2026-12-07: se incluye la documentación de los Trabajadores
/// vinculados a la Visita que cumplen la comprobación de Empresa del Centro, con independencia
/// de la Asignación de Cartera sobre cada Trabajador, y los documentos de Empresa de sus Subcontratas. El filtro de consulta y RLS imponen
/// el aislamiento del Tenant propietario.
/// </para>
///
/// <para>
/// <b>Además del alcance, el rol</b> (decisión del propietario, 2026-10-08): el zip entrega
/// documentos, también los sensibles, y sale de TALVEG —descargado o adjunto a un correo—,
/// así que un usuario de negocio solo lo obtiene con un rol que escribe. Consulta lee la
/// solicitud y la copia (<see cref="ObtenerSolicitudAccesoCorreoQueryHandler"/> no cambia),
/// pero ni descarga el zip ni prepara su envío: «Descargar» y «Enviar por correo» pasan los
/// dos por esta consulta, y el paquete que TALVEG adjunta por sí mismo al hilo aplica la misma lista
/// (<c>PaqueteDocumentalEnHilo</c>). Lista blanca, como <see cref="AutorizacionEscrituraBehavior{TRequest,TResponse}"/>:
/// Cliente y un rol sin resolver tampoco pasan. Se comprueba después del alcance, para que
/// fuera de él la respuesta siga siendo la de una Visita inexistente. Una Sesión Privilegiada
/// de plataforma queda como estaba: su rol efectivo es <c>null</c> y lo que ve lo decide su
/// alcance, no esta regla.
/// Esta regla retiene el lote que sale de TALVEG; quien solo consulta la Visita abre cada
/// Documento por su propio endpoint, que acota por alcance y registra el acceso si es sensible.
/// </para>
///
/// <para>
/// DEC-36: el zip entrega el contenido de cada Documento que contiene, así que cada uno
/// cuenta como una <see cref="TipoAccesoDocumentoSensible.Apertura"/> y se registra si es
/// sensible — lo hace <see cref="IPaqueteDocumentalVisitaService.ConstruirAsync"/> al construir el zip
/// (el mismo punto que usa el adjunto automático), como el endpoint de un Documento suelto
/// registra después de abrir el archivo: un documento cuyo archivo no se pudo abrir no
/// entró y no deja registro. Al comparar internamente para el envío, el comando registra
/// las aperturas y confirmaciones solo si acepta el paquete reconstruido.
/// </para>
/// </summary>
/// <param name="VisitaId">La Visita.</param>
/// <param name="ParaDescargar">
/// La descarga directa no tiene pantalla que avise: lo que no se pudo abrir va en un índice dentro del zip. «Enviar por correo» lo
/// dice en el compositor y el zip sale sin él.
/// </param>
[AreaDelEncargo("Visitas")]
public record ObtenerPaqueteDocumentalVisitaQuery(Guid VisitaId, bool ParaDescargar = false) : IRequest<Result<PaqueteDocumentalDescargaDto>>
{
    [System.Text.Json.Serialization.JsonIgnore]
    public Func<RevisionFirmas, Task<bool>>? ConfirmarFirmasAsync { get; init; }
    internal bool ParaCompararEnvio { get; init; }
}

public record PaqueteDocumentalDescargaDto(string NombreArchivo, byte[] Contenido, LoQueNoViaja? Fuera = null)
{
    public RevisionFirmas? Revision { get; init; }
    public DateOnly DiaPreparacion { get; init; }
    internal IReadOnlyList<Guid> DocumentosParaEnvio { get; init; } = [];
}

public class ObtenerPaqueteDocumentalVisitaQueryHandler(
    IVisitasQueryContext visitasContext,
    ICentrosQueryContext centrosContext,
    IAlcanceDatosService alcanceDatos,
    IPaqueteDocumentalVisitaService paqueteDocumental,
    ICurrentUserService currentUserService,
    ISesionPrivilegiadaActual sesionPrivilegiadaActual)
    : IRequestHandler<ObtenerPaqueteDocumentalVisitaQuery, Result<PaqueteDocumentalDescargaDto>>
{
    public static readonly Error SinDocumentos = Error.Crear(
        "PaqueteDocumental.SinDocumentos",
        "No hay documentación vigente de los tipos que pide el Centro para esta visita.");

    public static readonly Error SinArchivos = Error.Crear(
        "PaqueteDocumental.SinArchivos",
        "No se puede abrir el archivo de ningún documento de este paquete. Inténtalo de nuevo y, si sigue igual, vuelve a subirlos.");

    public static readonly Error RolSinDescarga = Error.Crear(
        "PaqueteDocumental.RolSinDescarga",
        "Tu rol no permite descargar ni enviar la documentación de una visita — solo consultarla.");

    public static readonly Error DemasiadoGrande = Error.Crear(
        "PaqueteDocumental.DemasiadoGrande",
        $"El paquete pasa de {ArmadoPaqueteDocumental.MaximoArchivos} archivos. Descarga los documentos por separado.");

    public static readonly Error DemasiadoPesado = Error.Crear(
        "PaqueteDocumental.DemasiadoPesado",
        $"El paquete pasa de {ArmadoPaqueteDocumental.MaximoBytes / (1024 * 1024)} MB. Descarga los documentos por separado.");

    // Los mismos literales que AutorizacionEscrituraBehavior, por el mismo motivo:
    // Application no referencia Infrastructure.Identity.Roles.
    // También se aplica al paquete que se adjunta solo al hilo, al descargarlo y al analizarlo (PaqueteDocumentalEnHilo).
    internal static readonly IReadOnlyList<string> RolesQueObtienenElPaquete =
        ["Administrador", "DireccionCae", "CoordinadorCae", "GestorCae"];

    public async Task<Result<PaqueteDocumentalDescargaDto>> Handle(ObtenerPaqueteDocumentalVisitaQuery request, CancellationToken cancellationToken)
    {
        // RevalidarAsync y no ObtenerAsync: la sesión exime de la lista de roles, y en Blazor
        // Server la memo del circuito seguiría eximiendo tras revocar la concesión o cerrar la
        // sesión en otra pestaña, hasta la siguiente revalidación periódica. El alcance de
        // abajo no hereda esta revalidación: su caché de acceso total caduca por su cuenta.
        var sesion = await sesionPrivilegiadaActual.RevalidarAsync(cancellationToken);

        var visita = await (
            from v in visitasContext.Visitas
            join centro in centrosContext.Centros on v.CentroId equals centro.Id
            where v.Id == request.VisitaId
            select new { CentroId = centro.Id, centro.GestionCae, v.EstaCancelada })
            .FirstOrDefaultAsync(cancellationToken);

        if (visita is null || !await alcanceDatos.CentroParaGestionVisibleAsync(visita.CentroId, cancellationToken))
            return Result.Fallo<PaqueteDocumentalDescargaDto>(ObtenerSolicitudAccesoCorreoQueryHandler.NoEncontrada);

        if (sesion is null
            && (await currentUserService.ObtenerRolEfectivoAsync() is not { } rol || !RolesQueObtienenElPaquete.Contains(rol)))
            return Result.Fallo<PaqueteDocumentalDescargaDto>(RolSinDescarga);

        if (visita.EstaCancelada)
            return Result.Fallo<PaqueteDocumentalDescargaDto>(ObtenerSolicitudAccesoCorreoQueryHandler.VisitaCancelada);

        if (visita.GestionCae == ModalidadGestionCae.SinGestionCae)
            return Result.Fallo<PaqueteDocumentalDescargaDto>(ObtenerSolicitudAccesoCorreoQueryHandler.CentroSinGestionCae);

        if (await CanalCorreoDeCentro.ResolverAsync(centrosContext, visita.CentroId, cancellationToken) is null)
            return Result.Fallo<PaqueteDocumentalDescargaDto>(ObtenerSolicitudAccesoCorreoQueryHandler.CentroNoGestionadoPorCorreo);

        // Si el armado cruza la medianoche, el envío volverá a comprobar la selección.
        var diaPreparacion = DiaDeNegocio.Hoy();
        PaqueteDocumentalZip? paquete;
        try
        {
            paquete = request.ParaCompararEnvio
                ? await paqueteDocumental.RearmarParaCompararAsync(request.VisitaId, cancellationToken)
                : await paqueteDocumental.ConstruirAsync(request.VisitaId, request.ParaDescargar,
                    request.ConfirmarFirmasAsync, cancellationToken);
        }
        catch (PaqueteDocumentalDemasiadoGrandeException)
        {
            return Result.Fallo<PaqueteDocumentalDescargaDto>(DemasiadoGrande);
        }
        catch (PaqueteDocumentalDemasiadoPesadoException)
        {
            return Result.Fallo<PaqueteDocumentalDescargaDto>(DemasiadoPesado);
        }
        catch (PaqueteDocumentalSinArchivosException)
        {
            return Result.Fallo<PaqueteDocumentalDescargaDto>(SinArchivos);
        }

        if (paquete is null)
            return Result.Fallo<PaqueteDocumentalDescargaDto>(SinDocumentos);

        // FS-11. Entre la lectura inicial y la entrega se han abierto archivos y confirmado
        // el lote de auditoría. En la comparación interna revalida el comando de envío.
        if (!request.ParaCompararEnvio)
        {
            var actual = await visitasContext.Visitas.Where(v => v.Id == request.VisitaId)
                .Select(v => new { v.EstaCancelada }).FirstOrDefaultAsync(cancellationToken);
            if (actual is null)
                return Result.Fallo<PaqueteDocumentalDescargaDto>(ObtenerSolicitudAccesoCorreoQueryHandler.NoEncontrada);
            if (actual.EstaCancelada)
                return Result.Fallo<PaqueteDocumentalDescargaDto>(ObtenerSolicitudAccesoCorreoQueryHandler.VisitaCancelada);
        }

        return Result.Exito(new PaqueteDocumentalDescargaDto(paquete.NombreArchivo, paquete.Contenido, paquete.Fuera)
        {
            Revision = paquete.Revision,
            DocumentosParaEnvio = request.ParaCompararEnvio ? paquete.Documentos.Select(d => d.DocumentoId).ToArray() : [],
            DiaPreparacion = diaPreparacion
        });
    }
}
