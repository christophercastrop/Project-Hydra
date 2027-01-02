using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Configuracion;
using FluentValidation;
using MediatR;

namespace CaeManager.Application.Configuracion.Commands.ActualizarParametroSistema;

[AreaDelEncargo("Configuracion")]
public record ActualizarParametroSistemaCommand(int UmbralAmbarDias, int UmbralRojoDias, int? ToleranciaMensualDias = null) : ICommand;

public class ActualizarParametroSistemaCommandValidator : AbstractValidator<ActualizarParametroSistemaCommand>
{
    public ActualizarParametroSistemaCommandValidator()
    {
        RuleFor(c => c.ToleranciaMensualDias).GreaterThan(0).WithMessage("La tolerancia mensual debe ser mayor que cero.");
        RuleFor(c => c.UmbralRojoDias).GreaterThan(0).WithMessage("El umbral rojo debe ser mayor que cero.");
        RuleFor(c => c.UmbralAmbarDias)
            .GreaterThan(c => c.UmbralRojoDias)
            .WithMessage("El umbral ámbar debe ser mayor que el umbral rojo.");
    }
}

/// <summary>Solo el Administrador (<see cref="AutoridadAjustesDelTenant"/>): los umbrales valen para todo el Tenant.</summary>
public class ActualizarParametroSistemaCommandHandler(
    ICurrentUserService currentUserService,
    IParametroSistemaRepository repositorio,
    IUnitOfWork unitOfWork)
    : IRequestHandler<ActualizarParametroSistemaCommand, Result>
{
    public async Task<Result> Handle(ActualizarParametroSistemaCommand request, CancellationToken cancellationToken)
    {
        if (!await AutoridadAjustesDelTenant.PuedeEditarAsync(currentUserService))
            return Result.Fallo(AutoridadAjustesDelTenant.SoloAdministrador);

        var parametros = await repositorio.ObtenerAsync(cancellationToken);

        try
        {
            parametros.Actualizar(request.UmbralAmbarDias, request.UmbralRojoDias, request.ToleranciaMensualDias);
        }
        catch (ArgumentException ex)
        {
            return Result.Fallo(Error.Crear("ParametroSistema.Invalido", ex.Message));
        }

        await unitOfWork.SaveChangesAsync(cancellationToken);
        return Result.Exito();
    }
}
