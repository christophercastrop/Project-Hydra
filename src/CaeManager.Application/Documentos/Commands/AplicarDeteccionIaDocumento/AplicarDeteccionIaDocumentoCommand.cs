using CaeManager.Application.Common;
using CaeManager.Application.Common.Archivos;
using CaeManager.Application.Documentos.Eventos;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.DocumentosIa;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Documentos.Commands.AplicarDeteccionIaDocumento;

/// <summary>
/// Lo que el Gestor CAE tenía delante al decidir: la lectura de la revisión pendiente y la versión del Documento. Con
/// <see cref="Guid.Empty"/> el Documento no se compara, como en <see cref="ConcurrenciaOptimista.Verificar"/>.
/// </summary>
public sealed record VersionLecturaIa(
    string Motivo, DateOnly? FechaEmisionDetectada, DateOnly? FechaVencimientoDetectada = null, Guid VersionDocumento = default)
{
    /// <summary>
    /// El error si la lectura o el Documento ya no son los que se enseñaron, o <c>null</c> si se puede seguir. Aceptar o
    /// corregir una lectura escribe las fechas del Documento, así que hacerlo desde una pantalla anterior pisaría lo que
    /// otra persona corrigió después; descartarla cierra el aviso, y tiene que ser el que se vio.
    /// </summary>
    internal Error? Comprobar(RevisionIaDocumento revision, Guid versionActualDelDocumento)
    {
        if (Motivo != revision.Motivo || FechaEmisionDetectada != revision.FechaEmisionDetectada
            || FechaVencimientoDetectada != revision.FechaVencimientoDetectada)
            return Error.Crear(CodigosRevisionIa.CodigoLecturaModificada,
                "La lectura ha cambiado mientras la revisabas. Comprueba los datos de ahora antes de decidir.");

        return VersionDocumento == Guid.Empty || VersionDocumento == versionActualDelDocumento
            ? null
            : ConcurrenciaOptimista.Conflicto("este documento");
    }
}

/// <summary>
/// Fase D ("Aceptar lo detectado por la IA"): a diferencia de
/// <see cref="Documentos.Commands.ResolverRevisionIaDocumento.ResolverRevisionIaDocumentoCommand"/>
/// (que deliberadamente nunca toca el Documento — ver Issue #19), este
/// Command sí lo renueva con lo que detectó la IA, para el caso contrario:
/// el gestor revisa el aviso y está de acuerdo con lo que la IA leyó, así
/// que aceptarlo no debería obligar a abrir el Drawer de Documento y
/// escribir la misma fecha a mano.
///
/// Reutiliza la regla de vencimiento de <c>RenovarDocumentoCommandHandler</c>
/// (<see cref="CalculadoraEstadoDocumento.ResolverVigencia"/>): si el
/// TipoDocumento calcula la vigencia automáticamente, vale la fecha que
/// llegue antes entre la calculada desde la emisión detectada, el
/// vencimiento que leyó la IA y el propio que ya tuviera el Documento; si no
/// aplica cálculo automático, se usa el vencimiento que leyó la IA.
///
/// Si hay una AuditoriaExtraccionIa ligada al Documento sin decisión
/// todavía, queda registrada como <see cref="DecisionHumanaIa.ConfirmadaManual"/>
/// (MACRO_PLAN § 6.6, "¿qué hizo la IA y quién lo confirmó?").
/// </summary>
/// <param name="SoloSiLaVigenciaLaFijaElTipo">
/// La usa la aceptación en bloque (<c>AceptarDeteccionesIaEnBloqueCommand</c>): solo se acepta si el tipo
/// calcula la vigencia desde la emisión (<see cref="TipoDocumento.FijaVigenciaDesdeLaEmision"/>) y ni la lectura ni el
/// Documento traen un vencimiento anterior al calculado. Si no, aceptar tomaría el vencimiento que leyó la IA o dejaría «sin confirmar»
/// una vigencia que el Gestor CAE pudo haber anotado a mano; eso se decide mirando el documento, una revisión cada vez.
/// </param>
/// <param name="SoloSinAlertaDeterminista">
/// También de la aceptación en bloque: una revisión con alerta determinista o lectura parcial
/// (<see cref="RevisionIaDocumento.TieneAlertaDeterminista"/>) no se acepta sin que una persona la abra. La aceptación
/// individual no lo activa: la única interfaz que la lanza enseña el motivo junto al botón (<c>RevisionIaTab</c>).
/// Con este indicador, un Documento de Trabajador (<see cref="Documento.TrabajadorId"/>) solo se acepta si la verificación
/// cotejó el nombre leído con el Trabajador y era el suyo (<see cref="RevisionIaDocumento.TieneTitularCotejado"/>;
/// decisión de Chris, 2026-12-06, paso 2). Si no coincide o no se leyó, la revisión ya lleva la alerta de titular; si es
/// anterior al cotejo, no lleva la marca y falla con
/// <see cref="CodigosRevisionIa.CodigoTitularSinCotejarARevisarIndividualmente"/>. Se exige por el Documento y no solo
/// por el motivo, para que una revisión sin la marca no entre por no traer alerta. Los Documentos de Empresa y de
/// Vehículo siguen entrando en bloque sin cotejo de titular.
/// </param>
/// <param name="VersionMostrada">Si se envía, protege también el intervalo anterior a la lectura del comando.</param>
[AreaDelEncargo("Documentos")]
public record AplicarDeteccionIaDocumentoCommand(
    Guid RevisionId, bool SoloSiLaVigenciaLaFijaElTipo = false, bool SoloSinAlertaDeterminista = false,
    VersionLecturaIa? VersionMostrada = null) : ICommand;

