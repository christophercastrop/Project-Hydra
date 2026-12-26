using CaeManager.Application.Common;
using CaeManager.Application.Documentos;
using CaeManager.Application.Documentos.Commands.AplicarDeteccionIaDocumento;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.DocumentosIa;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Documentos.Commands.ResolverRevisionIaDocumento;

/// <summary>
/// Marca una RevisionIaDocumento como revisada — nunca modifica el
/// Documento en sí (ver Issue #19: la corrección, si hace falta, la hace un
/// Gestor CAE editando el Documento por la vía normal, no este comando). El
/// Gestor decidió no aplicar lo que detectó la IA: si hay una
/// AuditoriaExtraccionIa ligada al Documento sin decisión todavía, queda
/// registrada como <see cref="DecisionHumanaIa.DescartadaManual"/>
/// (MACRO_PLAN § 6.6, "¿qué hizo la IA y quién lo confirmó?").
///
/// Un Documento ya sustituido también se puede descartar: es la única salida de su revisión.
/// </summary>
/// <param name="VersionMostrada">Si se envía, solo se descarta la lectura que se estaba viendo.</param>
[AreaDelEncargo("Documentos")]
public record ResolverRevisionIaDocumentoCommand(Guid RevisionId, VersionLecturaIa? VersionMostrada = null) : ICommand;

public class ResolverRevisionIaDocumentoCommandHandler(
    IRevisionIaDocumentoRepository revisionRepositorio,
    IAprobacionDocumentoRepository aprobacionRepositorio,
    IAuditoriaExtraccionIaRepository auditoriaRepositorio,
    IDocumentosQueryContext dbContext,
    IAlcanceDatosService alcanceDatos,
    ICurrentUserService currentUserService,
    IUnitOfWork unitOfWork)
    : IRequestHandler<ResolverRevisionIaDocumentoCommand, Result>
{
    public async Task<Result> Handle(ResolverRevisionIaDocumentoCommand request, CancellationToken cancellationToken)
    {
        var revision = await revisionRepositorio.ObtenerPorIdAsync(request.RevisionId, cancellationToken);
        if (revision is null)
            return Result.Fallo(Error.Crear("RevisionIa.NoEncontrada", "No encontramos esta revisión."));

        var propietario = await dbContext.Documentos
            .Where(d => d.Id == revision.DocumentoId)
            .Select(d => new { d.TrabajadorId, d.EmpresaId, d.ClienteId, d.VehiculoId, d.ProyectoId, d.Version })
            .FirstOrDefaultAsync(cancellationToken);

        // Como en la cola de Revisión IA: visibilidad por cartera para Documentos de Trabajador
        // y visión total para Documentos de Empresa, Cliente empresarial, Vehículo o Proyecto.
        var visible = propietario?.TrabajadorId is { } trabajadorId
            ? await alcanceDatos.TrabajadorVisibleAsync(trabajadorId, cancellationToken)
            : (propietario?.EmpresaId is not null || propietario?.ClienteId is not null
                || propietario?.VehiculoId is not null || propietario?.ProyectoId is not null)
                && await alcanceDatos.ObtenerTrabajadorIdsVisiblesAsync(cancellationToken) is null;

        if (!visible)
            return Result.Fallo(Error.Crear("RevisionIa.NoEncontrada", "No encontramos esta revisión."));

        // Tras el alcance: fuera de cartera, «ya resuelta» revelaría que la revisión existe y su estado.
        if (revision.Resuelta)
            return Result.Fallo(Error.Crear("RevisionIa.YaResuelta", "Esta revisión ya fue gestionada."));

        // Visible implica que el Documento existe.
        if (request.VersionMostrada?.Comprobar(revision, propietario!.Version) is { } cambiado)
            return Result.Fallo(cambiado);

        var usuarioId = await currentUserService.ObtenerUsuarioActualIdAsync();
        if (usuarioId is null)
            return Result.Fallo(Error.Crear("RevisionIa.SinUsuario", "No pudimos identificar quién resuelve esta revisión."));

        revision.Resolver();
        aprobacionRepositorio.Agregar(AprobacionDocumento.CrearManual(revision.DocumentoId, revision.ConfianzaGeneral, usuarioId.Value));

        // Una revisión histórica sin vínculo conserva la auditoría sin
        // decisión; elegir la más reciente por documento sería ambiguo.
        var auditoria = revision.AuditoriaExtraccionIaId is { } auditoriaId
            ? await auditoriaRepositorio.ObtenerPorIdAsync(auditoriaId, cancellationToken)
            : null;
        auditoria?.RegistrarDecisionHumana(DecisionHumanaIa.DescartadaManual, usuarioId.Value);

        await unitOfWork.SaveChangesAsync(cancellationToken);

        return Result.Exito();
    }
}
