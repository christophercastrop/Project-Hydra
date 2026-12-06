using CaeManager.Application.Common;
using CaeManager.Application.Common.Archivos;
using CaeManager.Application.Documentos;
using CaeManager.Application.Documentos.Eventos;
using CaeManager.Application.Proyectos;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.DocumentosIa;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Documentos.Commands.AplicarDeteccionIaDocumento;

/// <summary>
/// Fase D ("Aceptar lo detectado por la IA"): a diferencia de
/// <see cref="Documentos.Commands.ResolverRevisionIaDocumento.ResolverRevisionIaDocumentoCommand"/>
/// (que deliberadamente nunca toca el Documento — ver Issue #19), este
/// Command sí lo renueva con lo que detectó la IA, para el caso contrario:
/// el gestor revisa el aviso y está de acuerdo con lo que la IA leyó, así
/// que aceptarlo no debería obligar a abrir el Drawer de Documento y
/// escribir la misma fecha a mano.
///
/// Reutiliza exactamente la regla de <c>RenovarDocumentoCommandHandler</c>
/// para el vencimiento: si el TipoDocumento calcula la vigencia
/// automáticamente, se recalcula desde la fecha de emisión detectada (la
/// fecha de vencimiento es siempre un cálculo, nunca un dato de entrada —
/// ver Project-Hydra-Negocio/tecnico/DATABASE.md); solo si no aplica cálculo automático se usa la fecha de
/// vencimiento que detectó la IA.
///
/// Si hay una AuditoriaExtraccionIa ligada al Documento sin decisión
/// todavía, queda registrada como <see cref="DecisionHumanaIa.ConfirmadaManual"/>
/// (MACRO_PLAN § 6.6, "¿qué hizo la IA y quién lo confirmó?").
/// </summary>
/// <param name="SoloSiLaVigenciaLaFijaElTipo">
/// La usa la aceptación en bloque (<c>AceptarDeteccionesIaEnBloqueCommand</c>): solo se acepta si el tipo
/// calcula la vigencia desde la emisión (<see cref="TipoDocumento.FijaVigenciaDesdeLaEmision"/>). Si no, aceptar
/// tomaría el vencimiento que leyó la IA o dejaría «sin confirmar» una vigencia que el Gestor CAE pudo haber
/// anotado a mano; eso se decide mirando el documento, una revisión cada vez.
/// </param>
/// <param name="SoloSinAlertaDeterminista">
/// También de la aceptación en bloque: una revisión con alerta determinista o lectura parcial
/// (<see cref="RevisionIaDocumento.TieneAlertaDeterminista"/>) no se acepta sin que una persona la abra. La aceptación
/// individual no lo activa: la única interfaz que la lanza enseña el motivo junto al botón (<c>RevisionIaTab</c>).
/// Con este indicador tampoco se acepta ningún Documento de Trabajador, tenga o no alerta: mientras no exista un cotejo
/// del titular del documento con el Trabajador, nadie ve en bloque de quién es el documento y se acepta de uno en uno
/// (<see cref="CodigosRevisionIa.CodigoTitularSinCotejarARevisarIndividualmente"/>; decisión de Chris, 2026-12-06). Se
/// decide por <see cref="Documento.TrabajadorId"/> y no por el motivo: no depende de <see cref="MotivosRevisionIa"/> ni de
/// cuándo se creó la revisión. Los Documentos de Empresa y de Vehículo siguen entrando en bloque. La regla es provisional:
/// cuando exista la alerta determinista de titular, los Documentos de Trabajador sin esa alerta podrán volver al bloque.
/// </param>
[AreaDelEncargo("Documentos")]
public record AplicarDeteccionIaDocumentoCommand(
    Guid RevisionId, bool SoloSiLaVigenciaLaFijaElTipo = false, bool SoloSinAlertaDeterminista = false) : ICommand;

public static class CodigosRevisionIa
{
    public const string CodigoVigenciaARevisarIndividualmente = "RevisionIa.VigenciaARevisarIndividualmente";
    public const string CodigoAlertaARevisarIndividualmente = "RevisionIa.AlertaARevisarIndividualmente";
    public const string CodigoTitularSinCotejarARevisarIndividualmente = "RevisionIa.TitularSinCotejarARevisarIndividualmente";
    public const string CodigoArchivoNoDisponible = "RevisionIa.ArchivoNoDisponible";
}

