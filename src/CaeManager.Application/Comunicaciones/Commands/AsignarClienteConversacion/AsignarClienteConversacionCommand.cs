using System.Data.Common;
using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Comunicaciones.Commands.AsignarClienteConversacion;

/// <summary>
/// Resuelve una conversación de la cola de triage (ver § 12.4) asignándole un Cliente empresarial.
///
/// Asignarlo enseña todos los mensajes del hilo a quien lo tiene en su Asignación de Cartera, así que la decisión vale para
/// los que se vieron: <paramref name="VersionVista"/> es la <c>Version</c> del detalle que mostraba la pantalla y, si la
/// conversación cambió después, se rechaza con el conflicto de concurrencia. No es autoridad: el acceso a la conversación y
/// al Cliente empresarial se comprueba igual, y antes: quien ya no tiene acceso al comprobarlo recibe que no se encuentra. Si lo
/// pierde entre esa comprobación y el guardado puede recibir el conflicto, que no lleva datos de la conversación. Quien asigne
/// sin una pantalla delante tiene que decir también sobre qué versión decide: no hay valor que se salte la comparación.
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
    IContactoWhatsAppRepository contactoRepositorio, IAlcanceDatosService alcanceDatos, IUnitOfWork unitOfWork,
    IDescarteCambiosPendientes descarteCambios, ITransaccionDeComando transaccion)
    : IRequestHandler<AsignarClienteConversacionCommand, Result>
{
    /// <summary>El índice único por Tenant y teléfono: un teléfono se resuelve contra un solo Cliente empresarial.</summary>
    public const string IndiceTelefonoUnico = "IX_ContactosWhatsApp_TenantId_Telefono";

    public async Task<Result> Handle(AsignarClienteConversacionCommand request, CancellationToken cancellationToken)
    {
        try
        {
            return await AsignarAsync(request, cancellationToken);
        }
        catch (DbUpdateException excepcion) when (EsTelefonoRegistradoALaVez(excepcion))
        {
            // El contacto se inserta antes de que se compare la versión de la conversación, así que este choque no dice cuál de
            // los dos casos es: otra persona asignó esta misma conversación, u otra con el mismo teléfono. Se deshizo todo; se
            // decide otra vez con el contacto ya guardado: en el primero la versión vista ya no es la de ahora y responde el
            // conflicto (o que no se encuentra, si salió de la cartera de quien asigna), y en el segundo nada de lo que se vio ha
            // cambiado y la asignación sigue.
            descarteCambios.DescartarCambiosPendientes();
        }

        // Decidir otra vez es también autorizar otra vez: el alcance memoizado en el primer intento daría por buena una Asignación de
        // Cartera revocada entre los dos. La transacción empieza cada intento sin esas memorias. El primero no la usa porque no la
        // necesita (un solo guardado, con las memorias recién descartadas por el pipeline) y porque, si falla, vacía el contexto:
        // se perderían los cambios sin guardar del circuito que CargarActualAsync respeta.
        return await transaccion.EjecutarAsync(ct => AsignarAsync(request, ct), cancellationToken);
    }

    // DbException y no PostgresException: Application no depende de Npgsql (FronterasDeCapaTests), que deja el índice en Data.
    private static bool EsTelefonoRegistradoALaVez(DbUpdateException excepcion) =>
        excepcion.InnerException is DbException { SqlState: "23505" } causa && causa.Data["ConstraintName"] is IndiceTelefonoUnico;

    private async Task<Result> AsignarAsync(AsignarClienteConversacionCommand request, CancellationToken cancellationToken)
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
