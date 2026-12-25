using CaeManager.Application.Common;
using CaeManager.Application.Tenants;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Soporte;
using CaeManager.Domain.Tenants;
using FluentValidation;
using MediatR;

namespace CaeManager.Application.Tenants.Commands.CerrarAccesoSoporte;

/// <summary>
/// Cierra la ventana antes de que caduque sola — lo normal al terminar de
/// atender la incidencia. El acceso se corta en la siguiente petición del
/// operador, no en la siguiente sesión (ver
/// <c>RevalidacionClienteActivoMiddleware</c>). Retira todas las filas vivas de
/// la delegación, no solo la de quien cierra. Es idempotente: cerrar un acceso ya
/// cerrado responde con éxito y no registra otra revocación.
/// </summary>
[AreaDelEncargo("Tenants")]
public record CerrarAccesoSoporteCommand(Guid DelegacionTenantId) : ICommand;

public class CerrarAccesoSoporteCommandValidator : AbstractValidator<CerrarAccesoSoporteCommand>
{
    public CerrarAccesoSoporteCommandValidator()
    {
        RuleFor(c => c.DelegacionTenantId).NotEmpty();
    }
}

public class CerrarAccesoSoporteCommandHandler(
    IDelegacionTenantRepository repositorio,
    IAsignacionOperadorDelegadoRepository asignacionRepositorio,
    ITenantsQueryContext dbContext,
    IRegistroActividadSoporteRepository registroRepositorio,
    ICurrentUserService currentUserService,
    IUnitOfWork unitOfWork,
    ITransaccionDeComando transaccion)
    : IRequestHandler<CerrarAccesoSoporteCommand, Result>
{
    private static readonly Error NoEncontrada =
        Error.Crear("DelegacionTenant.NoEncontrada", "No encontramos esa delegación de soporte.");

    // Interno: deshace una transacción en la que no hay nada que escribir. Handle lo devuelve como éxito.
    private static readonly Error YaCerrado =
        Error.Crear("Soporte.YaCerrado", "El acceso de soporte ya estaba cerrado.");

    public async Task<Result> Handle(CerrarAccesoSoporteCommand request, CancellationToken cancellationToken)
    {
        var delegacion = await repositorio.ObtenerPorIdAsync(request.DelegacionTenantId, cancellationToken);
        if (delegacion is null || delegacion.Proposito is not PropositoDelegacion.Soporte)
            return Result.Fallo(NoEncontrada);

        // Mismo criterio de autorización que abrir — ver AutorizacionAccesoSoporte.
        var tenantOrigenId = await currentUserService.ObtenerTenantOrigenIdAsync();
        var esPlataforma = await AutorizacionAccesoSoporte.EsTenantOrigenPlataformaAsync(tenantOrigenId, dbContext, cancellationToken);

        if (!esPlataforma || delegacion.TenantConsultoraId != tenantOrigenId!.Value)
            return Result.Fallo(NoEncontrada);

        var usuarioId = await currentUserService.ObtenerUsuarioActualIdAsync();
        if (usuarioId is null)
            return Result.Fallo(Error.Crear("Soporte.SinUsuario", "No pudimos identificarte. Vuelve a iniciar sesión."));

        // Ámbito del Tenant visitado, abierto antes de la transacción — ver
        // AbrirAccesoSoporteCommandHandler.
        using (AmbitoTenantExplicito.Establecer(delegacion.TenantClienteId))
        {
            try
            {
                var resultado = await transaccion.EjecutarConRecuperacionAsync(
                    ct => CerrarAsync(request.DelegacionTenantId, usuarioId.Value, ct), cancellationToken);
                return resultado.EsFallido && resultado.Error == YaCerrado ? Result.Exito() : resultado;
            }
            catch (ConfirmacionDeComandoInciertaException)
            {
                return Result.Fallo(AutorizacionAccesoSoporte.ConfirmacionIncierta);
            }
        }
    }

    /// <summary>
    /// Bloquea la delegación antes de leer las filas que retira: así se ordena con una apertura simultánea y
    /// retira también la fila que esta acabe de confirmar. De dos cierres a la vez, el segundo encuentra el acceso
    /// ya cerrado y no registra nada. Si no hay nada que escribir devuelve <see cref="YaCerrado"/> en vez de
    /// confirmar una transacción vacía, que no dejaría auditoría con la que reconocerla si se perdiera la respuesta.
    /// </summary>
    private async Task<Result> CerrarAsync(Guid delegacionId, Guid usuarioId, CancellationToken cancellationToken)
    {
        if (!await repositorio.BloquearYReleerAsync(delegacionId, cancellationToken))
            return Result.Fallo(NoEncontrada);
        var delegacion = await repositorio.ObtenerPorIdAsync(delegacionId, cancellationToken);
        if (delegacion is null)
            return Result.Fallo(NoEncontrada);

        var estabaAbierto = delegacion.Activa;
        var filasVivas = await asignacionRepositorio.ObtenerVivasDelAccesoAsync(delegacion.Id, cancellationToken);
        if (!estabaAbierto && filasVivas.Count == 0)
            return Result.Fallo(YaCerrado);

        delegacion.Desactivar();

        // Desactivar la delegación ya corta el acceso. Se retiran también sus
        // filas vivas, sean de quien sean: la ventana siguiente empieza sin
        // ninguna y quien la abra crea la suya.
        foreach (var fila in filasVivas)
            asignacionRepositorio.Eliminar(fila);

        // La revocación se registra una vez: retirar filas de un acceso ya cerrado no corta ningún acceso.
        if (estabaAbierto)
            registroRepositorio.Agregar(RegistroActividadSoporte.PorViaHeredada(
                usuarioId, delegacion.Id, TipoActividadSoporte.AccesoRevocado, "Cerrado manualmente."));

        await unitOfWork.SaveChangesAsync(cancellationToken);

        return Result.Exito();
    }
}
