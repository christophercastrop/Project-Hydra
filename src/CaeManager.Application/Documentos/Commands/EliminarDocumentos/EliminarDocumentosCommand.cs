using CaeManager.Application.Clientes.Commands.EliminarClientes;
using CaeManager.Application.Common;
using CaeManager.Application.Proyectos;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using FluentValidation;
using MediatR;

namespace CaeManager.Application.Documentos.Commands.EliminarDocumentos;

/// <summary>Borrado en lote (P3-31) — ver EliminarClientesCommand para el criterio de éxito parcial.</summary>
[AreaDelEncargo("Documentos")]
public record EliminarDocumentosCommand(IReadOnlyList<Guid> Ids) : ICommand<ResultadoEliminacionLoteDto>;

public class EliminarDocumentosCommandValidator : AbstractValidator<EliminarDocumentosCommand>
{
    public EliminarDocumentosCommandValidator() => RuleFor(c => c.Ids).NotEmpty();
}

public class EliminarDocumentosCommandHandler(
    IDocumentoRepository repositorio, IAlcanceDatosService alcanceDatos, IProyectosQueryContext proyectosContext,
    IUnitOfWork unitOfWork, ICurrentUserService currentUserService)
    : IRequestHandler<EliminarDocumentosCommand, Result<ResultadoEliminacionLoteDto>>
{
    public async Task<Result<ResultadoEliminacionLoteDto>> Handle(EliminarDocumentosCommand request, CancellationToken cancellationToken)
    {
        // Ver EliminarDocumentoCommand: la identidad no viaja en el contrato.
        // Se comprueba antes del bucle porque sin ella no hay ni un borrado
        // que atribuir, y un éxito parcial sin autor no es un éxito parcial.
        var usuarioId = await currentUserService.ObtenerUsuarioActualIdAsync();
        if (usuarioId is null)
            return Result.Fallo<ResultadoEliminacionLoteDto>(
                Error.Crear("Documento.SinIdentidad", "No se pudo confirmar tu identidad. Vuelve a iniciar sesión e inténtalo de nuevo."));

        var eliminados = new List<Guid>();
        var errores = new List<string>();

        foreach (var id in request.Ids.Distinct())
        {
            var documento = await repositorio.ObtenerPorIdAsync(id, cancellationToken);
            if (documento is null || !await alcanceDatos.DocumentoVisibleAsync(documento, proyectosContext, cancellationToken))
            {
                errores.Add($"No se pudo borrar el documento {id} porque no está disponible.");
                continue;
            }

            if (!DocumentoOperativo.Es(documento))
            {
                errores.Add($"No se pudo borrar el documento {id} porque está en el historial.");
                continue;
            }

            documento.MarcarComoEliminado(usuarioId.Value);
            // Cada baja tiene su propio guardado. Un conflicto descarta el seguimiento de ese intento.
            try
            {
                await unitOfWork.SaveChangesAsync(cancellationToken);
                eliminados.Add(id);
            }
            catch (DocumentoValidadoException)
            {
                documento.Restaurar();
                errores.Add($"No se pudo borrar el documento {id} porque está en uso.");
            }
            catch (Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException)
            {
                documento.Restaurar();
                errores.Add($"No se pudo borrar el documento {id} porque cambió durante el borrado.");
            }
        }

        return Result.Exito(new ResultadoEliminacionLoteDto(eliminados.Count, errores, eliminados));
    }
}