public static class CodigosRevisionIa
{
    public const string CodigoVigenciaARevisarIndividualmente = "RevisionIa.VigenciaARevisarIndividualmente";
    public const string CodigoAlertaARevisarIndividualmente = "RevisionIa.AlertaARevisarIndividualmente";
    public const string CodigoTitularSinCotejarARevisarIndividualmente = "RevisionIa.TitularSinCotejarARevisarIndividualmente";
    public const string CodigoLecturaModificada = "RevisionIa.LecturaModificada";
    public const string CodigoArchivoNoDisponible = "RevisionIa.ArchivoNoDisponible";
}

public class AplicarDeteccionIaDocumentoCommandHandler(
    IRevisionIaDocumentoRepository revisionRepositorio,
    IDocumentoRepository documentoRepositorio,
    IAprobacionDocumentoRepository aprobacionRepositorio,
    IAuditoriaExtraccionIaRepository auditoriaRepositorio,
    ITiposDocumentoQueryContext tiposDocumentoContext,
    IAlcanceDatosService alcanceDatos,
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
        var documento = await documentoRepositorio.ObtenerPorIdActualizadoAsync(revision.DocumentoId, cancellationToken);
        if (documento is null)
            return Result.Fallo(Error.Crear("RevisionIa.NoEncontrada", "No encontramos esta revisión."));

        // Como en la cola de Revisión IA y en Descartar: cartera por Trabajador y visión total para los demás ámbitos.
        var visible = documento.TrabajadorId is { } trabajadorId
            ? await alcanceDatos.TrabajadorVisibleAsync(trabajadorId, cancellationToken)
            // Sin Trabajador, el Documento es de Empresa, Cliente empresarial, Vehículo o Proyecto: CK_Documentos_PropietarioXor
            // exige exactamente un propietario. Esos ámbitos solo con visión total, como la cola.
            : await alcanceDatos.ObtenerTrabajadorIdsVisiblesAsync(cancellationToken) is null;

        if (!visible)
            return Result.Fallo(Error.Crear("RevisionIa.NoEncontrada", "No encontramos esta revisión."));

        if (revision.Resuelta)
            return Result.Fallo(Error.Crear("RevisionIa.YaResuelta", "Esta revisión ya fue gestionada."));

        // El historial es inmutable: la lectura de la IA sobre un documento que otro ya sustituyó no se aplica. Antes de
        // comparar versiones: sustituirlo también la cambia y este aviso explica mejor qué ha pasado.
        if (!DocumentoOperativo.Es(documento))
            return Result.Fallo(DocumentoEnHistorial.NuevoError());

        if (request.VersionMostrada?.Comprobar(revision, documento.Version) is { } cambiado)
            return Result.Fallo(cambiado);

        // Después de comparar: si la lectura perdió la fecha que se enseñaba, el aviso es que ha cambiado.
        if (revision.FechaEmisionDetectada is null)
            return Result.Fallo(Error.Crear(
                "RevisionIa.SinFechaDetectada", "La IA no detectó una fecha de emisión que aplicar — corrige el documento a mano."));

        if (request.SoloSinAlertaDeterminista && revision.TieneAlertaDeterminista)
            return Result.Fallo(Error.Crear(
                CodigosRevisionIa.CodigoAlertaARevisarIndividualmente,
                "Esta lectura tiene una alerta que debe ver una persona: ábrela y acéptala de una en una."));

        // Un Documento de Trabajador entra en bloque solo con el nombre leído cotejado con el Trabajador. Se decide por el
        // Documento y la marca, no por la ausencia de alerta: las revisiones anteriores al cotejo no la llevan.
        if (request.SoloSinAlertaDeterminista && documento.TrabajadorId is not null && !revision.TieneTitularCotejado)
            return Result.Fallo(Error.Crear(
                CodigosRevisionIa.CodigoTitularSinCotejarARevisarIndividualmente,
                "No consta que el nombre de este Documento de Trabajador sea el del Trabajador: ábrelo, comprueba que es de ese Trabajador y acéptalo de uno en uno."));

        // Sin rastrear: la vigencia se calcula con el plazo que tiene el tipo ahora, no con el que ya leyó este circuito.
        var tipoDocumento = await tiposDocumentoContext.TiposDocumento.AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == documento.TipoDocumentoId, cancellationToken);
        if (tipoDocumento is null)
            return Result.Fallo(Error.Crear("Documento.TipoDocumentoNoEncontrado", "No encontramos el tipo de documento asociado."));

        if (request.SoloSiLaVigenciaLaFijaElTipo && !tipoDocumento.FijaVigenciaDesdeLaEmision)
            return Result.Fallo(Error.Crear(
                CodigosRevisionIa.CodigoVigenciaARevisarIndividualmente,
                "La vigencia de este tipo de documento la confirma el Gestor CAE: acepta esta lectura de una en una."));

        // Con vencimiento automático cuenta también la fecha propia del documento: la lectura no la alarga.
        var propia = tipoDocumento.AplicaVencimientoAutomatico
            ? CalculadoraEstadoDocumento.FechaVencimientoPropia(
                documento.FechaEmision, documento.FechaVencimiento, tipoDocumento.VigenciaMeses)
            : null;

        // Un vencimiento, leído o propio del documento, que llega antes que el calculado cambia la vigencia: lo ve una
        // persona antes de aceptarlo.
        if (request.SoloSiLaVigenciaLaFijaElTipo && !CalculadoraEstadoDocumento.LaVigenciaLaFijaElPlazo(
                documento.FechaEmision, documento.FechaVencimiento,
                revision.FechaEmisionDetectada, revision.FechaVencimientoDetectada, tipoDocumento.VigenciaMeses))
            return Result.Fallo(Error.Crear(
                CodigosRevisionIa.CodigoVigenciaARevisarIndividualmente,
                "Este documento vence antes de lo que calcula su tipo: acepta esta lectura de una en una."));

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
        if (EdicionDocumento.EmisionFutura(fechaEmision) is { } emisionFutura)
            return Result.Fallo(emisionFutura);

        var fechaVencimiento = revision.FechaVencimientoDetectada;
        if (propia is not null && (fechaVencimiento is null || propia < fechaVencimiento))
            fechaVencimiento = propia;
        // La IA puede leer una fecha, pero nunca confirma «no caduca»: sin
        // fecha detectada, el documento queda sin vigencia confirmada.
        var vigencia = CalculadoraEstadoDocumento.ResolverVigencia(
            tipoDocumento.AplicaVencimientoAutomatico, tipoDocumento.VigenciaMeses,
            fechaEmision, fechaVencimiento, noCaducaConfirmado: false);
        if (EdicionDocumento.VencimientoAnteriorALaEmision(vigencia, fechaEmision) is { } fechasIncoherentes)
            return Result.Fallo(fechasIncoherentes);

        await VigenciaRevisionIa.AplicarAsync(documento, fechaEmision, vigencia, publisher, cancellationToken);
        revision.Resolver();
        aprobacionRepositorio.Agregar(AprobacionDocumento.CrearManual(revision.DocumentoId, revision.ConfianzaGeneral, usuarioId.Value));

        // Solo se decide sobre la auditoría que generó la revisión, nunca
        // sobre la última extracción que comparta documento.
        var auditoria = revision.AuditoriaExtraccionIaId is { } auditoriaId
            ? await auditoriaRepositorio.ObtenerPorIdAsync(auditoriaId, cancellationToken)
            : null;
        auditoria?.RegistrarDecisionHumana(DecisionHumanaIa.ConfirmadaManual, usuarioId.Value);

        // También en la aceptación en bloque, el UPDATE de EF retiene el bloqueo de fila del Documento hasta
        // confirmar la revisión. Es la misma fila que bloquean los veredictos Inbound.
        if (await EdicionDocumento.GuardarAsync(unitOfWork, cancellationToken) is { } error)
            return Result.Fallo(error);

        await publisher.Publish(new DocumentacionCambiadaEvent(revision.DocumentoId), cancellationToken);

        return Result.Exito();
    }
}
