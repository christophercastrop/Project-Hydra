using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Configuracion;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Telemetria;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Telemetria.Commands.RegistrarTramoGestion;

/// <summary>
/// Cierra un tramo de medición y lo persiste. Lo invoca el medidor de la
/// Bandeja, nunca el usuario directamente.
///
/// Devuelve <see cref="Result.Exito()"/> sin escribir nada si la medición está
/// apagada para el tenant: el llamante no tiene que saber si el toggle está
/// puesto, y así apagarla en caliente deja de registrar sin romper ninguna
/// pantalla abierta.
/// </summary>
[AreaDelEncargo("Telemetria")]
public record RegistrarTramoGestionCommand(
    Guid ConversacionId,
    DateTime InicioUtc,
    DateTime FinUtc,
    int SegundosActivos,
    MotivoCierreSesionGestion Motivo) : ICommand;

public class RegistrarTramoGestionCommandValidator : AbstractValidator<RegistrarTramoGestionCommand>
{
    public RegistrarTramoGestionCommandValidator()
    {
        RuleFor(c => c.ConversacionId).NotEmpty();
        RuleFor(c => c.SegundosActivos).GreaterThanOrEqualTo(0);
        RuleFor(c => c.FinUtc).GreaterThanOrEqualTo(c => c.InicioUtc);
    }
}

public class RegistrarTramoGestionCommandHandler(
    IRegistroTiempoGestionRepository repositorio,
    IConversacionRepository conversaciones,
    IConfiguracionQueryContext configuracionContext,
    IAlcanceDatosService alcanceDatos,
    ICurrentUserService currentUserService,
    IUnitOfWork unitOfWork,
    IDescarteCambiosPendientes descarteCambios)
    : IRequestHandler<RegistrarTramoGestionCommand, Result>
{
    /// <summary>
    /// Tope duro por tramo. El medidor solo escucha visibilidad y foco de ventana —
    /// no ratón ni teclado, a propósito —, así que una pestaña enfocada y abandonada
    /// acumularía indefinidamente. Media hora es más de lo que dura cualquier gestión
    /// real de un hilo y deja la métrica inflable solo dentro de ese margen.
    /// </summary>
    public const int SegundosMaximosPorTramo = 30 * 60;

    public async Task<Result> Handle(RegistrarTramoGestionCommand request, CancellationToken cancellationToken)
    {
        var parametros = await configuracionContext.ParametrosSistema.SingleAsync(cancellationToken);
        if (!parametros.MedicionTiempoActiva) return Result.Exito();

        var usuarioId = await currentUserService.ObtenerUsuarioActualIdAsync();
        if (usuarioId is null)
            return Result.Fallo(Error.Crear("TiempoGestion.SinUsuario", "No pudimos identificar de quién es este tramo."));

        // Otro correo en el hilo, o una reasignación, no pueden perder el tramo: con un choque de versión se repite una vez
        // desde el principio, así que el acceso y el Cliente empresarial se vuelven a decidir con lo guardado. El choque salta al
        // guardar o, si el cambio cae entre las dos lecturas de la carga, llega como resultado. El descarte solo suelta lo de
        // este Command, porque con otros cambios sin guardar no se habría llegado al guardado.
        try
        {
            var resultado = await RegistrarAsync(request, usuarioId.Value, cancellationToken);
            if (resultado.EsExitoso || resultado.Error.Codigo != ConcurrenciaOptimista.CodigoConflicto)
                return resultado;
        }
        catch (DbUpdateConcurrencyException)
        {
            // Se repite abajo, igual que el choque que llega como resultado.
        }

        return await RegistrarAsync(request, usuarioId.Value, cancellationToken);
    }

    private async Task<Result> RegistrarAsync(RegistrarTramoGestionCommand request, Guid usuarioId, CancellationToken cancellationToken)
    {
        // Verificación de Id ajeno: el filtro de tenant ya descarta una conversación de
        // otro tenant, pero no basta — un hilo de un buzón personal ajeno también tiene
        // ClienteId null (mismo hallazgo que PR #190, AlcanceDeConversacionesYBuzonesTests
        // lo mecaniza). El alcance cubre las dos cosas: cartera del Cliente empresarial
        // Y, si el hilo está atado a un buzón personal, que sea el propio dueño.
        // Se decide con lo guardado, y al guardar se compara la versión: el tramo lleva el
        // Cliente empresarial del hilo, y reasignado entre medias quedaría anotado al anterior.
        var clienteEmpresarial = await alcanceDatos.ClienteEmpresarialComparandoVersionAsync(
            conversaciones, request.ConversacionId,
            Error.Crear("TiempoGestion.ConversacionNoEncontrada", "No encontramos esta conversación."), cancellationToken);
        if (clienteEmpresarial.EsFallido)
            return Result.Fallo(clienteEmpresarial.Error);

        var segundos = Math.Min(request.SegundosActivos, SegundosMaximosPorTramo);

        // Un tramo de cero segundos no aporta nada y ensucia las medias: abrir un hilo
        // y cerrarlo al instante no es tiempo de gestión. Tampoco puede quedar pedida la
        // comparación de versión: la haría el siguiente guardado del circuito.
        if (segundos == 0)
        {
            descarteCambios.DescartarCambiosPendientes();
            return Result.Exito();
        }

        try
        {
            repositorio.Agregar(new RegistroTiempoGestion(
                request.ConversacionId, usuarioId, clienteEmpresarial.Valor,
                request.InicioUtc, request.FinUtc, segundos, request.Motivo));
        }
        catch (ArgumentException ex)
        {
            descarteCambios.DescartarCambiosPendientes();
            return Result.Fallo(Error.Crear("TiempoGestion.Invalido", ex.Message));
        }

        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            descarteCambios.DescartarCambiosPendientes();
            throw;
        }
        return Result.Exito();
    }
}
