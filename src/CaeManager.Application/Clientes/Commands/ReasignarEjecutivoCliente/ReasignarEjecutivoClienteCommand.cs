using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Clientes.Commands.ReasignarEjecutivoCliente;

/// <summary>
/// Reasigna el Gestor CAE de referencia de un Cliente empresarial
/// (<c>Empresa.EjecutivoUsuarioId</c>) —solo para roles por encima de Gestor CAE
/// (ver Roles.cs)—. <b>Es una referencia, no una cartera</b> (D-7, 2026-10-02): no abre
/// ni cierra ninguna Asignación de Cartera ni cambia lo que nadie alcanza; la cartera de un
/// Gestor CAE es siempre el Tenant entero. Dispara los dos
/// avisos pedidos por el usuario: cambio de referencia a los Gestores
/// afectados, y — si el Cliente tiene algún TipoDocumento con lectura IA
/// desactivada — un aviso aparte al nuevo Gestor con enlace a la pantalla
/// de configuración, porque la configuración de IA se conserva tal cual al
/// reasignar (ver ConfiguracionIaDocumentoCliente).
///
/// <b>CoordinadorCae queda acotado a su ámbito de supervisión</b> (decisión de
/// dominio D-001, 2026-08-24): solo puede reasignar Clientes de la cartera
/// derivada de los Gestores que le reportan — la misma jerarquía que ya
/// acotaba su lectura (<see cref="IAlcanceDatosService"/>), que hasta esta
/// decisión no se comprobaba aquí. Administrador y DireccionCae conservan
/// alcance total, coherente con su rol.
///
/// <b>El destino se valida al escribir</b> (revisión Codex de la PR #931):
/// tiene que ser un Gestor CAE activo alcanzable desde el
/// Tenant activo. Para un Coordinador CAE, primero se comprueba si el destino le reporta.
/// Una cuenta fuera de su equipo y una inexistente devuelven el mismo error
/// (<see cref="ReglaDestinoCarteraCliente"/>).
/// <see cref="ReasignadorCarteraCliente"/> aplica la regla al cambiar la referencia por
/// otro Gestor CAE. Quitar la referencia (destino <c>null</c>) no requiere validar una cuenta.
/// </summary>
[AreaDelEncargo("Clientes")]
public record ReasignarEjecutivoClienteCommand(Guid ClienteId, Guid? NuevoEjecutivoUsuarioId) : ICommand;

public class ReasignarEjecutivoClienteCommandHandler(
    ReasignadorCarteraCliente reasignador,
    IUnitOfWork unitOfWork,
    ICurrentUserService currentUserService,
    IDescarteCambiosPendientes descarteCambios,
    ITransaccionDeComando transaccion)
    : IRequestHandler<ReasignarEjecutivoClienteCommand, Result>
{
    // Application no puede referenciar Infrastructure.Identity.Roles — mismo motivo que en AutorizacionEscrituraBehavior.
    private static readonly string[] RolesPermitidos = ["Administrador", "DireccionCae", "CoordinadorCae"];

    public async Task<Result> Handle(ReasignarEjecutivoClienteCommand request, CancellationToken cancellationToken)
    {
        var rol = await currentUserService.ObtenerRolEfectivoAsync();
        if (rol is null || !RolesPermitidos.Contains(rol))
            return Result.Fallo(Error.Crear("Cliente.SinPermisoReasignar", "Tu rol no puede cambiar el Gestor CAE de referencia de un Cliente."));

        try
        {
            // En transacción para que el candado compartido de cartera que toma el
            // reasignador dure hasta el guardado (IBloqueoCarteraUsuario).
            return await transaccion.EjecutarConcesionAsync(async ct =>
            {
                var reasignado = await reasignador.ReasignarAsync(request.ClienteId, request.NuevoEjecutivoUsuarioId, ct);
                if (reasignado.EsFallido)
                    return Result.Fallo(reasignado.Error);
                if (!reasignado.Valor)
                    return Result.Exito();

                await unitOfWork.SaveChangesAsync(ct);
                return Result.Exito();
            }, cancellationToken);
        }
        catch (DbUpdateException)
        {
            // El DbContext del circuito conserva la Empresa modificada y las
            // notificaciones añadidas: sin descartarlas, el
            // siguiente Command del mismo circuito las guardaría por su cuenta.
            descarteCambios.DescartarCambiosPendientes();

            // Otra reasignación concurrente sobre este mismo Cliente empresarial terminó
            // primero (token de concurrencia de la Empresa) — la traducción evita un
            // error de base de datos sin explicación en pantalla.
            return Result.Fallo(ConflictoDeReasignacion);
        }
    }

    public static readonly Error ConflictoDeReasignacion = Error.Crear(
        "Cliente.ConflictoDeReasignacion",
        "Otro cambio sobre la cartera de este Cliente se completó primero. Vuelve a intentarlo.");
}
