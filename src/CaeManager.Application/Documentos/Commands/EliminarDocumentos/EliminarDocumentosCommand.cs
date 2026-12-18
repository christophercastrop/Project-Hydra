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

        var eliminados = new List<Documento>();
        var errores = new List<string>();

        foreach (var id in request.Ids)
        {
            var documento = await repositorio.ObtenerPorIdAsync(id, cancellationToken);
            if (documento is null || !await alcanceDatos.DocumentoVisibleAsync(documento, proyectosContext, cancellationToken))
            {
                errores.Add("Un documento ya no existía.");
                continue;
            }

            if (!DocumentoOperativo.Es(documento))
            {
                errores.Add(DocumentoEnHistorial.NuevoError().Mensaje);
                continue;
            }

            documento.MarcarComoEliminado(usuarioId.Value);
            eliminados.Add(documento);
        }

        // Si el disparador rechaza una baja, la transacción revierte todo el lote.
        if (await EdicionDocumento.GuardarAsync(unitOfWork, cancellationToken) is { } error)
        {
            foreach (var documento in eliminados)
                documento.Restaurar();
            return Result.Fallo<ResultadoEliminacionLoteDto>(error);
        }

        return Result.Exito(new ResultadoEliminacionLoteDto(eliminados.Count, errores, eliminados.Select(d => d.Id).ToList()));
    }
}
