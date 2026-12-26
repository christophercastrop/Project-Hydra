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
/// primero se desmarca y después se marca. Si se pierde la respuesta del COMMIT no se
/// repite lo ya guardado: otra persona pudo elegir después un acceso distinto.
/// </summary>
[AreaDelEncargo("Centros")]
public record MarcarCanalGestionPrincipalCommand(Guid Id) : ICommand;

public class MarcarCanalGestionPrincipalCommandHandler(
    ICanalGestionDocumentalRepository repositorio, IAlcanceDatosService alcanceDatos, IUnitOfWork unitOfWork,
    ITransaccionDeComando transaccion)
    : IRequestHandler<MarcarCanalGestionPrincipalCommand, Result>
{
    // No llega a quien llama: deshace una transacción en la que no había nada que guardar.
    private static readonly Error YaEraPrincipal =
        Error.Crear("CanalGestion.YaEraPrincipal", "Este acceso ya era el principal.");

    public async Task<Result> Handle(MarcarCanalGestionPrincipalCommand request, CancellationToken cancellationToken)
    {
        // Recuperar la confirmación exige una auditoría nueva en cada intento confirmado, así que el intento sin cambios no confirma.
        var resultado = await transaccion.EjecutarConRecuperacionAsync(ct => MarcarAsync(request, ct), cancellationToken);
        return resultado.EsFallido && resultado.Error == YaEraPrincipal ? Result.Exito() : resultado;
    }

    private async Task<Result> MarcarAsync(MarcarCanalGestionPrincipalCommand request, CancellationToken cancellationToken)
    {
        var canal = await repositorio.ObtenerPorIdAsync(request.Id, cancellationToken);
        // Alcance de gestión, no de lectura — ver IAlcanceDatosService.ObtenerCentroIdsParaGestionAsync.
        if (canal is null || !await alcanceDatos.CentroParaGestionVisibleAsync(canal.CentroId, cancellationToken))
            return Result.Fallo(Error.Crear("CanalGestion.NoEncontrado", "No encontramos este acceso."));

        if (canal.EsPrincipal)
            return Result.Fallo(YaEraPrincipal);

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
