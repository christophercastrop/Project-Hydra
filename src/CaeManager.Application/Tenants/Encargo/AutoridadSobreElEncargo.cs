using CaeManager.Application.Common;
using CaeManager.Application.Plataforma;
using CaeManager.Domain.Common;
using CaeManager.Domain.Plataforma;
using CaeManager.Domain.Tenants;

namespace CaeManager.Application.Tenants.Encargo;

/// <summary>Quién registra o retira, ya resuelto: el Actor real y la vía por la que tiene autoridad.</summary>
public sealed record AutoridadParaElEncargo(Guid ActorRealUsuarioId, OrigenEncargoAdministracion Origen);

/// <summary>
/// Quién puede registrar, retirar y leer el Encargo de administración de un
/// Tenant propietario (decisión D-8, 2026-10-08). Es el tercero de los tres
/// actos excluidos: <b>el propio encargo nunca lo gobierna quien lo recibe.</b>
///
/// <para>
/// Solo dos actores, y ninguno se decide con el rol efectivo —que dentro de un
/// Tenant propietario puede ser Administrador para una persona del Operador CAE
/// externo que lo opera, justo a quien hay que dejar fuera: desde la decisión de
/// Chris del 2026-10-20 ese rol es su perfil de origen, y el encargo deja
/// constancia y no da ni quita permisos—:
/// <list type="bullet">
/// <item><b>Plataforma</b>: una Sesión Privilegiada vigente sobre ESE Tenant
/// propietario, con la capacidad <see cref="CapacidadPrivilegio.Aprovisionamiento"/>
/// y sin simulación. Origen <see cref="OrigenEncargoAdministracion.AprovisionamientoDePlataforma"/>.</item>
/// <item><b>Administrador propio</b>: cuenta <i>miembro</i> del Tenant
/// propietario con rol Administrador, pertenencia y rol leídos de la base
/// (<see cref="IAdministradorDelTenantPropietario"/>). Origen
/// <see cref="OrigenEncargoAdministracion.AdministradorPropio"/>.</item>
/// </list>
/// Con una Sesión Privilegiada abierta que no cumple, se deniega sin probar la
/// segunda vía: un técnico de soporte no pasa a ser Administrador propio.
/// </para>
///
/// <para>
/// <b>Y nunca nadie del Operador CAE</b> (<see cref="EsDelOperadorCaeAsync"/>):
/// rechazo explícito si el Tenant de origen de quien actúa es el Operador CAE
/// externo del encargo, aunque las dos vías de arriba ya lo excluyan por
/// construcción. Son dos predicados distintos para que quitar uno no abra el
/// acto; la política RLS <c>posicion_en_el_encargo</c> repite el segundo en la
/// base de datos.
/// </para>
///
/// <para>
/// <b>Renuncia con encargo pleno</b> (decisión de Chris, 2026-10-15): <b>hoy no
/// se da</b>. Desde la decisión de Chris del 2026-10-20 ningún contexto devuelve
/// un encargo pleno (la vía de Operación resuelve el perfil de origen, sin
/// encargo), así que
/// <see cref="Common.IEncargoDeAdministracionActual.EncargoPlenoAsync"/> da
/// <c>null</c> y <see cref="ResolverRenunciaAsync"/> no autoriza a nadie. La rama
/// se conserva: con un encargo pleno —Tenant propietario sin Administrador propio,
/// ni activo ni pendiente de activar— permitiría al Administrador del Operador CAE
/// externo <b>retirar</b> ese mismo encargo. Nunca registrarlo: darse a sí mismo
/// el encargo no es administrar el Tenant, es apropiárselo, y la política RLS
/// solo le deja escribir una fila ya retirada.
/// </para>
///
/// <para>
/// El Actor real que se guarda sale de <see cref="IActorAuditoria"/>, no del
/// usuario de la sesión a secas: cuando exista la impersonación, el encargo lo
/// habrá registrado quien estaba detrás del teclado, y un acto simulado no
/// registra ni retira encargos.
/// </para>
/// </summary>
public class AutoridadSobreElEncargo(
    ISesionPrivilegiadaActual sesionPrivilegiadaActual,
    ICurrentUserService currentUserService,
    IActorAuditoria actorAuditoria,
    IAdministradorDelTenantPropietario administradorDelTenant,
    IEncargoDeAdministracionActual? encargoActual = null)
{
    public static readonly Error NoAutorizado = Error.Crear(
        "Encargo.NoAutorizado",
        "El encargo de administración solo lo registra o lo retira un Administrador propio de la organización " +
        "o el soporte de TALVEG en una sesión de aprovisionamiento. La organización que lo recibe nunca lo registra, " +
        "y solo renuncia a él si administra por encargo una organización sin Administrador propio.");

    /// <summary>
    /// La autoridad de quien actúa sobre los encargos de
    /// <paramref name="propietarioTenantId"/>, o <c>null</c> si no la tiene.
    /// </summary>
    public Task<AutoridadParaElEncargo?> ResolverAsync(
        Guid propietarioTenantId, CancellationToken cancellationToken = default) =>
        ResolverAsync(propietarioTenantId, revalidarSesion: false, cancellationToken);

    /// <summary>
    /// <see cref="ResolverAsync(Guid, CancellationToken)"/> para una consulta: nada ha revalidado
    /// la Sesión Privilegiada antes, y con la memo del circuito una concesión revocada o una
    /// sesión cerrada en otra pestaña seguiría mostrando los encargos del Tenant propietario
    /// hasta la siguiente revalidación periódica. Una consulta no eleva la conexión, así que
    /// revalidar aquí no tropieza con los permisos de cae_app_aprovisionamiento.
    /// </summary>
    public Task<AutoridadParaElEncargo?> ResolverEnConsultaAsync(
        Guid propietarioTenantId, CancellationToken cancellationToken = default) =>
        ResolverAsync(propietarioTenantId, revalidarSesion: true, cancellationToken);

    private async Task<AutoridadParaElEncargo?> ResolverAsync(
        Guid propietarioTenantId, bool revalidarSesion, CancellationToken cancellationToken)
    {
        if (propietarioTenantId == Guid.Empty) return null;

        var actor = await actorAuditoria.ObtenerAsync();
        if (actor.ActorRealUsuarioId is not { } actorReal || actor.UsuarioSimuladoId is not null)
            return null;

        // En un comando, ObtenerAsync y no RevalidarAsync, mismo motivo que AutorizacionLogoTenant:
        // el pipeline del comando acaba de revalidar la sesión en este ámbito, y volver a leer la
        // tabla de sesiones con la conexión ya elevada a cae_app_aprovisionamiento fallaría por permisos.
        var sesionActual = revalidarSesion
            ? await sesionPrivilegiadaActual.RevalidarAsync(cancellationToken)
            : await sesionPrivilegiadaActual.ObtenerAsync(cancellationToken);
        if (sesionActual is { } sesion)
            return sesion.Capacidad == CapacidadPrivilegio.Aprovisionamiento
                   && sesion.TieneCaminoDeEscritura
                   && sesion.TenantObjetivoId == propietarioTenantId
                   && sesion.UsuarioSimuladoId is null
                ? new AutoridadParaElEncargo(actorReal, OrigenEncargoAdministracion.AprovisionamientoDePlataforma)
                : null;

        if (await currentUserService.ObtenerUsuarioActualIdAsync() != actorReal)
            return null;

        return await administradorDelTenant.EsAdministradorEnBaseAsync(actorReal, propietarioTenantId, cancellationToken)
            ? new AutoridadParaElEncargo(actorReal, OrigenEncargoAdministracion.AdministradorPropio)
            : null;
    }

    /// <summary>
    /// El Actor real que puede retirar <paramref name="encargoId"/> por renuncia:
    /// actúa ahora mismo por ESE encargo, el encargo es pleno y su rol efectivo
    /// es Administrador (una Dirección CAE elevada no renuncia por la
    /// organización). <c>null</c> en cualquier otro caso, incluida una sesión
    /// simulada o una Sesión Privilegiada.
    /// </summary>
    public async Task<Guid?> ResolverRenunciaAsync(Guid encargoId, CancellationToken cancellationToken = default)
    {
        if (encargoId == Guid.Empty || encargoActual is null) return null;

        var actor = await actorAuditoria.ObtenerAsync();
        if (actor.ActorRealUsuarioId is not { } actorReal || actor.UsuarioSimuladoId is not null)
            return null;

        if (await sesionPrivilegiadaActual.ObtenerAsync(cancellationToken) is not null)
            return null;

        if (await currentUserService.ObtenerUsuarioActualIdAsync() != actorReal)
            return null;

        if (await encargoActual.EncargoPlenoAsync() != encargoId)
            return null;

        return await currentUserService.ObtenerRolEfectivoAsync() == RolAdministrador ? actorReal : null;
    }

    private const string RolAdministrador = "Administrador";

    /// <summary>
    /// Quien actúa pertenece al Operador CAE externo del encargo. Falla cerrado:
    /// sin Tenant de origen resuelto se trata como si lo fuera.
    /// </summary>
    public async Task<bool> EsDelOperadorCaeAsync(Guid operadorTenantId) =>
        await currentUserService.ObtenerTenantOrigenIdAsync() is not { } tenantOrigenId
        || tenantOrigenId == operadorTenantId;
}
