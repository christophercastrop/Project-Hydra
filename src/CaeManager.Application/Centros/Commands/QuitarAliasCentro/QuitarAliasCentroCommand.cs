using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using MediatR;

namespace CaeManager.Application.Centros.Commands.QuitarAliasCentro;

/// <summary>
/// Quita un nombre apuntado en un Centro. Mismo criterio de quién puede que <c>AnadirAliasCentroCommand</c>: cualquiera
/// que gestione el Centro corrige lo que apuntó otra persona. Si el nombre ya no está, responde éxito.
/// </summary>
[AreaDelEncargo("Centros")]
public record QuitarAliasCentroCommand(Guid CentroId, Guid AliasId) : ICommand;

public class QuitarAliasCentroCommandHandler(
    ICentroRepository centros,
    ICentroAliasRepository repositorio,
    IAlcanceDatosService alcanceDatos,
    IUnitOfWork unitOfWork)
    : IRequestHandler<QuitarAliasCentroCommand, Result>
{
    public async Task<Result> Handle(QuitarAliasCentroCommand request, CancellationToken cancellationToken)
    {
        var centro = await centros.ObtenerPorIdAsync(request.CentroId, cancellationToken);
        if (centro is null || !await alcanceDatos.CentroParaGestionVisibleAsync(centro.Id, cancellationToken))
            return Result.Fallo(Error.Crear("Centro.NoEncontrado", "No encontramos este centro."));

        // Se busca entre los del Centro ya autorizado: el Id de un alias de otro Centro no encuentra nada.
        var alias = (await repositorio.ListarPorCentroAsync(centro.Id, cancellationToken)).FirstOrDefault(a => a.Id == request.AliasId);
        if (alias is null)
            return Result.Exito();

        repositorio.Quitar(alias);
        await unitOfWork.SaveChangesAsync(cancellationToken);

        return Result.Exito();
    }
}
