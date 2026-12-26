using CaeManager.Application.Asignaciones;
using CaeManager.Application.Common;
using CaeManager.Application.Documentos.Acreditacion;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Asignaciones;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using MediatR;

namespace CaeManager.Application.Centros.Commands.EliminarCentro;

[AreaDelEncargo("Centros")]
public record EliminarCentroCommand(Guid Id) : ICommand;

public class EliminarCentroCommandHandler(
    ICentroRepository repositorio,
    IAsignacionRepository asignaciones,
    IAlcanceDatosService alcanceDatos,
    IUnitOfWork unitOfWork,
    ICurrentUserService currentUserService,
    ISerializacionAltasAcreditacionEmpresa serializacionAltas,
    IInvalidadorAlcance invalidadorAlcance,
    ITenantActual tenantActual)
    : IRequestHandler<EliminarCentroCommand, Result>
{
    /// <summary>
    /// Bajo el mismo candado que crear o reabrir una Asignación (<see cref="ISerializacionAltasAcreditacionEmpresa"/>): las que
    /// se cierran aquí son todas las que el Centro tiene al confirmar.
    /// </summary>
    public Task<Result> Handle(EliminarCentroCommand request, CancellationToken cancellationToken)
    {
        var enviadaAGuardar = false;
        return serializacionAltas.EjecutarAsync(async ct =>
        {
            // Reintento tras un COMMIT que sí se confirmó pero se comunicó como error transitorio: el Centro que un intento
            // anterior mandó dar de baja consta de baja en la base, y no queda nada que hacer. Si ese intento se deshizo,
            // sigue activo y se repite entero.
            if (enviadaAGuardar && await repositorio.ObtenerIncluidoEliminadoActualizadoAsync(request.Id, tenantActual.TenantId, ct)
                    is { EstaEliminado: true })
                return Result.Exito();

            invalidadorAlcance.Invalidar();
            return await EliminarAsync(request, () => enviadaAGuardar = true, ct);
        }, cancellationToken);
    }

    private async Task<Result> EliminarAsync(EliminarCentroCommand request, Action antesDeGuardar, CancellationToken cancellationToken)
    {
        var centro = await repositorio.ObtenerPorIdAsync(request.Id, cancellationToken);
        // Alcance de gestión, no de lectura — ver IAlcanceDatosService.ObtenerCentroIdsParaGestionAsync.
        if (centro is null || !await alcanceDatos.CentroParaGestionVisibleAsync(centro.Id, cancellationToken))
            return Result.Fallo(Error.Crear("Centro.NoEncontrado", "No encontramos este centro."));

        // La identidad se resuelve aquí, no se recibe del comando (auditoría
        // Módulo 5, hallazgo crítico 7/9): un UsuarioId de contrato público es
        // auditoría falsificable — cualquier llamador, presente o futuro, puede
        // pasar el GUID que quiera. Sin sesión resuelta, se aborta: nunca se
        // atribuye el borrado a Guid.Empty.
        var usuarioId = await currentUserService.ObtenerUsuarioActualIdAsync();
        if (usuarioId is null)
            return Result.Fallo(Error.Crear("Centro.SinIdentidad", "No se pudo confirmar tu identidad. Vuelve a iniciar sesión e inténtalo de nuevo."));

        centro.MarcarComoEliminado(usuarioId.Value);
        await CierreDeAsignaciones.PorCentroEliminadoAsync(asignaciones, centro.Id, cancellationToken);
        antesDeGuardar();
        await repositorio.GuardarBajasAsync([centro.Id], ct => unitOfWork.SaveChangesAsync(ct), cancellationToken);

        return Result.Exito();
    }
}
