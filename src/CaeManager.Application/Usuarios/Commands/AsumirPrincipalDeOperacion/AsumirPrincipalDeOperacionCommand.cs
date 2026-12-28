using CaeManager.Application.Clientes;
using CaeManager.Application.Comercial.LineaOutbound;
using CaeManager.Application.Common;
using CaeManager.Application.Operaciones;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.Usuarios.Commands.AsignarCarteraGestorCae;
using CaeManager.Domain.Common;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Usuarios.Commands.AsumirPrincipalDeOperacion;

/// <summary>
/// «Asumir» (ADR-011 § 2.7, enmienda 2026-10-08, punto 4): quien lo ejecuta recibe en el acto,
/// sin aprobación de nadie, la cartera principal de una Asignación de Operación externa de su
/// Operador CAE que <b>no tiene principal vivo</b>. Si ya tiene cartera viva bajo esa operación
/// se marca; si no, se le emite una del Tenant entero. Las carteras de apoyo no se tocan. Si la suya
/// tiene fecha de fin se deniega (<see cref="AsumirPrincipalDeOperacionCommandHandler.AccesoConFechaDeFin"/>,
/// decisión de Chris del 2026-12-25): el principal no puede tener un acceso temporal, y asumir no se lo alarga.
///
/// <para>
/// <b>Autoridad</b>: el rol efectivo de la sesión en el Tenant de origen, confirmado por
/// Identity (<see cref="PerfilQueAsume"/>), es Coordinador CAE, Dirección CAE o Administrador del
/// Operador CAE. Un Gestor CAE no puede, aunque su cuenta tenga ya otro rol en Identity. La operación
/// sale de las que su Operador CAE puede poner en una cartera
/// (<see cref="ICatalogoIncorporacionCartera.ObtenerAsignablesAsync"/>): la de otro Operador CAE
/// «no existe», sin revelar si existe.
/// </para>
///
/// <para>
/// <b>No sirve para quitarle el principal a otro</b>: con principal vivo falla; para eso está
/// <c>DesignarGestorCaePrincipalCommand</c>.
/// </para>
///
/// <para>
/// <b>Rol de la cartera</b>: siempre Coordinador CAE, aunque quien asume sea Dirección CAE o
/// Administrador en su organización. No es parámetro: lo fija la escritura
/// (<see cref="ICatalogoIncorporacionCartera.RelevarPrincipalAsync"/>). La Operación nunca
/// concede roles de Propiedad.
/// </para>
///
/// <para>
/// <b>Concurrencia</b>: no hay candado por operación. Dos «Asumir» a la vez, o uno contra el
/// escalado automático, los separa el índice único de principal: quien pierde falla al guardar
/// dentro de su transacción (<see cref="ITransaccionDeComando"/>) y no deja nada escrito. El
/// candado compartido de cartera sobre quien asume espera a una desactivación en curso de su
/// cuenta (<see cref="IBloqueoCarteraUsuario"/>).
/// </para>
///
/// <para>
/// <b>D3, R1</b> (DECISION_LOG 2026-11-20, punto 5): «Asumir» es asumir una operación sin una baja
/// previa que lo justifique (una que nunca tuvo principal, o cuya cartera principal se cerró como
/// Expirada sin relevo), así que se deniega con <see cref="ErroresLimiteTenantTec.OutboundCerrado"/>
/// si Outbound está cerrado para el Tenant beneficiario o para el Tenant de origen del Operador CAE
/// externo (<see cref="EscaladoDePrincipalDeCartera.BeneficiariosDondeSePuedeAsumirAsync"/>, la misma
/// regla con la que <c>ObtenerOperacionesSinPrincipalQuery</c> decide si ofrece «Asumir»). El relevo
/// como consecuencia de una baja no pasa por aquí (<see cref="RelevoDePrincipalDeCartera"/>) y sigue
/// permitido, también con el Tenant de origen del Operador CAE cerrado (R2, punto 6). Coste
/// aceptado: una operación cerrada sin candidato puede quedarse sin principal.
/// </para>
/// </summary>
[AreaDelEncargo("Usuarios")]
public record AsumirPrincipalDeOperacionCommand(Guid AsignacionOperacionId) : ICommand;

