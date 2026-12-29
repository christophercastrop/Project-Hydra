using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Application.Tenants;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.Configuracion;
using FluentValidation;
using MediatR;

namespace CaeManager.Application.Inbound.ConfiguracionTenant;

[AreaDelEncargo("ContratosAcceso")]
public sealed record CambiarAltaSubcontratacionCommand(ModoAltaSubcontratacion Modo, int VersionEsperada)
    : ICommand, IComandoInbound;

public sealed class CambiarAltaSubcontratacionCommandValidator : AbstractValidator<CambiarAltaSubcontratacionCommand>
{
    public CambiarAltaSubcontratacionCommandValidator()
    {
        RuleFor(c => c.Modo).IsInEnum();
        RuleFor(c => c.VersionEsperada).GreaterThanOrEqualTo(0);
    }
}

public sealed class CambiarAltaSubcontratacionCommandHandler(
    IConfiguracionInboundTenantRepository repositorio,
    ICurrentUserService currentUser,
    IUnitOfWork unitOfWork,
    IDescarteCambiosPendientes descarteCambios,
    TimeProvider reloj,
    ISender mediador,
    IAutorizacionInbound autorizacionInbound,
    ITenantActual tenant, IAdministradorDelTenantPropietario cuentas)
    : IRequestHandler<CambiarAltaSubcontratacionCommand, Result>
{
    public async Task<Result> Handle(CambiarAltaSubcontratacionCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GobernarInbound, cancellationToken))
            return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);

        if (!await mediador.Send(new LineaInboundVigenteQuery(), cancellationToken))
            return Result.Fallo(ConfiguracionInboundErrores.SinLineaInbound);

        if (tenant.TenantId is not { } propietario || propietario == Guid.Empty
            || await currentUser.ObtenerUsuarioActualIdAsync() is not { } usuarioId || usuarioId == Guid.Empty)
            return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);

        return await GuardarAjusteInbound.EjecutarAsync(repositorio, unitOfWork, descarteCambios, request.VersionEsperada,
            tenant, propietario, currentUser, usuarioId, autorizacionInbound, mediador, cuentas,
            c => c.CambiarAltaSubcontratacion(request.Modo, usuarioId, reloj.GetUtcNow().UtcDateTime), cancellationToken);
    }
}
