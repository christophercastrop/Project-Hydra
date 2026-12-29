using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Trabajadores;
using FluentValidation;
using MediatR;

namespace CaeManager.Application.Inbound.TrabajadoresContratistas.Commands;

/// <summary>
/// La Gestora CAE del Tenant TCE corrige un Trabajador del Tenant TEC con el que tiene relación por
/// <paramref name="ContratoAccesoId"/>: asignado y Confirmado, por confirmar, o dado de alta por ella y aún sin asignar (Chris,
/// 2026-12-24, R2 y R3). Puede asignarlo a más contratos en el mismo guardado (R1). El documento se corrige siempre, también
/// de NIE a DNI: es la misma ficha (R5).
/// </summary>
/// <param name="ContratoAccesoId">El contrato que da la relación, no un destino.</param>
/// <param name="Version">La que tenía la ficha al abrirla.</param>
[AreaDelEncargo("ContratosAcceso")]
public sealed record CorregirTrabajadorContratistaCommand(
    Guid ContratoAccesoId, Guid TrabajadorId, Guid Version, string Nombre, string Apellidos, string Dni, string? Puesto,
    IReadOnlyList<Guid> ContratosDestino)
    : ICommand<ResultadoEscrituraTrabajadorContratista>, IComandoInbound;

public sealed class CorregirTrabajadorContratistaCommandValidator : AbstractValidator<CorregirTrabajadorContratistaCommand>
{
    public CorregirTrabajadorContratistaCommandValidator()
    {
        RuleFor(c => c.ContratoAccesoId).NotEmpty();
        RuleFor(c => c.TrabajadorId).NotEmpty();
        RuleFor(c => c.Nombre).NombreDeTrabajadorContratista();
        RuleFor(c => c.Apellidos).ApellidosDeTrabajadorContratista();
        RuleFor(c => c.Dni).DocumentoDeTrabajadorContratista();
        RuleFor(c => c.Puesto).MaximumLength(Trabajador.LongitudMaximaPuesto);
        RuleFor(c => c.ContratosDestino).DestinosDeTrabajadorContratista();
    }
}

public sealed class CorregirTrabajadorContratistaCommandHandler(
    IAutorizacionInbound autorizacionInbound,
    IAlcanceDatosService alcanceDatos,
    ISesionPrivilegiadaActual sesionPrivilegiada,
    IActorAuditoria actorAuditoria,
    IContratosAccesoQueryContext contratosContext,
    IEscritorTrabajadoresContratistas escritor,
    ITransaccionDeComando transaccion,
    IInvalidadorAlcance invalidadorAlcance,
    DisponibilidadEscrituraTrabajadoresContratistas? disponibilidad = null)
    : AutoridadEscrituraTrabajadorContratista(
        autorizacionInbound, alcanceDatos, sesionPrivilegiada, actorAuditoria, contratosContext, escritor, transaccion,
        invalidadorAlcance, disponibilidad),
      IRequestHandler<CorregirTrabajadorContratistaCommand, Result<ResultadoEscrituraTrabajadorContratista>>
{
    public Task<Result<ResultadoEscrituraTrabajadorContratista>> Handle(
        CorregirTrabajadorContratistaCommand request, CancellationToken cancellationToken) =>
        EscribirAsync(request.TrabajadorId, request.ContratoAccesoId, request.ContratosDestino, esAlta: false,
            (destinos, via, ct) => Escritor.CorregirAsync(
                request.ContratoAccesoId, request.TrabajadorId, request.Version,
                DatosDeTrabajadorContratista.Normalizar(request.Nombre, request.Apellidos, request.Dni, request.Puesto),
                destinos, via, ct),
            cancellationToken);
}