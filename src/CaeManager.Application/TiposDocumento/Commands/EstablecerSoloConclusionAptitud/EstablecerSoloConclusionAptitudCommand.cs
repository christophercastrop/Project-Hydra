using CaeManager.Application.Common;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tenants;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using FluentValidation;
using MediatR;

namespace CaeManager.Application.TiposDocumento.Commands.EstablecerSoloConclusionAptitud;

/// <summary>
/// Pone o quita la marca «solo conclusión de aptitud» de un tipo de documento del Tenant actual. Es un acto propio, no un
/// campo de la edición del tipo, porque cambia quién puede leer Documentos de salud ya subidos: qué abre y qué cierra está
/// en <see cref="TipoDocumento.SoloConclusionAptitud"/>. Quién puede: <see cref="AutoridadSoloConclusionAptitud"/>.
/// No toca ninguna evidencia ya registrada, que guarda su propia copia de la marca.
/// </summary>
[AreaDelEncargo("TiposDocumento")]
public record EstablecerSoloConclusionAptitudCommand(Guid TipoDocumentoId, bool SoloConclusion) : ICommand;

public class EstablecerSoloConclusionAptitudCommandValidator : AbstractValidator<EstablecerSoloConclusionAptitudCommand>
{
    public EstablecerSoloConclusionAptitudCommandValidator()
    {
        RuleFor(c => c.TipoDocumentoId).NotEmpty();
    }
}

public class EstablecerSoloConclusionAptitudCommandHandler(
    ISesionPrivilegiadaActual sesionPrivilegiada,
    IActorAuditoria actorAuditoria,
    ITenantActual tenantActual,
    ICurrentUserService currentUserService,
    IAdministradorDelTenantPropietario administradorDelTenant,
    ITipoDocumentoRepository repositorio,
    IUnitOfWork unitOfWork)
    : IRequestHandler<EstablecerSoloConclusionAptitudCommand, Result>
{
    public static readonly Error NoEncontrado = Error.Crear("TipoDocumento.NoEncontrado", "No encontramos ese tipo de documento.");

    public static readonly Error NoEsDeSalud = Error.Crear(
        "TipoDocumento.SoloConclusionNoEsDeSalud",
        "Solo puede marcarse un tipo de documento que trate datos de salud.");

    public static readonly Error NoEsDeTrabajador = Error.Crear(
        "TipoDocumento.SoloConclusionNoEsDeTrabajador",
        "Solo puede marcarse un tipo de documento de Trabajador.");

    public async Task<Result> Handle(EstablecerSoloConclusionAptitudCommand request, CancellationToken cancellationToken)
    {
        if (!await AutoridadSoloConclusionAptitud.PuedeCambiarAsync(
                sesionPrivilegiada, actorAuditoria, tenantActual, currentUserService, administradorDelTenant, cancellationToken))
            return Result.Fallo(AutoridadSoloConclusionAptitud.SoloAdministradorConCuentaPropia);

        // El filtro de Tenant ya oculta los tipos de otro Tenant; se repite a mano, y con la misma respuesta que un tipo
        // inexistente, para no confirmar que existe. Lectura actualizada: con la instancia que el circuito ya rastreaba, y otra
        // sesión habiendo cambiado la marca, asignar el valor viejo no escribiría nada y se respondería que se ha quitado.
        var tipo = await repositorio.ObtenerPorIdActualizadoAsync(request.TipoDocumentoId, cancellationToken);
        if (tipo is null || tipo.TenantId != tenantActual.TenantId)
            return Result.Fallo(NoEncontrado);

        // Las dos condiciones de TipoDocumento.EstablecerSoloConclusionAptitud, que solo rigen al poner la marca.
        if (request.SoloConclusion && !tipo.RevelaSalud)
            return Result.Fallo(NoEsDeSalud);
        if (request.SoloConclusion && tipo.AmbitoAplicacion != AmbitoAplicacion.Trabajador)
            return Result.Fallo(NoEsDeTrabajador);

        tipo.EstablecerSoloConclusionAptitud(request.SoloConclusion);
        await unitOfWork.SaveChangesAsync(cancellationToken);
        return Result.Exito();
    }
}
