using CaeManager.Application.Common;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tenants;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Retencion;
using FluentValidation;
using MediatR;

namespace CaeManager.Application.Configuracion.Commands.FijarPlazoRetencionDocumentos;

/// <summary>
/// Plazo de conservación de los Documentos del Tenant propietario actual, de 1 a 5 años (decisión del 2026-11-18).
/// Una solicitud abierta conserva su lista y la ejecución comprueba el plazo vigente. Quién puede:
/// <see cref="AutoridadPlazoRetencionDocumentos"/>.
/// </summary>
[AreaDelEncargo("Configuracion")]
public record FijarPlazoRetencionDocumentosCommand(int Anios, int AniosVistos, Guid TenantPropietarioVistoId) : ICommand;

public class FijarPlazoRetencionDocumentosCommandValidator : AbstractValidator<FijarPlazoRetencionDocumentosCommand>
{
    public FijarPlazoRetencionDocumentosCommandValidator()
    {
        RuleFor(c => c.TenantPropietarioVistoId).NotEmpty();
        RuleFor(c => c.Anios)
            .InclusiveBetween(PlazoRetencionDocumentos.Minimo, PlazoRetencionDocumentos.Maximo)
            .WithMessage($"El plazo de conservación va de {PlazoRetencionDocumentos.Minimo} a {PlazoRetencionDocumentos.Maximo} años.");
    }
}

public class FijarPlazoRetencionDocumentosCommandHandler(
    ISesionPrivilegiadaActual sesionPrivilegiada,
    ITenantActual tenantActual,
    ICurrentUserService currentUserService,
    IAdministradorDelTenantPropietario administradorDelTenant,
    ITenantsQueryContext tenants,
    IParametroSistemaRepository repositorio,
    IUnitOfWork unitOfWork,
    IBloqueoPlazosConservacion bloqueo,
    ITransaccionDeComando transaccion)
    : IRequestHandler<FijarPlazoRetencionDocumentosCommand, Result>
{
    public Task<Result> Handle(FijarPlazoRetencionDocumentosCommand request, CancellationToken cancellationToken)
    {
        return transaccion.EjecutarConcesionAsync(async ct =>
        {
            if (tenantActual.TenantId is not { } tenantId || tenantId != request.TenantPropietarioVistoId
                || !await AutoridadPlazoRetencionDocumentos.PuedeFijarAsync(
                    sesionPrivilegiada, tenantActual, currentUserService, administradorDelTenant, tenants, ct))
                return Result.Fallo(AutoridadPlazoRetencionDocumentos.SoloAdministradorDelTenant);

            // La autoridad puede cambiar durante la espera. Se comprueba de nuevo antes de escribir.
            var general = await bloqueo.BloquearYLeerGeneralAsync(tenantId, ct);
            if (tenantActual.TenantId != tenantId || !await AutoridadPlazoRetencionDocumentos.PuedeFijarAsync(
                    sesionPrivilegiada, tenantActual, currentUserService, administradorDelTenant, tenants, ct))
                return Result.Fallo(AutoridadPlazoRetencionDocumentos.SoloAdministradorDelTenant);

            if (general != request.AniosVistos)
                return Result.Fallo(AutoridadPlazoRetencionDocumentos.PlazoModificado);

            var parametros = await repositorio.ObtenerAsync(ct);
            if (parametros.TenantId != tenantActual.TenantId)
                return Result.Fallo(AutoridadPlazoRetencionDocumentos.SoloAdministradorDelTenant);

            if (parametros.AniosRetencionDocumentos != request.AniosVistos)
                return Result.Fallo(AutoridadPlazoRetencionDocumentos.PlazoModificado);

            try
            {
                parametros.FijarPlazoRetencionDocumentos(request.Anios);
            }
            catch (ArgumentException ex)
            {
                return Result.Fallo(Error.Crear("PlazoRetencion.Invalido", ex.Message));
            }

            await unitOfWork.SaveChangesAsync(ct);
            return Result.Exito();
        }, cancellationToken);
    }
}
