using System.Resources;
using CaeManager.Application.Common;
using CaeManager.Application.Integraciones;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using FluentValidation;
using MediatR;

namespace CaeManager.Application.Comunicaciones.Commands.AsignarEjecutivoConversacion;

[AreaDelEncargo("Comunicaciones")]
public record AsignarEjecutivoConversacionCommand(Guid ConversacionId, Guid? EjecutivoId) : ICommand;

public class AsignarEjecutivoConversacionCommandValidator : AbstractValidator<AsignarEjecutivoConversacionCommand>
{
    public AsignarEjecutivoConversacionCommandValidator()
    {
        RuleFor(c => c.ConversacionId).NotEmpty().WithMessage("La asignación debe indicar una conversación.");
    }
}

/// <summary>
/// La cuenta debe ser visible en el Tenant activo. En WhatsApp también debe poder atender al Cliente empresarial
/// de la conversación o, si todavía no se ha identificado, la cola de triaje.
/// </summary>
public class AsignarEjecutivoConversacionCommandHandler(
    IConversacionRepository repositorio,
    IAlcanceDatosService alcanceDatos,
    IDirectorioUsuariosService directorioUsuarios,
    ResponsableBuzonElegible elegibilidadResponsable,
    IUnitOfWork unitOfWork)
    : IRequestHandler<AsignarEjecutivoConversacionCommand, Result>
{
    private static readonly ResourceManager Textos = new(
        "CaeManager.Application.Common.Recursos.ErroresAccesoEfectivo", typeof(AsignarEjecutivoConversacionCommandHandler).Assembly);

    public async Task<Result> Handle(AsignarEjecutivoConversacionCommand request, CancellationToken cancellationToken)
    {
        var carga = await alcanceDatos.CargarParaModificarAsync(
            repositorio, request.ConversacionId, PuertaEnvioConversacion.NoEncontrada, cancellationToken);
        if (carga.EsFallido)
            return Result.Fallo(carga.Error);
        var conversacion = carga.Valor;

        if (request.EjecutivoId is { } ejecutivoId)
        {
            if (!await directorioUsuarios.EsVisibleEnTenantActualAsync(ejecutivoId, cancellationToken))
                return Result.Fallo(Error.Crear(
                    "AsignarEjecutivoConversacion.EjecutivoNoValido", "No encontramos a ese usuario en tu organización."));

            if (conversacion.Canal == CanalConversacion.WhatsApp
                && await elegibilidadResponsable.EvaluarParaClienteEmpresarialAsync(
                    ejecutivoId, conversacion.ClienteId, cancellationToken) is not null)
                return Result.Fallo(Error.Crear(
                    "AsignarEjecutivoConversacion.NoPuedeAtender", Textos.GetString("NoPuedeAtenderConversacion")!));
        }

        conversacion.Asignar(request.EjecutivoId);
        await unitOfWork.SaveChangesAsync(cancellationToken);

        return Result.Exito();
    }
}
