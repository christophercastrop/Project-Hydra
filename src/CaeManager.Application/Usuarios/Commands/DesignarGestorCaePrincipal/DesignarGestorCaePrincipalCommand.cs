using CaeManager.Application.Clientes;
using CaeManager.Application.Comercial.LineaOutbound;
using CaeManager.Application.Common;
using CaeManager.Application.Operaciones;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.Usuarios.Commands.AsignarCarteraGestorCae;
using CaeManager.Application.Usuarios.Commands.AsumirPrincipalDeOperacion;
using CaeManager.Domain.Common;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Usuarios.Commands.DesignarGestorCaePrincipal;

/// <summary>
/// Pasa la marca de principal de una Asignación de Operación a la cartera viva de otra persona
/// del mismo Operador CAE (ADR-011 § 2.7, enmienda 2026-10-08). La marca dice quién responde
/// de ese Tenant ante el Operador CAE; <b>no cambia el ámbito efectivo de nadie</b>: quien la
/// pierde conserva su cartera como cartera de apoyo.
///
/// <para>
/// <b>Autoridad</b>: el rol efectivo de la sesión en el Tenant de origen, que Identity confirma
/// sobre la cuenta activa (<see cref="AutoridadSobreCarteraDeGestorCae.RolDeAutoridadAsync"/>):
/// Administrador y Dirección CAE del Operador CAE, sobre cualquier cartera; Coordinador CAE,
/// si es él quien lleva hoy la marca, o si el destino le reporta y el principal actual —si lo
/// hay— también (un Coordinador CAE no le quita la marca al equipo de otro). Un Gestor CAE no
/// puede. La Operación nunca concede roles de Propiedad: aquí no se emite ni se cambia ningún rol.
/// Se comprueba primero el equipo del destino. Fuera de la autoridad del Coordinador CAE,
/// el destino recibe el mismo error que uno inexistente. Solo tras validar su cartera y
/// su actividad se comprueba el equipo del principal actual.
/// </para>
///
/// <para>
/// <b>Destino</b>: una cuenta activa del propio Operador CAE con cartera vigente, del Tenant
/// entero y de rol Gestor CAE o Coordinador CAE bajo esa operación
/// (<see cref="ICatalogoIncorporacionCartera.ObtenerCarterasVivasAsync"/>), y <b>sin fecha de fin</b>
/// (decisión de Chris del 2026-12-25): un acceso temporal no responde de un Tenant. Aquí no se le quita
/// la fecha: se rechaza y se pide asignar antes la empresa sin fecha de fin. También si ya llevaba la
/// marca de antes de esta regla; sustituirlo por otra persona sigue permitido.
/// </para>
///
/// <para>
/// <b>Atomicidad y concurrencia</b>: el índice único de principal no es diferible, así que se
/// apaga la marca actual y se guarda, y se enciende la nueva y se guarda, dentro de una
/// transacción (<see cref="ITransaccionDeComando"/>). No hay candado por operación: todo cambio
/// de marca empieza escribiendo la cartera del principal actual, cuya versión serializa a dos
/// que lo intenten a la vez, y el índice único deja pasar un solo principal; quien pierde falla
/// al guardar y no queda nada escrito. El candado compartido de cartera sobre el destino
/// (<see cref="IBloqueoCarteraUsuario"/>) espera a una desactivación en curso de esa cuenta.
/// </para>
///
/// <para>
/// <b>D3, R1</b> (DECISION_LOG 2026-11-20, punto 5): si la operación no tiene principal actual,
/// designar es asumirla sin una baja previa, y se deniega con
/// <see cref="ErroresLimiteTenantTec.OutboundCerrado"/> si Outbound está cerrado para el Tenant
/// beneficiario o para el Tenant de origen del Operador CAE externo, con la misma regla que «Asumir»
/// (<see cref="EscaladoDePrincipalDeCartera.BeneficiariosDondeSePuedeAsumirAsync"/>). Con principal
/// actual sustituye, como el relevo, y sigue permitido.
/// </para>
/// </summary>
[AreaDelEncargo("Usuarios")]
public record DesignarGestorCaePrincipalCommand(Guid AsignacionOperacionId, Guid UsuarioId) : ICommand;

