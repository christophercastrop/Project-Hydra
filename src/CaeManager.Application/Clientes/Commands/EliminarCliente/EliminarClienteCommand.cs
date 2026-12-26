using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using MediatR;

namespace CaeManager.Application.Clientes.Commands.EliminarCliente;

[AreaDelEncargo("Clientes")]
public record EliminarClienteCommand(Guid Id) : ICommand;

public class EliminarClienteCommandHandler(
    IEmpresaRepository repositorio, IAlcanceDatosService alcanceDatos, IUnitOfWork unitOfWork,
    ICurrentUserService currentUserService, ILimiteEmpresaPropia empresaPropia, IInvalidadorAlcance invalidadorAlcance)
    : IRequestHandler<EliminarClienteCommand, Result>
{
    public Task<Result> Handle(EliminarClienteCommand request, CancellationToken cancellationToken) =>
        BajaDeEmpresa.EjecutarAsync(
            empresaPropia, invalidadorAlcance, ct => EliminarAsync(request, ct), cancellationToken);

    private async Task<Result> EliminarAsync(EliminarClienteCommand request, CancellationToken cancellationToken)
    {
        var empresa = await repositorio.ObtenerPorIdAsync(request.Id, cancellationToken);
        if (empresa is null || !await alcanceDatos.ClienteVisibleAsync(empresa.Id, cancellationToken))
            return Result.Fallo(Error.Crear("Cliente.NoEncontrado", "No encontramos este Cliente."));

        if (await repositorio.TieneCentrosComoTitularAsync(request.Id, cancellationToken))
            return Result.Fallo(Error.Crear(
                "Cliente.TieneCentrosActivos",
                "No puedes eliminar un Cliente con centros activos. Da de baja sus centros primero."));

        if (await repositorio.TieneVehiculosAsync(empresa.Id, cancellationToken))
            return Result.Fallo(BajaDeEmpresa.TieneVehiculos("Cliente", "un Cliente"));

        // Auditoría Módulo 5, hallazgo crítico 7/9 — ver EliminarCentroCommand.
        var usuarioId = await currentUserService.ObtenerUsuarioActualIdAsync();
        if (usuarioId is null)
            return Result.Fallo(Error.Crear("Cliente.SinIdentidad", "No se pudo confirmar tu identidad. Vuelve a iniciar sesión e inténtalo de nuevo."));

        empresa.MarcarComoEliminado(usuarioId.Value);
        await unitOfWork.SaveChangesAsync(cancellationToken);

        return Result.Exito();
    }
}
