using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using MediatR;

namespace CaeManager.Application.Subcontratas.Commands.EliminarSubcontrata;

[AreaDelEncargo("Subcontratas")]
public record EliminarSubcontrataCommand(Guid Id) : ICommand;

public class EliminarSubcontrataCommandHandler(
    IEmpresaRepository repositorio, IAlcanceDatosService alcanceDatos, IUnitOfWork unitOfWork,
    ICurrentUserService currentUserService, ILimiteEmpresaPropia empresaPropia, IInvalidadorAlcance invalidadorAlcance)
    : IRequestHandler<EliminarSubcontrataCommand, Result>
{
    public Task<Result> Handle(EliminarSubcontrataCommand request, CancellationToken cancellationToken) =>
        BajaDeEmpresa.EjecutarAsync(
            empresaPropia, invalidadorAlcance, ct => EliminarAsync(request, ct), cancellationToken);

    private async Task<Result> EliminarAsync(EliminarSubcontrataCommand request, CancellationToken cancellationToken)
    {
        var subcontrata = await repositorio.ObtenerPorIdAsync(request.Id, cancellationToken);
        if (subcontrata is null || !await alcanceDatos.SubcontrataParaGestionVisibleAsync(subcontrata.Id, cancellationToken))
            return Result.Fallo(Error.Crear("Subcontrata.NoEncontrada", "No encontramos esta subcontrata."));

        if (await repositorio.TieneTrabajadoresComoSubcontrataAsync(request.Id, cancellationToken))
            return Result.Fallo(Error.Crear(
                "Subcontrata.TieneTrabajadores",
                "No puedes eliminar una subcontrata con trabajadores. Da de baja a sus trabajadores primero."));

        if (await BajaDeEmpresa.TieneCentrosAsync(subcontrata, repositorio, cancellationToken))
            return Result.Fallo(BajaDeEmpresa.TieneCentros);

        if (await repositorio.TieneVehiculosAsync(subcontrata.Id, cancellationToken))
            return Result.Fallo(BajaDeEmpresa.TieneVehiculos("Subcontrata", "una subcontrata"));

        var usuarioId = await currentUserService.ObtenerUsuarioActualIdAsync();
        if (usuarioId is null)
            return Result.Fallo(Error.Crear("Subcontrata.SinIdentidad", "No se pudo confirmar tu identidad. Vuelve a iniciar sesión e inténtalo de nuevo."));

        subcontrata.MarcarComoEliminado(usuarioId.Value);
        await unitOfWork.SaveChangesAsync(cancellationToken);

        return Result.Exito();
    }
}