public class DesignarGestorCaePrincipalCommandHandler(
    ICurrentUserService currentUserService,
    IDirectorioUsuariosService directorioUsuarios,
    IDirectorioDestinosCartera directorioDestinos,
    ICatalogoIncorporacionCartera catalogo,
    ITransaccionDeComando transaccion,
    IBloqueoCarteraUsuario bloqueoCartera,
    IOutboundCerradoTenantTec outboundCerrado)
    : IRequestHandler<DesignarGestorCaePrincipalCommand, Result>
{
    private const string Administrador = "Administrador";
    private const string DireccionCae = "DireccionCae";
    private const string CoordinadorCae = "CoordinadorCae";

    private static readonly string[] RolesAutorizados = [Administrador, DireccionCae, CoordinadorCae];

    public static readonly Error SinAutoridad = Error.Crear(
        "Principal.SinAutoridad", "Tu rol no permite designar al Gestor CAE principal de esta empresa.");

    public static readonly Error DestinoSinCartera = Error.Crear(
        "Principal.DestinoSinCartera",
        "Esa persona no tiene esta empresa entera en su cartera. Asígnasela primero y vuelve a intentarlo.");

    public static readonly Error DestinoDesactivado = Error.Crear(
        "Principal.DestinoDesactivado", "Esa persona tiene la cuenta desactivada: no puede ser el principal.");

    public static readonly Error DestinoConFechaDeFin = Error.Crear(
        "Principal.DestinoConFechaDeFin",
        "El acceso de esa persona a esta empresa tiene fecha de fin, y el principal no puede tenerla. Retírale la empresa, vuelve a asignársela sin fecha de fin y desígnala después.");

    public static readonly Error PrincipalActualFueraDelEquipo = Error.Crear(
        "Principal.PrincipalActualFueraDelEquipo",
        "Solo puedes designar principal dentro de tu equipo, o cuando el principal eres tú.");

    public static readonly Error CambioMientrasDecidias = Error.Crear(
        "Principal.CambioMientrasDecidias",
        "El principal de esta empresa cambió mientras decidías. No se ha cambiado nada; cierra, vuelve a abrir y revisa.");

    public async Task<Result> Handle(DesignarGestorCaePrincipalCommand request, CancellationToken cancellationToken)
    {
        // Fuera de la transacción solo para fallar pronto; todo se vuelve a decidir dentro.
        var previa = await ResolverAsync(request, cancellationToken);
        if (previa.EsFallido)
            return Result.Fallo(previa.Error);
        if (previa.Valor.YaEsPrincipal)
            return Result.Exito();

        try
        {
            return await transaccion.EjecutarConcesionAsync(async ct =>
            {
                await bloqueoCartera.BloquearCompartidoAsync([request.UsuarioId], ct);

                var vigente = await ResolverAsync(request, ct);
                if (vigente.EsFallido)
                    return Result.Fallo(vigente.Error);
                var decision = vigente.Valor;
                if (decision.YaEsPrincipal)
                    return Result.Exito();

                // D3, R1 (DECISION_LOG 2026-11-20, punto 5): sin principal actual, designar es asumir la
                // operación sin una baja previa que lo justifique, y se deniega con la misma regla que
                // «Asumir» (EscaladoDePrincipalDeCartera.BeneficiariosDondeSePuedeAsumirAsync): Outbound
                // cerrado para el Tenant de origen del Operador CAE externo o para el Tenant beneficiario,
                // cada uno leído con él como Tenant activo. Con principal actual es una sustitución, como
                // el relevo, y sigue permitida.
                if (decision.PrincipalActualUsuarioId is null)
                {
                    var abiertos = await EscaladoDePrincipalDeCartera.BeneficiariosDondeSePuedeAsumirAsync(
                        outboundCerrado, [decision.PropietarioTenantId], decision.OperadorTenantId, ct);
                    if (!abiertos.Contains(decision.PropietarioTenantId))
                        return Result.Fallo(ErroresLimiteTenantTec.OutboundCerrado);
                }

                // El Guid del Tenant propietario sale de la cartera del destino, ya leída y
                // acotada al Operador CAE; de la petición solo salen la operación y la persona.
                using (AmbitoTenantExplicito.Establecer(decision.PropietarioTenantId))
                {
                    if (decision.PrincipalActualUsuarioId is { } actual)
                    {
                        if (!await catalogo.ApagarPrincipalAsync(
                                decision.OperadorTenantId, request.AsignacionOperacionId, actual, ct)
                            || !await catalogo.GuardarDetectandoCarreraAsync(ct))
                            return Result.Fallo(CambioMientrasDecidias);
                    }

                    if (!await catalogo.EncenderPrincipalAsync(
                            decision.OperadorTenantId, request.AsignacionOperacionId, request.UsuarioId, ct)
                        || !await catalogo.GuardarDetectandoCarreraAsync(ct))
                        return Result.Fallo(CambioMientrasDecidias);
                }

                return Result.Exito();
            }, cancellationToken);
        }
        catch (DbUpdateException)
        {
            // La transacción ya se deshizo y el contexto quedó vacío (ITransaccionDeComando).
            return Result.Fallo(CambioMientrasDecidias);
        }
    }

    private sealed record Decision(
        Guid OperadorTenantId, Guid PropietarioTenantId, Guid? PrincipalActualUsuarioId, bool YaEsPrincipal);

    /// <summary>Autoridad del actor, validez del destino y principal actual, leídos ahora.</summary>
    private async Task<Result<Decision>> ResolverAsync(
        DesignarGestorCaePrincipalCommand request, CancellationToken cancellationToken)
    {
        var actorId = await currentUserService.ObtenerUsuarioActualIdAsync();
        var origen = await currentUserService.ObtenerTenantOrigenIdAsync();
        if (actorId is null || origen is null)
            return Result.Fallo<Decision>(SinAutoridad);

        using (AmbitoTenantExplicito.Establecer(origen.Value))
        {
            // Rol efectivo de la sesión en el Tenant de origen, confirmado en Identity. Sin rol de
            // negocio (Sesión Privilegiada de plataforma, delegación retirada) falla cerrado:
            // Soporte TALVEG nunca es Operador CAE ni Gestor CAE.
            var rolActor = await AutoridadSobreCarteraDeGestorCae.RolDeAutoridadAsync(
                actorId.Value, origen.Value, RolesAutorizados, currentUserService, directorioUsuarios, cancellationToken);
            if (rolActor is null)
                return Result.Fallo<Decision>(SinAutoridad);

            // Solo las carteras del propio Operador CAE: una operación de otro no devuelve nada
            // y el destino «no tiene cartera», sin revelar si la operación existe.
            var carteras = (await catalogo.ObtenerCarterasVivasAsync(origen.Value, null, cancellationToken))
                .Where(c => c.AsignacionOperacionId == request.AsignacionOperacionId)
                .ToList();
            var principalActual = carteras.FirstOrDefault(c => c.EsPrincipal)?.UsuarioId;

            var cuentaDestino = await directorioDestinos.ObtenerAsync(request.UsuarioId, cancellationToken);
            if (cuentaDestino is null || cuentaDestino.EsOperadorDelegado)
                return Result.Fallo<Decision>(DestinoSinCartera);

            var limitadoAlEquipo = rolActor == CoordinadorCae && principalActual != actorId;
            if (limitadoAlEquipo && !EsDeSuEquipo(request.UsuarioId, cuentaDestino, actorId.Value))
                return Result.Fallo<Decision>(DestinoSinCartera);

            var delDestino = carteras.Where(c => c.UsuarioId == request.UsuarioId).ToList();
            if (delDestino.Count == 0)
                return Result.Fallo<Decision>(DestinoSinCartera);
            if (!cuentaDestino.Activa)
                return Result.Fallo<Decision>(DestinoDesactivado);
            if (delDestino.FirstOrDefault(c => c.VigenciaHasta is null) is not { } destino)
                return Result.Fallo<Decision>(DestinoConFechaDeFin);

            if (limitadoAlEquipo && principalActual is { } actual && actual != request.UsuarioId)
            {
                var cuentaActual = await directorioDestinos.ObtenerAsync(actual, cancellationToken);
                if (cuentaActual is null || !EsDeSuEquipo(actual, cuentaActual, actorId.Value))
                    return Result.Fallo<Decision>(PrincipalActualFueraDelEquipo);
            }

            return Result.Exito(new Decision(
                origen.Value, destino.PropietarioTenantId, principalActual, principalActual == request.UsuarioId));
        }
    }

    /// <summary>Es el propio Coordinador CAE o alguien que le reporta (<c>CoordinadorUsuarioId</c>).</summary>
    private static bool EsDeSuEquipo(Guid usuarioId, DestinoCartera cuenta, Guid coordinadorUsuarioId) =>
        usuarioId == coordinadorUsuarioId || cuenta.CoordinadorUsuarioId == coordinadorUsuarioId;
}
