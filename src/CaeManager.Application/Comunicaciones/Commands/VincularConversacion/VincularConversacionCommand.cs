using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using FluentValidation;
using MediatR;

namespace CaeManager.Application.Comunicaciones.Commands.VincularConversacion;

/// <summary>
/// Confirma una propuesta del Conversation Matching Engine
/// (Project-Hydra-Negocio/tecnico/docs/COMUNICACIONES.md § 13.2): fusiona los mensajes de la conversación
/// WhatsApp <paramref name="ConversacionOrigenId"/> dentro de
/// <paramref name="ConversacionDestinoId"/> — nace un hilo mixto de verdad
/// (§ 13.1). Nunca lo dispara nada automático: el gestor confirma siempre,
/// desde la propuesta que le enseña ObtenerConversacionPorIdQuery.
///
/// Como en el resto de Commands que modifican una conversación, el acceso a las
/// dos se decide con lo guardado y ninguna puede ser una copia antigua del
/// circuito (<c>AlcanceDeMensajesDeConversacion.CargarParaModificarAsync</c>). El
/// Command no lleva la <c>Version</c> que se vio en pantalla. Entre esa
/// comprobación y el guardado, el token frena cualquier cambio ajeno en una de las
/// dos: su versión se compara aunque su fila no cambie. Sin otro cambio en la fila no
/// se renueva, para no impedir que se registre una respuesta que el proveedor ya
/// aceptó desde cualquiera de las dos.
///
/// Repetir la vinculación, con doble clic o desde otro circuito que aún tenga cargado
/// el origen con sus mensajes, no escribe nada: el origen se relee y ya no los tiene.
/// Límite: si el origen ya estaba Cerrado y dos vinculaciones a destinos distintos se
/// guardan a la vez, sus mensajes quedan en la última, sin perderse.
/// </summary>
[AreaDelEncargo("Comunicaciones")]
public record VincularConversacionCommand(Guid ConversacionOrigenId, Guid ConversacionDestinoId) : ICommand;

public class VincularConversacionCommandValidator : AbstractValidator<VincularConversacionCommand>
{
    public VincularConversacionCommandValidator()
    {
        RuleFor(c => c.ConversacionOrigenId).NotEmpty().WithMessage("Falta la conversación de origen.");
        RuleFor(c => c.ConversacionDestinoId).NotEmpty().WithMessage("Falta la conversación de destino.");
        RuleFor(c => c)
            .Must(c => c.ConversacionOrigenId != c.ConversacionDestinoId)
            .WithMessage("Una conversación no puede vincularse consigo misma.");
    }
}

public class VincularConversacionCommandHandler(
    IConversacionRepository repositorio, IEventoConversacionRepository eventoRepositorio,
    IAlcanceDatosService alcanceDatos, IUnitOfWork unitOfWork)
    : IRequestHandler<VincularConversacionCommand, Result>
{
    public async Task<Result> Handle(VincularConversacionCommand request, CancellationToken cancellationToken)
    {
        var cargaOrigen = await alcanceDatos.CargarParaModificarAsync(
            repositorio, request.ConversacionOrigenId,
            Error.Crear("Conversacion.NoEncontrada", "No encontramos la conversación de origen."), cancellationToken);
        if (cargaOrigen.EsFallido)
            return Result.Fallo(cargaOrigen.Error);

        // Vincular mensajes antiguos no renueva la versión de ninguna de las dos: la copia del circuito puede ser de esta
        // versión y no tener los que otra persona le vinculó, o seguir teniendo los que ya se llevó a otro hilo.
        var origen = await repositorio.ObtenerActualPorIdAsync(request.ConversacionOrigenId, cancellationToken);
        if (origen is null || origen.Version != cargaOrigen.Valor.Version)
            return Result.Fallo(ConcurrenciaOptimista.Conflicto("esta conversación"));
        if (origen.Mensajes.Count == 0
            && await repositorio.ObtenerAnclaGuardadaAsync(origen.Id, cancellationToken) is { Absorbida: true })
            return Result.Fallo(Error.Crear(
                "Conversacion.OrigenYaVinculado", "Esta conversación ya se vinculó a otra y sus mensajes están allí."));

        // Solo WhatsApp origina esta vinculación en la práctica (§ 13.2): un
        // hilo de correo ya llega asociado a su Cliente desde el enrutamiento
        // normal (§ 4.1) — no necesita "encontrar" otro hilo.
        if (origen.Canal != CanalConversacion.WhatsApp)
            return Result.Fallo(Error.Crear("Conversacion.CanalInvalido", "Solo una conversación de WhatsApp puede vincularse a otra."));

        if (origen.ClienteId is not { } clienteEmpresarialId)
            return Result.Fallo(Error.Crear("Conversacion.SinCliente", "La conversación de origen todavía no tiene un Cliente asignado."));

        // Mismo Cliente exigido en el servidor, no solo confiado del motor de
        // coincidencia: el candidato que propuso la UI pudo quedar desfasado
        // entre la lectura y la confirmación. Y alcance propio del destino
        // (auditoría módulo 6): compartir Cliente no basta si el destino
        // cuelga de un buzón personal de otro gestor.
        // Va antes que la carga: su conflicto o sus cambios sin guardar dirían que ese destino existe.
        var destinoNoEncontrado = Error.Crear("Conversacion.DestinoNoEncontrado", "No encontramos la conversación de destino.");
        var destinoGuardado = await alcanceDatos.ObtenerAnclaVisibleAsync(repositorio, request.ConversacionDestinoId, cancellationToken);
        if (destinoGuardado?.ClienteEmpresarialId != clienteEmpresarialId)
            return Result.Fallo(destinoNoEncontrado);

        var cargaDestino = await alcanceDatos.CargarParaModificarAsync(
            repositorio, request.ConversacionDestinoId, destinoNoEncontrado, cancellationToken);
        if (cargaDestino.EsFallido)
            return Result.Fallo(cargaDestino.Error);
        var destino = cargaDestino.Valor;
        if (destino.ClienteId != clienteEmpresarialId)
            return Result.Fallo(destinoNoEncontrado);

        if (!TransicionesEstadoConversacion.EsVivo(destino.Estado))
            return Result.Fallo(Error.Crear("Conversacion.DestinoNoDisponible", "La conversación de destino ya no está abierta."));

        // El origen puede estar ya Cerrada (el motor solo propone destinos vivos, pero el origen lo elige quien llama):
        // cerrarla otra vez no es una transición, así que solo se cierra si hace falta.
        if (origen.Estado != EstadoConversacion.Cerrada)
        {
            var cierre = origen.CambiarEstado(EstadoConversacion.Cerrada);
            if (cierre.EsFallido)
                return cierre;
        }

        destino.AbsorberMensajesDe(origen);
        repositorio.ExigirMismaVersionAlGuardar(origen);
        repositorio.ExigirMismaVersionAlGuardar(destino);

        eventoRepositorio.Agregar(new EventoConversacion(destino.Id, TipoEventoConversacion.ConversacionVinculada, origen.Id, DateTime.UtcNow));

        await unitOfWork.SaveChangesAsync(cancellationToken);

        return Result.Exito();
    }
}
