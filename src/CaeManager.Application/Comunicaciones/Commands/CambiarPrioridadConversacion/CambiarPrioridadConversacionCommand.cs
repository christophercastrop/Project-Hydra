using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.Logging;

namespace CaeManager.Application.Comunicaciones.Commands.CambiarPrioridadConversacion;

[AreaDelEncargo("Comunicaciones")]
public record CambiarPrioridadConversacionCommand(Guid ConversacionId, PrioridadConversacion Prioridad) : ICommand;

public class CambiarPrioridadConversacionCommandValidator : AbstractValidator<CambiarPrioridadConversacionCommand>
{
    public CambiarPrioridadConversacionCommandValidator()
    {
        RuleFor(c => c.ConversacionId).NotEmpty();
        RuleFor(c => c.Prioridad).IsInEnum();
    }
}

public class CambiarPrioridadConversacionCommandHandler(IConversacionRepository repositorio,
    IAlcanceDatosService alcanceDatos, IContextoOperativoConversacionService contexto, IUnitOfWork unitOfWork,
    IDescarteCambiosPendientes descarteCambios, ILogger<CambiarPrioridadConversacionCommandHandler> logger)
    : IRequestHandler<CambiarPrioridadConversacionCommand, Result>
{
    public async Task<Result> Handle(CambiarPrioridadConversacionCommand request, CancellationToken cancellationToken)
    {
        // Con otra versión cargada no se sigue: el Operador CAE al que se avisa sale de las anclas de esta conversación.
        var carga = await alcanceDatos.CargarParaModificarAsync(
            repositorio, request.ConversacionId, PuertaEnvioConversacion.NoEncontrada, cancellationToken);
        if (carga.EsFallido)
            return Result.Fallo(carga.Error);
        var conversacion = carga.Valor;

        var operacion = request.Prioridad == PrioridadConversacion.Critica
            ? await contexto.ResolverAsync(conversacion.TenantId, conversacion.ClienteId, conversacion.EmpresaId, cancellationToken)
            : null;

        // Marcar Crítica nunca depende de resolver el Operador CAE: sin él, el aviso queda pendiente
        // (AvisoCriticaPendienteId) y el proceso de fondo lo reintenta.
        conversacion.CambiarPrioridad(request.Prioridad);
        await unitOfWork.SaveChangesAsync(cancellationToken);
        if (operacion is not null && conversacion.AvisoCriticaPendienteId is { } eventoId)
        {
            try
            {
                await contexto.AvisarCriticaAsync(operacion, eventoId, cancellationToken);
                conversacion.ConfirmarAvisoCritica(eventoId);
                await unitOfWork.SaveChangesAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // La prioridad ya está guardada. El proceso de fondo reintenta el evento pendiente sin duplicar avisos. Lo que
                // no se guardó se descarta: es de este Command, porque al cargar no había nada pendiente, y dejarlo
                // impediría cualquier otro cambio del circuito.
                descarteCambios.DescartarCambiosPendientes();
                logger.LogWarning(
                    "El aviso de prioridad Crítica {EventoId} queda pendiente de reintento. {Diagnostico}",
                    eventoId, DiagnosticoExcepcion.Describir(ex));
            }
        }
        return Result.Exito();
    }
}
