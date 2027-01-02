using CaeManager.Application.Common;
using CaeManager.Application.Documentos.Commands.AplicarDeteccionIaDocumento;
using CaeManager.Application.Documentos.Eventos;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.DocumentosIa;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Documentos.Commands.CorregirRevisionIaDocumento;

/// <summary>
/// Corrige manualmente la fecha de emisión de un Documento y resuelve su
/// revisión IA en el mismo <see cref="IUnitOfWork"/>. No modifica el archivo ni
/// convierte la firma detectada en una firma: esos datos no los produce este
/// flujo. Usa la misma autorización por <see cref="ICommand"/> que
/// AplicarDeteccionIaDocumentoCommand.
/// </summary>
[AreaDelEncargo("Documentos")]
public record CorregirRevisionIaDocumentoCommand(
    Guid RevisionId, DateOnly FechaEmision, VersionLecturaIa? VersionMostrada = null) : ICommand;

public class CorregirRevisionIaDocumentoCommandHandler(
    IRevisionIaDocumentoRepository revisionRepositorio,
    IDocumentoRepository documentoRepositorio,
    IAprobacionDocumentoRepository aprobacionRepositorio,
    IAuditoriaExtraccionIaRepository auditoriaRepositorio,
    ITiposDocumentoQueryContext tiposDocumentoContext,
    IAlcanceDatosService alcanceDatos,
    ICurrentUserService currentUserService,
    IPublisher publisher,
    IUnitOfWork unitOfWork)
    : IRequestHandler<CorregirRevisionIaDocumentoCommand, Result>
{
    public async Task<Result> Handle(CorregirRevisionIaDocumentoCommand request, CancellationToken cancellationToken)
    {
        var revision = await revisionRepositorio.ObtenerPorIdAsync(request.RevisionId, cancellationToken);
        if (revision is null)
            return Result.Fallo(Error.Crear("RevisionIa.NoEncontrada", "No encontramos esta revisión."));

        var documento = await documentoRepositorio.ObtenerPorIdActualizadoAsync(revision.DocumentoId, cancellationToken);
        if (documento is null)
            return Result.Fallo(Error.Crear("RevisionIa.NoEncontrada", "No encontramos esta revisión."));

        // Como en la cola de Revisión IA, se comprueba la visibilidad antes de responder por el estado de la revisión.
        var visible = documento.TrabajadorId is { } trabajadorId
            ? await alcanceDatos.TrabajadorVisibleAsync(trabajadorId, cancellationToken)
            // Sin Trabajador, el Documento es de Empresa, Cliente empresarial, Vehículo o Proyecto: CK_Documentos_PropietarioXor
            // exige exactamente un propietario. Esos ámbitos solo con visión total, como la cola.
            : await alcanceDatos.ObtenerTrabajadorIdsVisiblesAsync(cancellationToken) is null;

        if (!visible)
            return Result.Fallo(Error.Crear("RevisionIa.NoEncontrada", "No encontramos esta revisión."));

        if (revision.Resuelta)
            return Result.Fallo(Error.Crear("RevisionIa.YaResuelta", "Esta revisión ya fue gestionada."));

        // El historial es inmutable: la corrección de una lectura de la IA sobre un documento que otro ya sustituyó
        // no se aplica.
        if (!DocumentoOperativo.Es(documento))
            return Result.Fallo(DocumentoEnHistorial.NuevoError());

        if (request.VersionMostrada?.Comprobar(revision, documento.Version) is { } cambiado)
            return Result.Fallo(cambiado);

        // Sin rastrear: la vigencia se calcula con el plazo que tiene el tipo ahora, no con el que ya leyó este circuito.
        var tipoDocumento = await tiposDocumentoContext.TiposDocumento.AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == documento.TipoDocumentoId, cancellationToken);
        if (tipoDocumento is null)
            return Result.Fallo(Error.Crear("Documento.TipoDocumentoNoEncontrado", "No encontramos el tipo de documento asociado."));

        var usuarioId = await currentUserService.ObtenerUsuarioActualIdAsync();
        if (usuarioId is null)
            return Result.Fallo(Error.Crear("RevisionIa.SinUsuario", "No pudimos identificar quién corrige esta revisión."));

        if (EdicionDocumento.EmisionFutura(request.FechaEmision) is { } emisionFutura)
            return Result.Fallo(emisionFutura);

        // Solo se corrige la emisión: si el tipo no vence automáticamente, la
        // vigencia que ya tenía el documento —fecha, «no caduca» o sin
        // confirmar— se conserva tal cual. Si vence automáticamente, se
        // recalcula sin pasar de la fecha propia del documento ni del
        // vencimiento que leyó la IA. Uno leído anterior a la emisión que
        // confirma la persona es una lectura imposible y no cuenta.
        var propia = CalculadoraEstadoDocumento.FechaVencimientoPropia(
            documento.FechaEmision, documento.FechaVencimiento, tipoDocumento.VigenciaMeses);
        var leida = revision.FechaVencimientoDetectada >= request.FechaEmision ? revision.FechaVencimientoDetectada : null;
        var vigencia = tipoDocumento.AplicaVencimientoAutomatico
            ? CalculadoraEstadoDocumento.ResolverVigencia(
                tipoDocumento.AplicaVencimientoAutomatico, tipoDocumento.VigenciaMeses, request.FechaEmision,
                propia is null || leida < propia ? leida ?? propia : propia, noCaducaConfirmado: false)
            : documento.Vigencia;
        if (EdicionDocumento.VencimientoAnteriorALaEmision(vigencia, request.FechaEmision) is { } fechasIncoherentes)
            return Result.Fallo(fechasIncoherentes);

        await VigenciaRevisionIa.AplicarAsync(documento, request.FechaEmision, vigencia, publisher, cancellationToken);
        revision.Resolver();
        aprobacionRepositorio.Agregar(AprobacionDocumento.CrearManual(revision.DocumentoId, revision.ConfianzaGeneral, usuarioId.Value));

        // Las revisiones históricas sin vínculo no eligen una auditoría por
        // fecha: sería atribuirles otra extracción del mismo documento.
        var auditoria = revision.AuditoriaExtraccionIaId is { } auditoriaId
            ? await auditoriaRepositorio.ObtenerPorIdAsync(auditoriaId, cancellationToken)
            : null;
        auditoria?.RegistrarDecisionHumana(DecisionHumanaIa.DescartadaManual, usuarioId.Value);

        // El UPDATE de EF bloquea la fila del Documento en la misma transacción que resuelve la revisión.
        // Los veredictos Inbound esperan a esa transacción antes de comparar las fechas.
        if (await EdicionDocumento.GuardarAsync(unitOfWork, cancellationToken) is { } error)
            return Result.Fallo(error);
        await publisher.Publish(new DocumentacionCambiadaEvent(revision.DocumentoId), cancellationToken);

        return Result.Exito();
    }
}
