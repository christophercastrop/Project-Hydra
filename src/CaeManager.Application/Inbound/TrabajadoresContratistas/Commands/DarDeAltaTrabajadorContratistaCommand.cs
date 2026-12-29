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
/// La Gestora CAE del Tenant TCE da de alta un Trabajador en el Tenant TEC de uno de sus contratos de acceso y, si elige
/// contratos, lo deja asignado y confirmado en ellos (Chris, 2026-12-24, R1). Todo o nada.
/// </summary>
/// <param name="ContratoAccesoId">Un contrato con la Empresa contratista. Si hay destinos y no es uno, cuenta el primero de ellos.</param>
/// <param name="ContratosDestino">Los contratos a los que asignarlo; vacío, sin asignar a ningún Centro.</param>
[AreaDelEncargo("ContratosAcceso")]
public sealed record DarDeAltaTrabajadorContratistaCommand(
    Guid ContratoAccesoId, string Nombre, string Apellidos, string Dni, string? Puesto, TipoContratacion TipoContratacion,
    IReadOnlyList<Guid> ContratosDestino)
    : ICommand<ResultadoEscrituraTrabajadorContratista>, IComandoInbound;

public sealed class DarDeAltaTrabajadorContratistaCommandValidator : AbstractValidator<DarDeAltaTrabajadorContratistaCommand>
{
    public DarDeAltaTrabajadorContratistaCommandValidator()
    {
        RuleFor(c => c.ContratoAccesoId).NotEmpty();
        RuleFor(c => c.Nombre).NombreDeTrabajadorContratista();
        RuleFor(c => c.Apellidos).ApellidosDeTrabajadorContratista();
        RuleFor(c => c.Dni).DocumentoDeTrabajadorContratista();
        RuleFor(c => c.Puesto).MaximumLength(Trabajador.LongitudMaximaPuesto);
        RuleFor(c => c.TipoContratacion).IsInEnum().WithMessage("Elige cuenta ajena, autónomo o voluntario.");
        RuleFor(c => c.ContratosDestino).DestinosDeTrabajadorContratista();
    }
}

public sealed class DarDeAltaTrabajadorContratistaCommandHandler(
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
      IRequestHandler<DarDeAltaTrabajadorContratistaCommand, Result<ResultadoEscrituraTrabajadorContratista>>
{
    public Task<Result<ResultadoEscrituraTrabajadorContratista>> Handle(
        DarDeAltaTrabajadorContratistaCommand request, CancellationToken cancellationToken)
    {
        // El Id nace aquí y no se acepta de quien llama; es el mismo en todos los reintentos de la transacción.
        var trabajadorId = IdentificadorEntidad.Nuevo();
        var destinosPedidos = request.ContratosDestino;
        // Aún no se ha comprobado la capacidad: una petición sin rellenar tiene que llegar a la denegación, no fallar aquí.
        var contrato = destinosPedidos is not { Count: > 0 } || destinosPedidos.Contains(request.ContratoAccesoId)
            ? request.ContratoAccesoId
            : destinosPedidos[0];
        return EscribirAsync(trabajadorId, contrato, destinosPedidos, esAlta: true,
            (destinos, via, ct) => Escritor.DarDeAltaAsync(
                contrato, trabajadorId,
                DatosDeTrabajadorContratista.Normalizar(request.Nombre, request.Apellidos, request.Dni, request.Puesto),
                request.TipoContratacion, destinos, via, ct),
            cancellationToken);
    }
}