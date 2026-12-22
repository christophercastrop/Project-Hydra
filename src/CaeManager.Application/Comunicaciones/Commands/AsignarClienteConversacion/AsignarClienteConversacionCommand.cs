using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using FluentValidation;
using MediatR;

namespace CaeManager.Application.Comunicaciones.Commands.AsignarClienteConversacion;

/// <summary>Resuelve una conversación de la cola de triage (ver § 12.4) asignándole un Cliente real.</summary>
[AreaDelEncargo("Comunicaciones")]
public record AsignarClienteConversacionCommand(Guid ConversacionId, Guid ClienteId) : ICommand;

public class AsignarClienteConversacionCommandValidator : AbstractValidator<AsignarClienteConversacionCommand>
{
    public AsignarClienteConversacionCommandValidator()
    {
        RuleFor(c => c.ConversacionId).NotEmpty().WithMessage("La asignación debe indicar una conversación.");
        RuleFor(c => c.ClienteId).NotEmpty().WithMessage("Debes elegir un Cliente.");
    }
}

public class AsignarClienteConversacionCommandHandler(
    IConversacionRepository conversacionRepositorio, IEmpresaRepository empresaRepositorio,
    IContactoWhatsAppRepository contactoRepositorio, IAlcanceDatosService alcanceDatos, IUnitOfWork unitOfWork)
    : IRequestHandler<AsignarClienteConversacionCommand, Result>
{
    public async Task<Result> Handle(AsignarClienteConversacionCommand request, CancellationToken cancellationToken)
    {
        var cliente = await empresaRepositorio.ObtenerPorIdAsync(request.ClienteId, cancellationToken);
        // Mismo mensaje que "no existe" a propósito (ver
        // AlcanceDatosServiceExtensions): no se confirma la existencia de un
        // cliente fuera de la cartera de quien pregunta.
        if (cliente is null || !await alcanceDatos.ClienteVisibleAsync(cliente.Id, cancellationToken))
            return Result.Fallo(Error.Crear("Cliente.NoEncontrado", "No encontramos este Cliente."));

        var carga = await alcanceDatos.CargarParaModificarAsync(
            conversacionRepositorio, request.ConversacionId, PuertaEnvioConversacion.NoEncontrada, cancellationToken);
        if (carga.EsFallido)
            return Result.Fallo(carga.Error);
        var conversacion = carga.Valor;

        conversacion.AsignarCliente(cliente.Id);

        // Autoalimenta el catálogo teléfono→Cliente (leg 1 del enrutamiento
        // híbrido de WhatsApp): la siguiente conversación de este teléfono ya
        // se enrutará directamente al gestor de cartera, sin triage. El contacto
        // está en otra tabla, así que hay que pedir que se compare la versión del hilo.
        if (conversacion.Canal == CanalConversacion.WhatsApp && conversacion.TelefonoContacto is { } telefono)
        {
            var contacto = await contactoRepositorio.ObtenerPorTelefonoAsync(telefono, cancellationToken);
            if (contacto is null)
            {
                contactoRepositorio.Agregar(new ContactoWhatsApp(telefono, cliente.Id));
                conversacionRepositorio.ExigirMismaVersionAlGuardar(conversacion);
            }
            else if (contacto.ClienteId != cliente.Id)
            {
                contacto.ReasignarCliente(cliente.Id);
                conversacionRepositorio.ExigirMismaVersionAlGuardar(conversacion);
            }
        }

        await unitOfWork.SaveChangesAsync(cancellationToken);

        return Result.Exito();
    }
}
