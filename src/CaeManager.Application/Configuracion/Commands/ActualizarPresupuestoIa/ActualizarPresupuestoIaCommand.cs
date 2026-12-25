using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Configuracion;
using FluentValidation;
using MediatR;

namespace CaeManager.Application.Configuracion.Commands.ActualizarPresupuestoIa;

/// <summary>
/// Va aparte de <c>ActualizarParametroSistemaCommand</c>/<c>ActualizarConfiguracionOperativaCommand</c>
/// (mismo criterio: son secciones distintas de <c>/configuracion</c>) — límite blando de
/// gasto mensual en IA documental (Horizonte 2.7 del plan). <paramref name="PresupuestoMensualIaUsd"/>
/// en <c>null</c> desactiva el aviso.
/// </summary>
[AreaDelEncargo("Configuracion")]
public record ActualizarPresupuestoIaCommand(decimal? PresupuestoMensualIaUsd) : ICommand;

public class ActualizarPresupuestoIaCommandValidator : AbstractValidator<ActualizarPresupuestoIaCommand>
{
    public ActualizarPresupuestoIaCommandValidator()
    {
        RuleFor(c => c.PresupuestoMensualIaUsd)
            .GreaterThanOrEqualTo(0)
            .When(c => c.PresupuestoMensualIaUsd is not null)
            .WithMessage("El presupuesto mensual de IA no puede ser negativo.");

        // Se muestra y se guarda en dólares con céntimos: un tercer decimal se aceptaría y al reabrir se vería otro importe.
        RuleFor(c => c.PresupuestoMensualIaUsd)
            .Must(valor => decimal.Round(valor!.Value, 2) == valor.Value)
            .When(c => c.PresupuestoMensualIaUsd is not null)
            .WithMessage("El presupuesto mensual de IA admite como máximo dos decimales.");
    }
}

/// <summary>Solo el Administrador (<see cref="AutoridadAjustesDelTenant"/>): el presupuesto vale para todo el Tenant.</summary>
public class ActualizarPresupuestoIaCommandHandler(
    ICurrentUserService currentUserService,
    IParametroSistemaRepository repositorio,
    IUnitOfWork unitOfWork)
    : IRequestHandler<ActualizarPresupuestoIaCommand, Result>
{
    public async Task<Result> Handle(ActualizarPresupuestoIaCommand request, CancellationToken cancellationToken)
    {
        if (!await AutoridadAjustesDelTenant.PuedeEditarAsync(currentUserService))
            return Result.Fallo(AutoridadAjustesDelTenant.SoloAdministrador);

        var parametros = await repositorio.ObtenerAsync(cancellationToken);

        try
        {
            parametros.ActualizarPresupuestoIa(request.PresupuestoMensualIaUsd);
        }
        catch (ArgumentException ex)
        {
            return Result.Fallo(Error.Crear("ParametroSistema.Invalido", ex.Message));
        }

        await unitOfWork.SaveChangesAsync(cancellationToken);
        return Result.Exito();
    }
}
