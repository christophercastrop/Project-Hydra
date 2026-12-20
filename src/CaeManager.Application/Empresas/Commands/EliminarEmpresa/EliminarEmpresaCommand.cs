using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using MediatR;

namespace CaeManager.Application.Empresas.Commands.EliminarEmpresa;

[AreaDelEncargo("Empresas")]
public record EliminarEmpresaCommand(Guid Id) : ICommand;

public class EliminarEmpresaCommandHandler(
    IEmpresaRepository repositorio, IAlcanceDatosService alcanceDatos, IUnitOfWork unitOfWork,
    ICurrentUserService currentUserService, ILimiteEmpresaPropia empresaPropia, IInvalidadorAlcance invalidadorAlcance)
    : IRequestHandler<EliminarEmpresaCommand, Result>
{
    public Task<Result> Handle(EliminarEmpresaCommand request, CancellationToken cancellationToken) =>
        BajaDeEmpresaPropia.EjecutarAsync(
            [request.Id], repositorio, empresaPropia, invalidadorAlcance, ct => EliminarAsync(request, ct), cancellationToken);

    private async Task<Result> EliminarAsync(EliminarEmpresaCommand request, CancellationToken cancellationToken)
    {
        var empresa = await repositorio.ObtenerPorIdAsync(request.Id, cancellationToken);
        // Defensa en profundidad (REC-149): inalcanzable para el rol Cliente
        // vía AutorizacionEscrituraBehavior; alcance de gestión como segunda
        // barrera independiente.
        if (empresa is null || !await alcanceDatos.EmpresaParaGestionVisibleAsync(empresa.Id, cancellationToken))
            return Result.Fallo(Error.Crear("Empresa.NoEncontrada", "No encontramos esta empresa."));

        if (await repositorio.TieneTrabajadoresAsync(request.Id, cancellationToken))
            return Result.Fallo(Error.Crear(
                "Empresa.TieneTrabajadores",
                "No puedes eliminar una empresa con trabajadores. Da de baja a sus trabajadores primero."));

        if (await BajaDeEmpresaPropia.TieneCentrosAsync(empresa, repositorio, cancellationToken))
            return Result.Fallo(BajaDeEmpresaPropia.TieneCentros);

        // Auditoría Módulo 5, hallazgo crítico 7/9 — ver EliminarCentroCommand.
        var usuarioId = await currentUserService.ObtenerUsuarioActualIdAsync();
        if (usuarioId is null)
            return Result.Fallo(Error.Crear("Empresa.SinIdentidad", "No se pudo confirmar tu identidad. Vuelve a iniciar sesión e inténtalo de nuevo."));

        empresa.MarcarComoEliminado(usuarioId.Value);
        await unitOfWork.SaveChangesAsync(cancellationToken);

        return Result.Exito();
    }
}
