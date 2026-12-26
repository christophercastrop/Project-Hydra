using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using MediatR;

namespace CaeManager.Application.Centros.Commands.MarcarCanalGestionPrincipal;

/// <summary>
/// Designa el canal por defecto del Centro (Project-Hydra-Negocio/tecnico/docs/ux-audit/PLAN-EJECUCION-UX.md § 0.6, Lote
/// 0-E). Desmarca el anterior en la misma transacción — "a lo sumo uno" lo
/// sostiene además un índice único filtrado, ver
/// <c>CanalGestionDocumentalConfiguration</c>. PostgreSQL lo comprueba en cada
/// sentencia y EF Core no garantiza su orden, así que son dos guardados:
/// primero se desmarca y después se marca.
/// </summary>
[AreaDelEncargo("Centros")]
public record MarcarCanalGestionPrincipalCommand(Guid Id) : ICommand;

public class MarcarCanalGestionPrincipalCommandHandler(
    ICanalGestionDocumentalRepository repositorio, IAlcanceDatosService alcanceDatos, IUnitOfWork unitOfWork,
    ITransaccionDeComando transaccion)
    : IRequestHandler<MarcarCanalGestionPrincipalCommand, Result>
{
    public Task<Result> Handle(MarcarCanalGestionPrincipalCommand request, CancellationToken cancellationToken) =>
        transaccion.EjecutarAsync(ct => MarcarAsync(request, ct), cancellationToken);

    private async Task<Result> MarcarAsync(MarcarCanalGestionPrincipalCommand request, CancellationToken cancellationToken)
    {
        var canal = await repositorio.ObtenerPorIdAsync(request.Id, cancellationToken);
        // Alcance de gestión, no de lectura — ver IAlcanceDatosService.ObtenerCentroIdsParaGestionAsync.
        if (canal is null || !await alcanceDatos.CentroParaGestionVisibleAsync(canal.CentroId, cancellationToken))
            return Result.Fallo(Error.Crear("CanalGestion.NoEncontrado", "No encontramos este acceso."));

        if (canal.EsPrincipal)
            return Result.Exito();

        var principales = (await repositorio.ObtenerPorCentroAsync(canal.CentroId, cancellationToken))
            .Where(c => c.EsPrincipal).ToList();
        foreach (var anterior in principales)
            anterior.DejarDeSerPrincipal();
        if (principales.Count > 0)
            await unitOfWork.SaveChangesAsync(cancellationToken);

        canal.MarcarComoPrincipal();
        await unitOfWork.SaveChangesAsync(cancellationToken);

        return Result.Exito();
    }
}
