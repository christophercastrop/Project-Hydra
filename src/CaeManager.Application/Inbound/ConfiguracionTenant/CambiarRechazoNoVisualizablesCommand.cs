using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.Configuracion;
using FluentValidation;
using MediatR;

namespace CaeManager.Application.Inbound.ConfiguracionTenant;

/// <summary>
/// Activa o desactiva el rechazo automático de documentos que no se pueden mostrar. Solo guarda la preferencia del Tenant
/// TCE, con la misma autorización que los demás ajustes de gobierno (<see cref="CambiarInterruptorCadenaInboundCommand"/>).
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public sealed record CambiarRechazoNoVisualizablesCommand(bool Rechazar, int VersionEsperada)
    : ICommand, IComandoInbound;

public sealed class CambiarRechazoNoVisualizablesCommandValidator : AbstractValidator<CambiarRechazoNoVisualizablesCommand>
{
    public CambiarRechazoNoVisualizablesCommandValidator()
    {
        RuleFor(c => c.VersionEsperada).GreaterThanOrEqualTo(0);
    }
}

public sealed class CambiarRechazoNoVisualizablesCommandHandler(
    IConfiguracionInboundTenantRepository repositorio,
    ICurrentUserService currentUser,
    IUnitOfWork unitOfWork,
    IDescarteCambiosPendientes descarteCambios,
    TimeProvider reloj,
    ISender mediador,
    IAutorizacionInbound autorizacionInbound)
    : IRequestHandler<CambiarRechazoNoVisualizablesCommand, Result>
{
    public async Task<Result> Handle(CambiarRechazoNoVisualizablesCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GobernarInbound, cancellationToken))
            return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);

        if (!await mediador.Send(new LineaInboundVigenteQuery(), cancellationToken))
            return Result.Fallo(ConfiguracionInboundErrores.SinLineaInbound);

        if (await currentUser.ObtenerUsuarioActualIdAsync() is not { } usuarioId || usuarioId == Guid.Empty)
            return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);

        return await GuardarAjusteInbound.EjecutarAsync(repositorio, unitOfWork, descarteCambios, request.VersionEsperada,
            c => c.CambiarRechazoNoVisualizables(request.Rechazar, usuarioId, reloj.GetUtcNow().UtcDateTime), cancellationToken);
    }
}
