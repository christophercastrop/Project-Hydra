using CaeManager.Application.Clientes;
using CaeManager.Application.Common;
using CaeManager.Application.Operaciones;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Usuarios.Commands.AsignarCarteraGestorCae;

/// <summary>
/// Hace a un Gestor CAE responsable de un Tenant TCE en la línea Inbound: abre su Asignación de Cartera Inbound bajo la
/// Asignación de Operación Inbound vigente de su Operador CAE (Q25, opción B, diseño Q25 § 5 punto 6). Esa cartera es
/// la marca de responsabilidad y la cola por defecto («Mi cartera» de IN-D6); <b>no concede acceso</b>: el equipo del
/// Operador CAE opera el Tenant TCE entero por la Asignación de Operación (Q25). Varios Gestores CAE pueden ser
/// responsables del mismo Tenant TCE.
///
/// <para>
/// <b>Autoridad</b> (INFERENCE por analogía directa con <see cref="AsignarCarteraGestorCaeCommand"/>, sin decisión que
/// la contradiga): <see cref="AutoridadSobreCarteraDeGestorCae"/>, es decir, Administrador, Dirección CAE o Coordinador
/// CAE (este, solo sobre su equipo) del Operador CAE, sobre un Gestor CAE de ese Operador CAE. El propio Gestor CAE no
/// se asigna nada. Para un Coordinador CAE, una cuenta fuera de su equipo se trata como inexistente antes de validar su
/// rol o actividad. El Tenant TCE que llega de la petición se valida contra las operaciones Inbound del Operador CAE de
/// origen antes de abrirlo como ámbito, y otra vez al escribir.
/// </para>
///
/// <para>
/// <b>Atomicidad y candado</b>: una transacción con el candado compartido de cartera del Gestor CAE
/// (<see cref="IBloqueoCarteraUsuario"/>), como asignar una cartera Outbound: espera a una desactivación en curso y, si la
/// cuenta quedó desactivada, no le asigna nada. La autoridad se repite dentro, ya con el candado.
/// </para>
/// </summary>
[AreaDelEncargo("Usuarios")]
public record AsignarResponsabilidadInboundCommand(Guid GestorUsuarioId, Guid TenantTceId) : ICommand;

/// <summary>
/// Retira la responsabilidad Inbound de un Gestor CAE sobre un Tenant TCE: cierra sus Asignaciones de Cartera Inbound
/// con <c>RetiradaPorElOperador</c>. Misma autoridad que <see cref="AsignarResponsabilidadInboundCommand"/>. No exige que
/// la Asignación de Operación siga vigente, ni que la cuenta siga activa. El Tenant TCE puede quedarse sin responsable:
/// la cartera no autoriza, y el equipo lo sigue operando por la Asignación de Operación.
/// </summary>
[AreaDelEncargo("Usuarios")]
public record RetirarResponsabilidadInboundCommand(Guid GestorUsuarioId, Guid TenantTceId) : ICommand;

/// <summary>Los errores y la ejecución común de los dos Commands de responsabilidad Inbound.</summary>
public static class ResponsabilidadInboundGestorCae
{
    public static readonly Error OrganizacionNoAsignable = Error.Crear(
        "ResponsabilidadInbound.OrganizacionNoAsignable",
        "Tu organización ya no gestiona esa organización. Revisa la lista y vuelve a intentarlo.");

    public static readonly Error YaEsResponsable = Error.Crear(
        "ResponsabilidadInbound.YaEsResponsable", "Ese Gestor CAE ya lleva esa organización.");

    public static readonly Error NoEsResponsable = Error.Crear(
        "ResponsabilidadInbound.NoEsResponsable",
        "Ese Gestor CAE ya no lleva esa organización. Cierra y vuelve a abrir la lista para verla al día.");

    public static readonly Error GestorDesactivado = Error.Crear(
        "ResponsabilidadInbound.GestorDesactivado", "Ese Gestor CAE tiene la cuenta desactivada: no se le puede asignar nada.");

    public static readonly Error NoGuardada = Error.Crear(
        "ResponsabilidadInbound.NoGuardada", "No pudimos guardar el cambio. No se ha cambiado nada; vuelve a intentarlo.");

    /// <summary>
    /// Ejecuta <paramref name="escribir"/> en una transacción, con el candado compartido de cartera del Gestor CAE, la
    /// autoridad repetida bajo el candado y el Tenant TCE como Tenant activo (la política RLS de las carteras solo deja
    /// escribir sobre el propietario contextual), y guarda. <paramref name="tenantTceId"/> llega ya validado contra el
    /// Operador CAE de origen de quien actúa.
    /// </summary>
    internal static async Task<Result> EscribirAsync(
        ContextoCarteraDeGestorCae ctx, Guid tenantTceId, bool exigeGestorActivo,
        Func<CancellationToken, Task<Result>> escribir, IResponsabilidadInbound responsabilidad,
        ICurrentUserService currentUserService, IDirectorioUsuariosService directorioUsuarios,
        IDirectorioDestinosCartera directorioDestinos, ITransaccionDeComando transaccion,
        IBloqueoCarteraUsuario bloqueoCartera, CancellationToken cancellationToken)
    {
        try
        {
            return await transaccion.EjecutarAsync(async ct =>
            {
                await bloqueoCartera.BloquearCompartidoAsync([ctx.GestorUsuarioId], ct);

                var vigente = await AutoridadSobreCarteraDeGestorCae.ResolverAsync(
                    ctx.GestorUsuarioId, currentUserService, directorioUsuarios, directorioDestinos, ct,
                    ocultarDestinoFueraDelEquipo: true);
                if (vigente.EsFallido)
                    return Result.Fallo(vigente.Error);
                if (vigente.Valor.OperadorTenantId != ctx.OperadorTenantId || vigente.Valor.ActorUsuarioId != ctx.ActorUsuarioId)
                    return Result.Fallo(AutoridadSobreCarteraDeGestorCae.SinAutoridad);
                if (exigeGestorActivo && !vigente.Valor.GestorActivo)
                    return Result.Fallo(GestorDesactivado);

                using (AmbitoTenantExplicito.Establecer(tenantTceId))
                {
                    var resultado = await escribir(ct);
                    if (resultado.EsFallido)
                        return resultado;
                    return await responsabilidad.GuardarDetectandoCarreraAsync(ct) ? Result.Exito() : Result.Fallo(NoGuardada);
                }
            }, cancellationToken);
        }
        catch (DbUpdateException)
        {
            // La transacción ya se deshizo y el contexto quedó vacío (ITransaccionDeComando).
            return Result.Fallo(NoGuardada);
        }
    }
}

