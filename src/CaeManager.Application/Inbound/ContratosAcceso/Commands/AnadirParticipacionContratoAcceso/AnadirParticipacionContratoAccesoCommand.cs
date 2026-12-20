using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.Commands.AnadirParticipacionContratoAcceso;

[AreaDelEncargo("ContratosAcceso")]
public record AnadirParticipacionContratoAccesoCommand(
    Guid ContratoAccesoId, Guid EmpresaContratistaId, DateOnly FechaAlta, Guid Version,
    TratamientoRequisitosReingreso? Tratamiento = null, Guid? ParticipacionPadreId = null)
    : ICommand<Guid>, IComandoInbound;

public class AnadirParticipacionContratoAccesoCommandValidator : AbstractValidator<AnadirParticipacionContratoAccesoCommand>
{
    public AnadirParticipacionContratoAccesoCommandValidator()
    {
        RuleFor(c => c.ContratoAccesoId).NotEmpty();
        RuleFor(c => c.EmpresaContratistaId).NotEmpty();
        RuleFor(c => c.FechaAlta).NotEmpty();
    }
}

public class AnadirParticipacionContratoAccesoCommandHandler(
    IContratoAccesoRepository repositorio, IEmpresasQueryContext empresasContext, IContratosAccesoQueryContext contratosContext,
    IAlcanceDatosService alcanceDatos, ICurrentUserService currentUserService, ITenantActual tenantActual,
    IUnitOfWork unitOfWork, IAutorizacionInbound autorizacionInbound, TimeProvider reloj)
    : IRequestHandler<AnadirParticipacionContratoAccesoCommand, Result<Guid>>
{
    public async Task<Result<Guid>> Handle(AnadirParticipacionContratoAccesoCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return Result.Fallo<Guid>(AutorizacionInboundErrores.SinCapacidad);

        var contrato = await repositorio.ReleerConParticipacionesPorIdAsync(request.ContratoAccesoId, cancellationToken);
        if (contrato is null || tenantActual.TenantId is not { } tenantId || contrato.TenantId != tenantId
            || !await ContratoAccesoAutorizacion.VisibleAsync(contrato.ClienteEmpresarialId, alcanceDatos, cancellationToken))
            return Result.Fallo<Guid>(ContratoAccesoErrores.NoEncontrado);

        if (request.Version == Guid.Empty)
            return Result.Fallo<Guid>(ContratoAccesoErrores.VersionRequerida);

        if (ConcurrenciaOptimista.Verificar(contrato, request.Version, "este contrato de acceso") is { } conflicto)
            return Result.Fallo<Guid>(conflicto);

        if (request.EmpresaContratistaId == contrato.ClienteEmpresarialId)
            return Result.Fallo<Guid>(ContratoAccesoErrores.CentroNoEncontrado);

        var idsElegibles = await AlcanceEmpresasContratistas.IdsElegiblesAsync(
            alcanceDatos, currentUserService, contratosContext.ContratosAcceso, cancellationToken);
        var contratistaElegible = await AlcanceEmpresasContratistas
            .Elegibles(empresasContext.Empresas, empresasContext.RelacionesEmpresariales, idsElegibles)
            .AnyAsync(e => e.Id == request.EmpresaContratistaId && e.TenantId == tenantId, cancellationToken);
        if (!contratistaElegible)
            return Result.Fallo<Guid>(ContratoAccesoErrores.NoEncontrado);

        Guid? usuario = null;
        if (request.Tratamiento is not null)
        {
            usuario = await currentUserService.ObtenerUsuarioActualIdAsync();
            if (usuario is null || usuario == Guid.Empty)
                return Result.Fallo<Guid>(ContratoAccesoErrores.SinUsuario);
        }

        ParticipacionContratoAcceso participacion;
        try
        {
            participacion = contrato.AnadirParticipacion(request.EmpresaContratistaId, request.FechaAlta,
                request.Tratamiento, usuario, usuario is null ? null : reloj.GetUtcNow().UtcDateTime, request.ParticipacionPadreId);
        }
        catch (ArgumentException ex)
        {
            return Result.Fallo<Guid>(Error.Crear("ContratoAcceso.FechaAltaInvalida", ex.Message));
        }
        catch (InvalidOperationException ex)
        {
            return Result.Fallo<Guid>(ContratoAccesoErrores.TransicionNoPermitida(ex.Message));
        }

        await unitOfWork.SaveChangesAsync(cancellationToken);
        return Result.Exito(participacion.Id);
    }
}
