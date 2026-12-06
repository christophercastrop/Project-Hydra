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

namespace CaeManager.Application.Inbound.ConsentimientoLectura.Commands.AsignarTrabajadorContratoAcceso;

/// <summary>
/// El Administrador del Tenant TEC asigna uno de sus Trabajadores a un contrato de acceso de un Tenant TCE y a su Centro
/// (<see cref="AsignacionTrabajadorContratoAcceso"/>, CA-22, condición C4). La asignación nace pendiente de confirmar por el
/// Tenant TCE (D3): el Tenant TEC no se la confirma a sí mismo. Con las demás condiciones, el Tenant TCE lee los Documentos
/// de ese Trabajador por ese contrato solo cuando la confirma; mientras está pendiente, el Tenant TEC ya ve sus
/// requerimientos y sube (D5). Devuelve el Id de la asignación.
/// </summary>
/// <param name="CentroId">El Centro que la pantalla mostró para el contrato: tiene que seguir siendo el suyo.</param>
[AreaDelEncargo("AutorizacionesLectura")]
public record AsignarTrabajadorContratoAccesoCommand(Guid ContratoAccesoId, Guid CentroId, Guid TrabajadorId) : ICommand<Guid>;

public class AsignarTrabajadorContratoAccesoCommandValidator : AbstractValidator<AsignarTrabajadorContratoAccesoCommand>
{
    public AsignarTrabajadorContratoAccesoCommandValidator()
    {
        RuleFor(c => c.ContratoAccesoId).NotEmpty();
        RuleFor(c => c.CentroId).NotEmpty();
        RuleFor(c => c.TrabajadorId).NotEmpty();
    }
}

/// <summary>
/// Autoridad en <see cref="AutoridadDecisionTenantTec"/>, antes de leer nada. Después:
/// <list type="bullet">
/// <item>el contrato tiene que estar en <see cref="ILectorContratosVinculadosTec"/> (vinculado con el Tenant TEC del
/// contexto); si no, el mismo error para «no existe» y «no es tuyo»;</item>
/// <item>el Centro tiene que ser el actual del contrato: una asignación a otro Centro nunca daría lectura;</item>
/// <item>el Trabajador, del Tenant TEC activo (comprobado aquí contra <see cref="ITenantActual"/>, además del filtro global y
/// la RLS; lo repite la FK compuesta), no eliminado ni anonimizado.</item>
/// </list>
/// No se limita por estado del contrato: una asignación a un contrato que no da acceso no da lectura (lo decide la base) y
/// queda lista si el contrato se acepta. Sin recorte por cartera: solo el Administrador, cuyo alcance es el Tenant entero.
/// Una asignación vigente pendiente o Confirmada al mismo contrato y Trabajador da YaAsignado; una Rechazada no ocupa el
/// hueco y se puede volver a asignar (otra fila, que nace pendiente). El índice único filtrado (una vigente y no Rechazada
/// por contrato y Trabajador) cierra la carrera entre dos asignaciones.
/// </summary>
public class AsignarTrabajadorContratoAccesoCommandHandler(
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
    : IRequestHandler<AsignarTrabajadorContratoAccesoCommand, Result<Guid>>
{
    public async Task<Result<Guid>> Handle(AsignarTrabajadorContratoAccesoCommand request, CancellationToken cancellationToken)
    {
        var autoridad = await AutoridadDecisionTenantTec.ComprobarAsync(
            autorizacionInbound, sesionPrivilegiada, actorAuditoria, currentUserService, tenantActual, administradorDelTenant, cancellationToken);
        if (autoridad.EsFallido)
            return Result.Fallo<Guid>(autoridad.Error);

        if (tenantActual.TenantId is not { } tenantPropio)
            return Result.Fallo<Guid>(DecisionesTenantTecErrores.ContratoNoEncontrado);

        var contrato = (await contratosVinculados.ContratosVinculadosAsync(cancellationToken))
            .FirstOrDefault(c => c.ContratoAccesoId == request.ContratoAccesoId);
        if (contrato is null || contrato.TenantTceId == tenantPropio)
            return Result.Fallo<Guid>(DecisionesTenantTecErrores.ContratoNoEncontrado);
        if (contrato.CentroId != request.CentroId)
            return Result.Fallo<Guid>(DecisionesTenantTecErrores.CentroNoEsDelContrato);

        var trabajadorValido = await trabajadoresContext.Trabajadores.AnyAsync(
            t => t.Id == request.TrabajadorId && t.TenantId == tenantPropio && !t.EstaEliminado && t.AnonimizadoEnUtc == null,
            cancellationToken);
        if (!trabajadorValido)
            return Result.Fallo<Guid>(AutorizacionLecturaAutoridad.TrabajadorNoEncontrado);

        if (await repositorio.ObtenerAsignacionVigenteAsync(request.ContratoAccesoId, request.TrabajadorId, cancellationToken) is not null)
            return Result.Fallo<Guid>(DecisionesTenantTecErrores.YaAsignado);

        AsignacionTrabajadorContratoAcceso asignacion;
        try
        {
            asignacion = AsignacionTrabajadorContratoAcceso.Asignar(
                contrato.TenantTceId, contrato.ContratoAccesoId, contrato.CentroId, request.TrabajadorId, autoridad.Valor,
                reloj.GetUtcNow().UtcDateTime);
        }
        catch (ArgumentException ex)
        {
            return Result.Fallo<Guid>(DecisionesTenantTecErrores.Invalido(ex.Message));
        }

        repositorio.AgregarAsignacion(asignacion);
        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException excepcion) when (ConsentimientoLecturaErrores.EsCarrera(excepcion))
        {
            // Dos asignaciones a la vez: IX de una vigente por contrato y Trabajador deja pasar una.
            descarteCambios.DescartarCambiosPendientes();
            return Result.Fallo<Guid>(DecisionesTenantTecErrores.YaAsignado);
        }

        return Result.Exito(asignacion.Id);
    }
}