public class AsignarResponsabilidadInboundCommandHandler(
    ICurrentUserService currentUserService,
    IDirectorioUsuariosService directorioUsuarios,
    IDirectorioDestinosCartera directorioDestinos,
    IResponsabilidadInbound responsabilidad,
    ITransaccionDeComando transaccion,
    IBloqueoCarteraUsuario bloqueoCartera)
    : IRequestHandler<AsignarResponsabilidadInboundCommand, Result>
{
    public async Task<Result> Handle(AsignarResponsabilidadInboundCommand request, CancellationToken cancellationToken)
    {
        var contexto = await AutoridadSobreCarteraDeGestorCae.ResolverAsync(
            request.GestorUsuarioId, currentUserService, directorioUsuarios, directorioDestinos, cancellationToken,
            ocultarDestinoFueraDelEquipo: true);
        if (contexto.EsFallido)
            return Result.Fallo(contexto.Error);
        var ctx = contexto.Valor;
        if (!ctx.GestorActivo)
            return Result.Fallo(ResponsabilidadInboundGestorCae.GestorDesactivado);

        // El Guid de la petición, validado desde el Tenant de origen antes de abrirlo como ámbito.
        if (!await responsabilidad.TieneOperacionVigenteAsync(ctx.OperadorTenantId, request.TenantTceId, cancellationToken))
            return Result.Fallo(ResponsabilidadInboundGestorCae.OrganizacionNoAsignable);

        return await ResponsabilidadInboundGestorCae.EscribirAsync(
            ctx, request.TenantTceId, exigeGestorActivo: true,
            async ct => await responsabilidad.AsignarAsync(
                    request.TenantTceId, ctx.OperadorTenantId, ctx.GestorUsuarioId, ctx.ActorUsuarioId, ct) switch
                {
                    ResultadoAsignacionResponsabilidadInbound.Asignada => Result.Exito(),
                    ResultadoAsignacionResponsabilidadInbound.YaAsignada => Result.Fallo(ResponsabilidadInboundGestorCae.YaEsResponsable),
                    _ => Result.Fallo(ResponsabilidadInboundGestorCae.OrganizacionNoAsignable),
                },
            responsabilidad, currentUserService, directorioUsuarios, directorioDestinos, transaccion, bloqueoCartera,
            cancellationToken);
    }
}

public class RetirarResponsabilidadInboundCommandHandler(
    ICurrentUserService currentUserService,
    IDirectorioUsuariosService directorioUsuarios,
    IDirectorioDestinosCartera directorioDestinos,
    IResponsabilidadInbound responsabilidad,
    ITransaccionDeComando transaccion,
    IBloqueoCarteraUsuario bloqueoCartera)
    : IRequestHandler<RetirarResponsabilidadInboundCommand, Result>
{
    public async Task<Result> Handle(RetirarResponsabilidadInboundCommand request, CancellationToken cancellationToken)
    {
        var contexto = await AutoridadSobreCarteraDeGestorCae.ResolverAsync(
            request.GestorUsuarioId, currentUserService, directorioUsuarios, directorioDestinos, cancellationToken,
            ocultarDestinoFueraDelEquipo: true);
        if (contexto.EsFallido)
            return Result.Fallo(contexto.Error);
        var ctx = contexto.Valor;

        // El Guid de la petición, validado contra lo que el Gestor CAE lleva hoy en el Operador CAE de origen.
        var lleva = await responsabilidad.ObtenerDelGestorAsync(ctx.OperadorTenantId, ctx.GestorUsuarioId, cancellationToken);
        if (!lleva.Any(t => t.PropietarioTenantId == request.TenantTceId))
            return Result.Fallo(ResponsabilidadInboundGestorCae.NoEsResponsable);

        return await ResponsabilidadInboundGestorCae.EscribirAsync(
            ctx, request.TenantTceId, exigeGestorActivo: false,
            async ct => await responsabilidad.RetirarAsync(request.TenantTceId, ctx.OperadorTenantId, ctx.GestorUsuarioId, ct) > 0
                ? Result.Exito()
                : Result.Fallo(ResponsabilidadInboundGestorCae.NoEsResponsable),
            responsabilidad, currentUserService, directorioUsuarios, directorioDestinos, transaccion, bloqueoCartera,
            cancellationToken);
    }
}
