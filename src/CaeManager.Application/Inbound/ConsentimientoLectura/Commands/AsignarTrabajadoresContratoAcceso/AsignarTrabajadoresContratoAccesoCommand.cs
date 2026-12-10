using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tenants;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.Trabajadores;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ConsentimientoLectura.Commands.AsignarTrabajadoresContratoAcceso;

/// <summary>
/// El Administrador del Tenant TEC asigna varios de sus Trabajadores a la vez a un contrato de acceso de un Tenant TCE y a su
/// Centro: el drawer «Asignar Trabajadores» (maqueta «Acceso a Centros · confirmar, asignar y emitir», tableros 2.2 y 2.4).
/// Todo o nada (2.4, «Error»): si una asignación no se puede hacer, no se guarda ninguna. Cada asignación nace pendiente de
/// confirmar por el Tenant TCE, como en <c>AsignarTrabajadorContratoAccesoCommand</c>. Devuelve los Ids en el orden pedido.
/// </summary>
/// <param name="CentroId">El Centro que la pantalla mostró para el contrato: tiene que seguir siendo el suyo.</param>
[AreaDelEncargo("AutorizacionesLectura")]
public record AsignarTrabajadoresContratoAccesoCommand(Guid ContratoAccesoId, Guid CentroId, IReadOnlyList<Guid> TrabajadorIds)
    : ICommand<IReadOnlyList<Guid>>;

public class AsignarTrabajadoresContratoAccesoCommandValidator : AbstractValidator<AsignarTrabajadoresContratoAccesoCommand>
{
    /// <summary>Tope de una selección: más que los Trabajadores que cabe esperar en un contrato, para que una petición no crezca sin límite.</summary>
    public const int MaximoPorPeticion = 200;

    public AsignarTrabajadoresContratoAccesoCommandValidator()
    {
        RuleFor(c => c.ContratoAccesoId).NotEmpty();
        RuleFor(c => c.CentroId).NotEmpty();
        RuleFor(c => c.TrabajadorIds).Cascade(CascadeMode.Stop).NotEmpty()
            .Must(ids => ids.Count <= MaximoPorPeticion).WithMessage($"Como mucho {MaximoPorPeticion} Trabajadores a la vez.")
            .Must(ids => ids.Distinct().Count() == ids.Count).WithMessage("Un Trabajador repetido en la selección.");
        RuleForEach(c => c.TrabajadorIds).NotEmpty();
    }
}

/// <summary>
/// Las mismas comprobaciones que <c>AsignarTrabajadorContratoAccesoCommandHandler</c>, en el mismo orden: autoridad en
/// <see cref="AutoridadDecisionTenantTec"/> antes de leer nada; el contrato vinculado con el Tenant TEC del contexto y nunca el
/// propio (el mismo error para «no existe» y «no es tuyo»); su Centro actual; y cada Trabajador del Tenant activo, no eliminado
/// ni anonimizado, sin una asignación vigente al contrato. La primera que falla corta antes de añadir nada al repositorio y se
/// guarda una sola vez: el índice único filtrado (una vigente y no Rechazada por contrato y Trabajador) cierra la carrera y
/// deshace la tanda entera. Sin recorte por cartera: solo el Administrador, cuyo alcance es el Tenant entero.
/// </summary>
public class AsignarTrabajadoresContratoAccesoCommandHandler(
    IAutorizacionInbound autorizacionInbound,
    ISesionPrivilegiadaActual sesionPrivilegiada,
    IActorAuditoria actorAuditoria,
    ICurrentUserService currentUserService,
    ITenantActual tenantActual,
    IAdministradorDelTenantPropietario administradorDelTenant,
    ILectorContratosVinculadosTec contratosVinculados,
    ITrabajadoresQueryContext trabajadoresContext,
    IDecisionesTenantTecRepository repositorio,
    IUnitOfWork unitOfWork,
    IDescarteCambiosPendientes descarteCambios,
    TimeProvider reloj)
    : IRequestHandler<AsignarTrabajadoresContratoAccesoCommand, Result<IReadOnlyList<Guid>>>
{
    public async Task<Result<IReadOnlyList<Guid>>> Handle(AsignarTrabajadoresContratoAccesoCommand request, CancellationToken cancellationToken)
    {
        var autoridad = await AutoridadDecisionTenantTec.ComprobarAsync(
            autorizacionInbound, sesionPrivilegiada, actorAuditoria, currentUserService, tenantActual, administradorDelTenant, cancellationToken);
        if (autoridad.EsFallido)
            return Result.Fallo<IReadOnlyList<Guid>>(autoridad.Error);

        if (tenantActual.TenantId is not { } tenantPropio)
            return Result.Fallo<IReadOnlyList<Guid>>(DecisionesTenantTecErrores.ContratoNoEncontrado);

        var contrato = (await contratosVinculados.ContratosVinculadosAsync(cancellationToken))
            .FirstOrDefault(c => c.ContratoAccesoId == request.ContratoAccesoId);
        if (contrato is null || contrato.TenantTceId == tenantPropio)
            return Result.Fallo<IReadOnlyList<Guid>>(DecisionesTenantTecErrores.ContratoNoEncontrado);
        if (contrato.CentroId != request.CentroId)
            return Result.Fallo<IReadOnlyList<Guid>>(DecisionesTenantTecErrores.CentroNoEsDelContrato);

        var pedidos = request.TrabajadorIds.ToList();
        var validos = await trabajadoresContext.Trabajadores
            .Where(t => pedidos.Contains(t.Id) && t.TenantId == tenantPropio && !t.EstaEliminado && t.AnonimizadoEnUtc == null)
            .Select(t => t.Id)
            .ToListAsync(cancellationToken);
        if (validos.Count != pedidos.Count)
            return Result.Fallo<IReadOnlyList<Guid>>(AutorizacionLecturaAutoridad.TrabajadorNoEncontrado);

        foreach (var trabajadorId in pedidos)
        {
            if (await repositorio.ObtenerAsignacionVigenteAsync(request.ContratoAccesoId, trabajadorId, cancellationToken) is not null)
                return Result.Fallo<IReadOnlyList<Guid>>(DecisionesTenantTecErrores.YaAsignado);
        }

        var ahora = reloj.GetUtcNow().UtcDateTime;
        var asignaciones = new List<AsignacionTrabajadorContratoAcceso>(pedidos.Count);
        try
        {
            foreach (var trabajadorId in pedidos)
            {
                asignaciones.Add(AsignacionTrabajadorContratoAcceso.Asignar(
                    contrato.TenantTceId, contrato.ContratoAccesoId, contrato.CentroId, trabajadorId, autoridad.Valor, ahora));
            }
        }
        catch (ArgumentException ex)
        {
            return Result.Fallo<IReadOnlyList<Guid>>(DecisionesTenantTecErrores.Invalido(ex.Message));
        }

        foreach (var asignacion in asignaciones)
            repositorio.AgregarAsignacion(asignacion);

        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException excepcion) when (ConsentimientoLecturaErrores.EsCarrera(excepcion))
        {
            // Otra asignación del mismo Trabajador a la vez: el índice deja pasar una y esta tanda no guarda ninguna.
            descarteCambios.DescartarCambiosPendientes();
            return Result.Fallo<IReadOnlyList<Guid>>(DecisionesTenantTecErrores.YaAsignado);
        }

        return Result.Exito<IReadOnlyList<Guid>>(asignaciones.Select(a => a.Id).ToList());
    }
}
