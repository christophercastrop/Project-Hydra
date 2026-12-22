using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using FluentValidation;
using MediatR;

namespace CaeManager.Application.Comunicaciones.Commands.AsignarClienteConversacion;

/// <summary>
/// Resuelve una conversación de la cola de triage (ver § 12.4) asignándole un Cliente empresarial.
///
/// Asignarlo enseña todos los mensajes del hilo a quien lo tiene en su Asignación de Cartera, así que la decisión vale para
/// los que se vieron: <paramref name="VersionVista"/> es la <c>Version</c> del detalle que mostraba la pantalla y, si la
/// conversación cambió después, se rechaza con el conflicto de concurrencia. No es autoridad: el acceso a la conversación y
/// al Cliente empresarial se comprueba igual, y antes. Quien asigne sin una pantalla delante tiene que decir también sobre
/// qué versión decide: no hay valor que se salte la comparación.
/// </summary>
[AreaDelEncargo("Comunicaciones")]
public record AsignarClienteConversacionCommand(Guid ConversacionId, Guid ClienteId, Guid VersionVista) : ICommand;

public class AsignarClienteConversacionCommandValidator : AbstractValidator<AsignarClienteConversacionCommand>
{
    public AsignarClienteConversacionCommandValidator()
    {
        RuleFor(c => c.ConversacionId).NotEmpty().WithMessage("La asignación debe indicar una conversación.");
        RuleFor(c => c.ClienteId).NotEmpty().WithMessage("Debes elegir un Cliente.");
        RuleFor(c => c.VersionVista).NotEmpty().WithMessage("Falta la versión de la conversación que se asigna.");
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

        var carga = await alcanceDatos.CargarActualAsync(
            conversacionRepositorio, request.ConversacionId, PuertaEnvioConversacion.NoEncontrada, cancellationToken);
        if (carga.EsFallido)
            return Result.Fallo(carga.Error);
        var conversacion = carga.Valor;

        // Se compara lo guardado con lo que se veía, no con la copia del circuito: la carga la relee, porque una copia antigua no
        // dice nada de lo que mostraba la pantalla y rechazaría una decisión tomada sobre la versión de ahora. Entre esta
        // comparación y el guardado responde el token. Sin ConcurrenciaOptimista.Verificar, que da por buena una versión vacía.
        if (conversacion.Version != request.VersionVista)
            return Result.Fallo(ConcurrenciaOptimista.Conflicto("esta conversación"));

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