public class AplicarDeteccionIaDocumentoCommandHandler(
    IRevisionIaDocumentoRepository revisionRepositorio,
    IDocumentoRepository documentoRepositorio,
    IAprobacionDocumentoRepository aprobacionRepositorio,
    IAuditoriaExtraccionIaRepository auditoriaRepositorio,
    ITiposDocumentoQueryContext tiposDocumentoContext,
    IAlcanceDatosService alcanceDatos,
    IProyectosQueryContext proyectosContext,
    ICurrentUserService currentUserService,
    IFileStorageService almacenamiento,
    IPublisher publisher, IUnitOfWork unitOfWork)
    : IRequestHandler<AplicarDeteccionIaDocumentoCommand, Result>
{
    public async Task<Result> Handle(AplicarDeteccionIaDocumentoCommand request, CancellationToken cancellationToken)
    {
        var revision = await revisionRepositorio.ObtenerPorIdAsync(request.RevisionId, cancellationToken);
        if (revision is null)
            return Result.Fallo(Error.Crear("RevisionIa.NoEncontrada", "No encontramos esta revisión."));

        // El alcance va antes que cualquier otra respuesta: una revisión fuera de la cartera del Gestor CAE responde
        // «no encontrada», sin decir si ya se gestionó, si tiene fecha o de quién es el documento.
        var documento = await documentoRepositorio.ObtenerPorIdAsync(revision.DocumentoId, cancellationToken);
        if (documento is null || !await alcanceDatos.DocumentoVisibleAsync(documento, proyectosContext, cancellationToken))
            return Result.Fallo(Error.Crear("RevisionIa.NoEncontrada", "No encontramos esta revisión."));

        if (revision.Resuelta)
            return Result.Fallo(Error.Crear("RevisionIa.YaResuelta", "Esta revisión ya fue gestionada."));

        if (revision.FechaEmisionDetectada is null)
            return Result.Fallo(Error.Crear(
                "RevisionIa.SinFechaDetectada", "La IA no detectó una fecha de emisión que aplicar — corrige el documento a mano."));

        // El historial es inmutable: la lectura de la IA sobre un documento que otro ya sustituyó no se aplica.
        if (!DocumentoOperativo.Es(documento))
            return Result.Fallo(DocumentoEnHistorial.NuevoError());

        if (request.SoloSinAlertaDeterminista && revision.TieneAlertaDeterminista)
            return Result.Fallo(Error.Crear(
                CodigosRevisionIa.CodigoAlertaARevisarIndividualmente,
                "Esta lectura tiene una alerta que debe ver una persona: ábrela y acéptala de una en una."));

        // Aún no hay cotejo del titular del documento con el Trabajador: un Documento de Trabajador no se acepta sin que una
        // persona lo abra y compruebe que es de ese Trabajador. Se decide por el Documento, no por el motivo persistido,
        // para que valga también para las revisiones creadas antes de esta regla.
        if (request.SoloSinAlertaDeterminista && documento.TrabajadorId is not null)
            return Result.Fallo(Error.Crear(
                CodigosRevisionIa.CodigoTitularSinCotejarARevisarIndividualmente,
                "Es un Documento de Trabajador y aún no se coteja su titular con el Trabajador: ábrelo, comprueba que es de ese Trabajador y acéptalo de uno en uno."));

        var tipoDocumento = await tiposDocumentoContext.TiposDocumento
            .FirstOrDefaultAsync(t => t.Id == documento.TipoDocumentoId, cancellationToken);
        if (tipoDocumento is null)
            return Result.Fallo(Error.Crear("Documento.TipoDocumentoNoEncontrado", "No encontramos el tipo de documento asociado."));

        if (request.SoloSiLaVigenciaLaFijaElTipo && !tipoDocumento.FijaVigenciaDesdeLaEmision)
            return Result.Fallo(Error.Crear(
                CodigosRevisionIa.CodigoVigenciaARevisarIndividualmente,
                "La vigencia de este tipo de documento la confirma el Gestor CAE: acepta esta lectura de una en una."));

        // Sin archivo visible no hay «Aceptar» (decisión de Chris, 2026-12-06): si el visor no puede abrir el archivo del
        // Documento, nadie ha visto de quién es ni qué dice. Lo impone el servidor, en la aceptación individual y en la de
        // bloque, y no depende de lo que enseñe la interfaz. Va la última antes de escribir porque es la única que abre el
        // almacén.
        if (!await ArchivoEnAlmacen.SePuedeAbrirAsync(almacenamiento, documento.ArchivoUrl, cancellationToken))
            return Result.Fallo(Error.Crear(
                CodigosRevisionIa.CodigoArchivoNoDisponible,
                "No se puede abrir el archivo de este documento y sin verlo no se acepta la lectura: corrígela a mano o descártala."));

        var usuarioId = await currentUserService.ObtenerUsuarioActualIdAsync();
        if (usuarioId is null)
            return Result.Fallo(Error.Crear("RevisionIa.SinUsuario", "No pudimos identificar quién acepta esta revisión."));

        var fechaEmision = revision.FechaEmisionDetectada.Value;
        // La IA puede leer una fecha, pero nunca confirma «no caduca»: sin
        // fecha detectada, el documento queda sin vigencia confirmada.
        var vigencia = CalculadoraEstadoDocumento.ResolverVigencia(
            tipoDocumento.AplicaVencimientoAutomatico, tipoDocumento.VigenciaMeses,
            fechaEmision, revision.FechaVencimientoDetectada, noCaducaConfirmado: false);

        documento.CorregirVigencia(fechaEmision, vigencia);
        revision.Resolver();
        aprobacionRepositorio.Agregar(AprobacionDocumento.CrearManual(revision.DocumentoId, revision.ConfianzaGeneral, usuarioId.Value));

        // Solo se decide sobre la auditoría que generó la revisión, nunca
        // sobre la última extracción que comparta documento.
        var auditoria = revision.AuditoriaExtraccionIaId is { } auditoriaId
            ? await auditoriaRepositorio.ObtenerPorIdAsync(auditoriaId, cancellationToken)
            : null;
        auditoria?.RegistrarDecisionHumana(DecisionHumanaIa.ConfirmadaManual, usuarioId.Value);

        await unitOfWork.SaveChangesAsync(cancellationToken);

        await publisher.Publish(new DocumentacionCambiadaEvent(revision.DocumentoId), cancellationToken);

        return Result.Exito();
    }
}