public class AsumirPrincipalDeOperacionCommandHandler(
    ICurrentUserService currentUserService,
    IDirectorioUsuariosService directorioUsuarios,
    ICatalogoIncorporacionCartera catalogo,
    ITransaccionDeComando transaccion,
    IBloqueoCarteraUsuario bloqueoCartera,
    IOutboundCerradoTenantTec outboundCerrado)
    : IRequestHandler<AsumirPrincipalDeOperacionCommand, Result>
{
    public static readonly Error SinAutoridad = Error.Crear(
        "AsumirPrincipal.SinAutoridad", "Tu rol no permite asumir una empresa que está sin principal.");

    public static readonly Error OperacionNoEncontrada = Error.Crear(
        "AsumirPrincipal.OperacionNoEncontrada",
        "No encontramos esa empresa entre las que gestiona tu organización. Recarga la lista y revisa.");

    public static readonly Error YaTienePrincipal = Error.Crear(
        "AsumirPrincipal.YaTienePrincipal",
        "Esa empresa ya tiene principal. No se ha cambiado nada; recarga la lista y revisa.");

    /// <summary>
    /// La escritura no encontró cartera suya que marcar ni pudo emitir una: ya tiene en la
    /// operación un acceso de otro tipo, la operación conserva un principal sin cerrar (caducado
    /// y aún no cerrado por el proceso de expiración) o la autorización del Operador CAE cayó.
    /// </summary>
    public static readonly Error NoSePudoAsignar = Error.Crear(
        "AsumirPrincipal.NoSePudoAsignar",
        "No se te ha podido asignar esta empresa: ya tienes en ella un acceso de otro tipo o su situación acaba de cambiar. No se ha cambiado nada; recarga la lista y, si sigue ahí, pide que revisen tu acceso.");

    public static readonly Error AccesoConFechaDeFin = Error.Crear(
        "AsumirPrincipal.AccesoConFechaDeFin",
        "Tu acceso a esta empresa tiene fecha de fin, y el principal no puede tenerla. No se ha cambiado nada; pide que te retiren ese acceso y vuelve a asumirla.");

    public static readonly Error CambioMientrasDecidias = Error.Crear(
        "AsumirPrincipal.CambioMientrasDecidias",
        "Otra persona recibió esta empresa mientras decidías. No se ha cambiado nada; recarga la lista y revisa.");

    public async Task<Result> Handle(AsumirPrincipalDeOperacionCommand request, CancellationToken cancellationToken)
    {
        // Fuera de la transacción solo para fallar pronto; todo se vuelve a decidir dentro.
        var previa = await ResolverAsync(request, cancellationToken);
        if (previa.EsFallido)
            return Result.Fallo(previa.Error);

        try
        {
            return await transaccion.EjecutarConcesionAsync(async ct =>
            {
                await bloqueoCartera.BloquearCompartidoAsync([previa.Valor.ActorUsuarioId], ct);

                var vigente = await ResolverAsync(request, ct);
                if (vigente.EsFallido)
                    return Result.Fallo(vigente.Error);
                var decision = vigente.Valor;

                // D3, R1 (DECISION_LOG 2026-11-20, punto 5): se deniega si Outbound está cerrado para
                // el Tenant de origen del Operador CAE externo o para el Tenant beneficiario, cada uno
                // leído con él como Tenant activo. Es la misma regla con la que la alerta decide si
                // ofrece «Asumir». No se guarda nada.
                var abiertos = await EscaladoDePrincipalDeCartera.BeneficiariosDondeSePuedeAsumirAsync(
                    outboundCerrado, [decision.PropietarioTenantId], decision.OperadorTenantId, ct);
                if (!abiertos.Contains(decision.PropietarioTenantId))
                    return Result.Fallo(ErroresLimiteTenantTec.OutboundCerrado);

                // El Guid del Tenant propietario sale de la operación ya leída y acotada al
                // Operador CAE; de la petición solo sale el identificador de la operación.
                using (AmbitoTenantExplicito.Establecer(decision.PropietarioTenantId))
                {
                    var asumida = await catalogo.RelevarPrincipalAsync(
                        decision.PropietarioTenantId, decision.OperadorTenantId, request.AsignacionOperacionId,
                        decision.ActorUsuarioId, ct);
                    if (asumida == ResultadoRelevoPrincipal.SinRelevo)
                        return Result.Fallo(NoSePudoAsignar);

                    if (!await catalogo.GuardarDetectandoCarreraAsync(ct))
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

    private sealed record Decision(Guid ActorUsuarioId, Guid OperadorTenantId, Guid PropietarioTenantId);

    /// <summary>Autoridad del actor, pertenencia de la operación a su Operador CAE y ausencia de principal, leídas ahora.</summary>
    private async Task<Result<Decision>> ResolverAsync(
        AsumirPrincipalDeOperacionCommand request, CancellationToken cancellationToken)
    {
        var actorId = await currentUserService.ObtenerUsuarioActualIdAsync();
        var origen = await currentUserService.ObtenerTenantOrigenIdAsync();
        if (actorId is null || origen is null)
            return Result.Fallo<Decision>(SinAutoridad);

        using (AmbitoTenantExplicito.Establecer(origen.Value))
        {
            // Rol efectivo de la sesión en origen, confirmado por Identity; sin rol de negocio
            // (Sesión Privilegiada de plataforma, delegación retirada) falla cerrado: Soporte
            // TALVEG nunca es Operador CAE ni Gestor CAE.
            if (!await PerfilQueAsume.LoTieneAsync(
                    actorId.Value, origen.Value, currentUserService, directorioUsuarios, cancellationToken))
                return Result.Fallo<Decision>(SinAutoridad);

            var operacion = (await catalogo.ObtenerAsignablesAsync(origen.Value, cancellationToken))
                .FirstOrDefault(o => o.AsignacionOperacionId == request.AsignacionOperacionId);
            if (operacion is null)
                return Result.Fallo<Decision>(OperacionNoEncontrada);

            var carteras = await catalogo.ObtenerCarterasVivasAsync(origen.Value, operacion.PropietarioTenantId, cancellationToken);
            if (carteras.Any(c => c.AsignacionOperacionId == request.AsignacionOperacionId && c.EsPrincipal))
                return Result.Fallo<Decision>(YaTienePrincipal);
            if (EscaladoDePrincipalDeCartera.SoloTieneAccesoConFechaDeFin(
                    carteras.Where(c => c.AsignacionOperacionId == request.AsignacionOperacionId), actorId.Value))
                return Result.Fallo<Decision>(AccesoConFechaDeFin);

            return Result.Exito(new Decision(actorId.Value, origen.Value, operacion.PropietarioTenantId));
        }
    }
}

/// <summary>
/// Si la sesión de quien mira opera hoy como Coordinador CAE, Dirección CAE o Administrador de
/// su Operador CAE: los perfiles que ven la alerta «sin principal» y pueden asumir. Una sola
/// definición para la lectura y para la escritura. Se llama con el Tenant de origen del Operador
/// CAE como <see cref="AmbitoTenantExplicito"/>.
///
/// <para>
/// Decide el <b>rol efectivo de la sesión</b> en ese Tenant de origen, e Identity solo confirma
/// que la cuenta sigue activa con ese mismo rol
/// (<see cref="AutoridadSobreCarteraDeGestorCae.RolDeAutoridadAsync"/>, decisión P7): una sesión
/// de Gestor CAE no asume ni ve la alerta aunque la cuenta ya sea Coordinador CAE en Identity, y
/// una sesión limitada a Consulta tampoco. Una Sesión Privilegiada de plataforma no tiene rol de
/// negocio y falla cerrado. OWASP ASVS 4.0.3 V4.1.3 y V4.2.1.
/// </para>
/// </summary>
public static class PerfilQueAsume
{
    public static async Task<bool> LoTieneAsync(
        Guid usuarioId, Guid operadorTenantId, ICurrentUserService currentUserService,
        IDirectorioUsuariosService directorioUsuarios, CancellationToken cancellationToken) =>
        await AutoridadSobreCarteraDeGestorCae.RolDeAutoridadAsync(
            usuarioId, operadorTenantId, EscaladoDePrincipalDeCartera.Niveles,
            currentUserService, directorioUsuarios, cancellationToken) is not null;
}
