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
public sealed record CambiarPlazoRegistrosAccesoCommand(int? Dias, int VersionEsperada)
    : ICommand, IComandoInbound;

public sealed class CambiarPlazoRegistrosAccesoCommandValidator : AbstractValidator<CambiarPlazoRegistrosAccesoCommand>
{
    public CambiarPlazoRegistrosAccesoCommandValidator()
    {
        RuleFor(c => c.Dias).GreaterThan(0);
        RuleFor(c => c.VersionEsperada).GreaterThanOrEqualTo(0);
    }
}

public sealed class CambiarPlazoRegistrosAccesoCommandHandler(
    IConfiguracionInboundTenantRepository repositorio,
    ICurrentUserService currentUser,
    IUnitOfWork unitOfWork,
    IDescarteCambiosPendientes descarteCambios,
    TimeProvider reloj,
    ISender mediador,
    IAutorizacionInbound autorizacionInbound,
    ITenantActual tenant, IAdministradorDelTenantPropietario cuentas)
    : IRequestHandler<CambiarPlazoRegistrosAccesoCommand, Result>
{
    public async Task<Result> Handle(CambiarPlazoRegistrosAccesoCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GobernarInbound, cancellationToken))
            return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);

        if (!await mediador.Send(new LineaInboundVigenteQuery(), cancellationToken))
            return Result.Fallo(ConfiguracionInboundErrores.SinLineaInbound);

        if (tenant.TenantId is not { } propietario || propietario == Guid.Empty
            || await currentUser.ObtenerUsuarioActualIdAsync() is not { } usuarioId || usuarioId == Guid.Empty)
            return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);

        if (request.Dias is <= 0)
            return Result.Fallo(ConfiguracionInboundErrores.Invalida("Indica un plazo positivo en días o déjalo sin configurar."));

        return await GuardarAjusteInbound.EjecutarAsync(repositorio, unitOfWork, descarteCambios, request.VersionEsperada,
            tenant, propietario, currentUser, usuarioId, autorizacionInbound, mediador, cuentas,
            c => c.CambiarPlazoRegistrosAcceso(request.Dias, usuarioId, reloj.GetUtcNow().UtcDateTime), cancellationToken);
    }
}
