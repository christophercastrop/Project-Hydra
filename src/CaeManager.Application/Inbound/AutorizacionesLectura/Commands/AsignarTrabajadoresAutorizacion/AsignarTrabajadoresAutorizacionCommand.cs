using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Common;
using CaeManager.Application.Tenants;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.Trabajadores;
using CaeManager.Domain.Inbound.AutorizacionesLectura;
using CaeManager.Domain.Common;
using FluentValidation;
using MediatR;

namespace CaeManager.Application.Inbound.AutorizacionesLectura.Commands.AsignarTrabajadoresAutorizacion;

/// <summary>Añade Trabajadores a una autorización sin revocar. Los que ya estaban asignados se ignoran.</summary>
[AreaDelEncargo("AutorizacionesLectura")]
public record AsignarTrabajadoresAutorizacionCommand(Guid AutorizacionId, IReadOnlyList<Guid> TrabajadorIds, Guid Version = default)
    : ICommand;

public class AsignarTrabajadoresAutorizacionCommandValidator : AbstractValidator<AsignarTrabajadoresAutorizacionCommand>
{
    public AsignarTrabajadoresAutorizacionCommandValidator()
    {
        RuleFor(c => c.AutorizacionId).NotEmpty();
        RuleFor(c => c.TrabajadorIds).NotEmpty();
        RuleForEach(c => c.TrabajadorIds).NotEmpty();
    }
}

public class AsignarTrabajadoresAutorizacionCommandHandler(
    IAutorizacionLecturaRepository repositorio,
    ITrabajadoresQueryContext trabajadoresContext,
    ICurrentUserService currentUserService,
    IUnitOfWork unitOfWork, IAutorizacionInbound autorizacionInbound,
    ITenantActual tenantActual,
    IAdministradorDelTenantPropietario administradorDelTenant)
    : IRequestHandler<AsignarTrabajadoresAutorizacionCommand, Result>
{
    public async Task<Result> Handle(AsignarTrabajadoresAutorizacionCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.ParticipanteTec, cancellationToken))
            return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);

        if (!await AutorizacionLecturaAutoridad.EsAdministradorAsync(currentUserService))
            return Result.Fallo(AutorizacionLecturaAutoridad.SoloAdministrador);

        // Ampliar la lectura es concederla: solo una cuenta Administrador del propio Tenant (B9-2).
        if (!await AutorizacionLecturaAutoridad.EsAdministradorConCuentaPropiaAsync(
                currentUserService, tenantActual, administradorDelTenant, cancellationToken))
            return Result.Fallo(AutorizacionLecturaAutoridad.SoloAdministradorConCuentaPropia);

        var autorizacion = await repositorio.ObtenerPorIdAsync(request.AutorizacionId, cancellationToken);
        if (autorizacion is null)
            return Result.Fallo(AutorizacionLecturaAutoridad.NoEncontrada);

        if (ConcurrenciaOptimista.Verificar(autorizacion, request.Version, "esta autorización de lectura") is { } conflicto)
            return Result.Fallo(conflicto);

        if (autorizacion.EstaRevocada)
            return Result.Fallo(AutorizacionLecturaAutoridad.Revocada);

        var trabajadorIds = request.TrabajadorIds.Distinct().ToList();
        if (!await TrabajadoresDelTenant.ExistenTodosAsync(trabajadoresContext, trabajadorIds, cancellationToken))
            return Result.Fallo(AutorizacionLecturaAutoridad.TrabajadorNoEncontrado);

        var yaAsignados = (await repositorio.ObtenerTrabajadoresAsync(autorizacion.Id, cancellationToken))
            .Select(t => t.TrabajadorId)
            .ToHashSet();
        var nuevos = trabajadorIds.Where(id => !yaAsignados.Contains(id)).ToList();
        if (nuevos.Count == 0)
            return Result.Exito();

        foreach (var trabajadorId in nuevos)
            repositorio.AgregarTrabajador(autorizacion.AsignarTrabajador(trabajadorId));

        await unitOfWork.SaveChangesAsync(cancellationToken);

        return Result.Exito();
    }
}
