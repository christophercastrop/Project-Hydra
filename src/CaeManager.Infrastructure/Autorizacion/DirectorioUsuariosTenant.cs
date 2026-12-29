using System.Runtime.CompilerServices;
using CaeManager.Application.Common;
using CaeManager.Application.Operaciones;
using CaeManager.Application.Tenants;
using CaeManager.Application.Usuarios;
using CaeManager.Domain.Integraciones;
using CaeManager.Domain.Operaciones;
using CaeManager.Infrastructure.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Autorizacion;

/// <summary>
/// Qué usuarios son visibles desde el tenant activo. Existe porque
/// <c>AspNetUsers</c> es la única tabla sin filtro global —el login necesita
/// resolver el usuario, y con él su tenant, antes de conocerlo (ver
/// <c>CaeManagerDbContext</c>)— y las pantallas llamaban a
/// <c>UserManager.Users</c> / <c>GetUsersInRoleAsync</c> directamente, sin
/// filtrar nada.
///
/// La consecuencia era una fuga real, no teórica: con dos tenants sembrados,
/// un Administrador del tenant #1 veía en <c>/usuarios</c> los 18 usuarios del
/// otro tenant con nombre y correo. Datos personales de empleados de otra
/// organización, en un producto cuyo aislamiento entre tenants es la
/// propiedad de seguridad crítica.
///
/// "Visible" incluye a los Operadores Delegados: un usuario de la Consultora
/// con asignación en una delegación activa sobre este tenant opera aquí y
/// debe poder aparecer como ejecutivo asignable (ADR-004 § 5.3). Filtrar solo
/// por <c>TenantId</c> los habría hecho invisibles en el cliente que
/// justamente gestionan.
///
/// <para>
/// <b>Por qué toma el <c>CaeManagerDbContext</c> además del <c>UserManager</c>.</b>
/// Los recuentos por rol y la lista de cuentas sin rol necesitan
/// <c>AspNetUserRoles</c>, que el <c>UserManager</c> solo deja consultar con
/// <c>GetUsersInRoleAsync</c>/<c>GetRolesAsync</c> — métodos que materializan
/// sin filtrar y no se pueden componer con LINQ, de donde salían las seis
/// consultas globales y el N+1 de <c>/roles</c>. Es una dependencia dentro de
/// Infrastructure, que es donde vive el contexto.
/// </para>
/// </summary>
public class DirectorioUsuariosTenant(
    UserManager<ApplicationUser> userManager, ITenantsQueryContext dbContext, ITenantActual tenantActual,
    PuertaAccesoDatos puertaAccesoDatos, Persistence.CaeManagerDbContext identidad,
    ICurrentUserService usuarioActual)
    : IDirectorioUsuariosService, CaeManager.Application.Clientes.IDirectorioDestinosCartera,
      CaeManager.Application.Usuarios.IDirectorioEquipoCoordinador,
      CaeManager.Application.Comunicaciones.Queries.ObtenerCompanerosGestorCae.IDirectorioCompanerosGestorCae,
      CaeManager.Application.Cumplimiento.AceptacionContractual.ICorreoDeCuentaAceptante
{
    /// <summary>
    /// Usuarios del tenant activo, más sus Operadores Delegados. Sin tenant
    /// resuelto devuelve vacío, no todo: mismo fallo cerrado que el resto de
    /// la cadena de resolución.
    ///
    /// Los tres métodos públicos pasan por PuertaAccesoDatos: los llaman
    /// páginas de Blazor directamente (sin MediatR), en paralelo con la
    /// inicialización de los componentes del layout sobre el mismo DbContext
    /// scoped.
    /// </summary>
    /// <summary>
    /// Sin filtro de visibilidad en C#: la pregunta que responde es "¿de qué
    /// Tenant es este usuario?", y quien la hace la necesita justamente para
    /// decidir si ese usuario es aceptable. Desde P1-M1 la RLS de
    /// <c>AspNetUsers</c> sí la acota: una cuenta que el contexto no puede ver
    /// devuelve <c>null</c>, que el llamante trata como "no es de la
    /// organización esperada" (fallo cerrado). Su único llamante,
    /// <c>CrearAsignacionOperadorDelegado</c>, ya exige antes que la cuenta sea
    /// visible en el Tenant activo.
    /// </summary>
    public Task<Guid?> ObtenerTenantDeUsuarioAsync(Guid usuarioId, CancellationToken cancellationToken = default) =>
        puertaAccesoDatos.EjecutarAsync(async () =>
            await userManager.Users
                .Where(u => u.Id == usuarioId)
                .Select(u => (Guid?)u.TenantId)
                .FirstOrDefaultAsync(cancellationToken));

    /// <summary>
    /// Si borrar este usuario dejaría algún vínculo operativo apuntando a un
    /// GUID sin cuenta: una Asignación de Cartera vigente, una Asignación de
    /// Operador Delegado (aunque su <see cref="Tenants.DelegacionTenant"/> esté
    /// desactivada hoy: es la fila heredada de la que el arranque emite la cartera
    /// a quien nunca la tuvo, para un usuario que ya no existiría), una
    /// configuración de <see cref="LineaWhatsApp"/> que lo nombra como gestor
    /// fijo o miembro de su pool, o un buzón que lo tiene como responsable. Sin filtro de posición para cartera y
    /// delegación —igual que <see cref="ObtenerTenantDeUsuarioAsync"/>—: la
    /// pregunta que responde es "¿es seguro borrar esta cuenta de Identity?",
    /// no "¿qué carteras ve el tenant activo?".
    ///
    /// Revisión de Codex (2026-09-18) sobre las versiones anteriores de este
    /// guardián:
    /// <list type="bullet">
    /// <item>acotar por <c>PropietarioTenantId == tenant activo</c> (como hace
    /// <see cref="ObtenerCarterasVigentesAsync"/> para pintar la lista) dejaba
    /// invisible la Asignación de Cartera EXTERNA de un usuario del Tenant
    /// operador sobre OTRO Tenant propietario;</item>
    /// <item>mirar solo la cartera VIGENTE dejaba pasar una delegación
    /// desactivada —sus carteras se cierran, pero la asignación persiste— que
    /// vuelve a generar cartera para este usuario en cuanto alguien la
    /// reactiva;</item>
    /// <item>ninguna de las dos anteriores veía la configuración de WhatsApp:
    /// acepta un usuario "visible" aunque su cuenta siga pendiente, y la
    /// ingesta usa ese GUID directamente para asignar conversaciones
    /// entrantes.</item>
    /// </list>
    ///
    /// No revela ninguna fila ni de qué tenant es cada vínculo: solo un
    /// booleano de existencia sobre un usuario que el llamante ya identificó.
    ///
    /// <para>
    /// <b>Límite conocido y deliberado de esta guarda, no un descuido</b>:
    /// <c>UsuarioId</c>/<c>ComercialAsignadoId</c> sin FK hacia
    /// <c>ApplicationUser</c> es un patrón que se repite en más tablas del
    /// modelo (p. ej. <c>Empresa.EjecutivoUsuarioId</c>,
    /// <c>ApplicationUser.CoordinadorUsuarioId</c>) y que cada vuelta de
    /// revisión puede seguir destapando una tabla más — enumerarlas todas a
    /// mano no converge. Esta guarda cubre las tres relaciones operativas
    /// confirmadas por revisión hasta la fecha; cerrarlo de raíz exige una
    /// restricción de integridad a nivel de esquema (FK real, o un catálogo
    /// central de "qué referencia a un usuario"), que es un incremento propio
    /// sobre el modelo de datos, no una extensión de esta pantalla de UI.
    /// La baja la repite dentro de su transacción, con el candado exclusivo de
    /// <see cref="CaeManager.Application.Clientes.IBloqueoCarteraUsuario"/>: solo
    /// serializa con quien toma ese candado, que hoy son la reasignación de
    /// cartera y el nombramiento del responsable de un buzón. Una fila creada
    /// por otro circuito sin candado en esa ventana se cuela igual.
    /// </para>
    /// </summary>
    public Task<bool> EsCuentaActivaConRolAsync(
        Guid usuarioId, Guid tenantId, string rol, CancellationToken cancellationToken = default) =>
        puertaAccesoDatos.EjecutarAsync(async () =>
        {
            // Sin rastreo: con el DbContext del circuito, una cuenta rastreada devolvería el
            // bloqueo de cuando se cargó, y una desactivada desde otro circuito seguiría "activa"
            // (Codex, #996, pasada 1). Misma razón que ObtenerAsync.
            var usuario = await userManager.Users
                .AsNoTracking()
                .Where(u => u.Id == usuarioId && u.TenantId == tenantId)
                .Select(u => new { u.Id, u.LockoutEnd })
                .FirstOrDefaultAsync(cancellationToken);

            if (usuario is null || ApplicationUser.BloqueoDesactivaLaCuenta(usuario.LockoutEnd, DateTimeOffset.UtcNow))
                return false;

            // El rol también sin rastreo: IsInRoleAsync acaba en UserRoles.FindAsync, que devuelve
            // el UserRole rastreado si el circuito ya lo tenía, y no vería que a otro circuito le
            // retiraron el rol.
            return await (
                from ur in identidad.UserRoles.AsNoTracking()
                join r in identidad.Roles.AsNoTracking() on ur.RoleId equals r.Id
                where ur.UserId == usuario.Id && r.Name == rol
                select ur.UserId)
                .AnyAsync(cancellationToken);
        }, cancellationToken);

    /// <inheritdoc />
    public Task<bool> EsCorreoDeLaCuentaAsync(
        Guid usuarioId, Guid tenantId, string correoNormalizado, CancellationToken cancellationToken = default) =>
        puertaAccesoDatos.EjecutarAsync(async () =>
        {
            if (string.IsNullOrEmpty(correoNormalizado))
                return false;

            // Sin rastreo, como EsCuentaActivaConRolAsync: no toca la instancia rastreada de la cuenta.
            var email = await userManager.Users
                .AsNoTracking()
                .Where(u => u.Id == usuarioId && u.TenantId == tenantId)
                .Select(u => u.Email)
                .FirstOrDefaultAsync(cancellationToken);

            return CaeManager.Domain.AltaAutonoma.SolicitudAlta.CorreoCoincide(email, correoNormalizado);
        }, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<Guid>> ObtenerCuentasActivasConRolAsync(
        Guid tenantId, string rol, CancellationToken cancellationToken = default) =>
        puertaAccesoDatos.EjecutarAsync<IReadOnlyList<Guid>>(async () =>
        {
            // Sin rastreo, como EsCuentaActivaConRolAsync: tiene que ver el bloqueo y el rol de ahora.
            var cuentas = await (
                from u in identidad.Users.AsNoTracking()
                join ur in identidad.UserRoles.AsNoTracking() on u.Id equals ur.UserId
                join r in identidad.Roles.AsNoTracking() on ur.RoleId equals r.Id
                where u.TenantId == tenantId && r.Name == rol
                select new { u.Id, u.LockoutEnd })
                .ToListAsync(cancellationToken);

            var ahora = DateTimeOffset.UtcNow;
            return cuentas
                .Where(u => !ApplicationUser.BloqueoDesactivaLaCuenta(u.LockoutEnd, ahora))
                .Select(u => u.Id)
                .Distinct()
                .OrderBy(id => id)
                .ToList();
        }, cancellationToken);

    /// <summary>
    /// Los Gestores CAE propios del Tenant activo cuyo <c>CoordinadorUsuarioId</c> es el indicado.
    /// Sin rastreo, como <see cref="ObtenerAsync"/>: la lista tiene que ver el bloqueo de ahora.
    /// </summary>
    public Task<IReadOnlyList<CaeManager.Application.Usuarios.MiembroDeEquipo>> ObtenerEquipoAsync(
        Guid coordinadorUsuarioId, CancellationToken cancellationToken = default) =>
        puertaAccesoDatos.EjecutarAsync<IReadOnlyList<CaeManager.Application.Usuarios.MiembroDeEquipo>>(async () =>
        {
            if (tenantActual.TenantId is not { } tenantId) return [];

            var cuentas = await (
                from u in identidad.Users.AsNoTracking()
                join ur in identidad.UserRoles on u.Id equals ur.UserId
                join r in identidad.Roles on ur.RoleId equals r.Id
                where u.TenantId == tenantId
                      && u.CoordinadorUsuarioId == coordinadorUsuarioId
                      && r.Name == Roles.GestorCae
                orderby u.NombreCompleto
                select u)
                .ToListAsync(cancellationToken);

            // Pendiente de activación = sin contraseña y sin login externo, el mismo criterio que la
            // lista general: quien solo entra por SSO no está pendiente. (Consulta inline: la puerta
            // no es reentrante.)
            var ids = cuentas.Select(u => u.Id).ToList();
            var conLoginExterno = await LeerIdsConLoginExternoAsync(ids, cancellationToken);

            var ahora = DateTimeOffset.UtcNow;
            return cuentas
                .Select(u => new CaeManager.Application.Usuarios.MiembroDeEquipo(
                    u.Id, u.Email ?? string.Empty, u.NombreCompleto, !u.EstaDesactivada(ahora),
                    string.IsNullOrEmpty(u.PasswordHash) && !conLoginExterno.Contains(u.Id),
                    u.Avatar))
                .ToList();
        }, cancellationToken);

    /// <summary>
    /// Tope defensivo de la lista de compañeros: un Operador CAE con más Gestores CAE que esto no cabe en un
    /// desplegable de la bandeja, y la lectura no debe crecer sin techo con el tamaño de la organización.
    /// </summary>
    private const int MaximoCompanerosGestorCae = 200;

    /// <summary>
    /// Los Gestores CAE activos de <paramref name="operadorTenantId"/> (su Tenant de origen), menos el propio
    /// usuario. <b>Fallo cerrado</b>: si el Tenant activo del contexto no es ese Operador CAE —es decir, el llamante
    /// no abrió el ámbito de origen que le corresponde, ver <c>ContextoOperadorCae.EnOrigen</c>— devuelve vacío en
    /// vez de leer: este método no sabe quién pregunta y no puede ser el que decida si un Tenant ajeno es legible.
    /// Dentro de ese ámbito la RLS de <c>AspNetUsers</c> ya acota la lectura a las cuentas del Tenant activo, y el
    /// filtro por <c>TenantId</c> de abajo lo repite como defensa en profundidad.
    ///
    /// <para>
    /// Sin rastreo y con el bloqueo evaluado en memoria, como <see cref="ObtenerEquipoAsync"/>: una cuenta
    /// desactivada deja de ofrecerse al momento. Sin Coordinadores CAE ni otros roles: el contrato es «Gestores CAE».
    /// </para>
    /// </summary>
    public Task<IReadOnlyList<CaeManager.Application.Comunicaciones.Queries.ObtenerCompanerosGestorCae.CompaneroGestorCaeDto>>
        ObtenerGestoresCaeDelOperadorAsync(
            Guid operadorTenantId, Guid excluirUsuarioId, CancellationToken cancellationToken = default) =>
        puertaAccesoDatos.EjecutarAsync<IReadOnlyList<CaeManager.Application.Comunicaciones.Queries.ObtenerCompanerosGestorCae.CompaneroGestorCaeDto>>(async () =>
        {
            if (tenantActual.TenantId != operadorTenantId) return [];

            var cuentas = await (
                from u in identidad.Users.AsNoTracking()
                join ur in identidad.UserRoles on u.Id equals ur.UserId
                join r in identidad.Roles on ur.RoleId equals r.Id
                where u.TenantId == operadorTenantId
                      && u.Id != excluirUsuarioId
                      && r.Name == Roles.GestorCae
                orderby u.NombreCompleto, u.Email
                select new { u.Id, u.NombreCompleto, u.Email, u.PhoneNumber, u.LockoutEnd })
                .ToListAsync(cancellationToken);

            var ahora = DateTimeOffset.UtcNow;
            return cuentas
                .Where(u => !ApplicationUser.BloqueoDesactivaLaCuenta(u.LockoutEnd, ahora))
                .Take(MaximoCompanerosGestorCae)
                .Select(u => new CaeManager.Application.Comunicaciones.Queries.ObtenerCompanerosGestorCae.CompaneroGestorCaeDto(
                    u.Id,
                    string.IsNullOrWhiteSpace(u.NombreCompleto) ? u.Email ?? "—" : u.NombreCompleto,
                    string.IsNullOrWhiteSpace(u.Email) ? null : u.Email,
                    string.IsNullOrWhiteSpace(u.PhoneNumber) ? null : u.PhoneNumber))
                .ToList();
        }, cancellationToken);

    public Task<bool> TieneVinculoOperativoAsync(Guid usuarioId, CancellationToken cancellationToken = default) =>
        puertaAccesoDatos.EjecutarAsync(async () =>
        {
            var ahora = DateTime.UtcNow;

            var tieneCarteraVigente = await (
                from cartera in identidad.AsignacionesCartera
                where cartera.UsuarioId == usuarioId
                      && cartera.Estado == EstadoAsignacion.Vigente
                      && (cartera.VigenciaHasta == null || ahora < cartera.VigenciaHasta)
                // Sin mirar la operación ni su amparo (AmparoDeOrigen), a propósito: esta es una guarda de
                // integridad, no de autorización. Su consumidor, EliminarUsuarioPendienteCommand, impide borrar una
                // cuenta pendiente cuya Asignación de Cartera no cerrada quedaría apuntando a un Id sin cuenta
                // (AsignacionCartera.UsuarioId no lleva FK), y esa fila sigue existiendo aunque su operación haya
                // perdido el amparo de su DelegacionTenant de origen o esté cerrada, o aunque la cartera empiece más
                // tarde (ronda 1 de Codex en la PR #2253, media 4; ronda 4 de Codex en la PR #2237, media 5). El filtro
                // de autorización vive en ObtenerCarterasVigentesAsync.
                select cartera.Id)
                .AnyAsync(cancellationToken);

            if (tieneCarteraVigente) return true;

            var esOperadorDelegado = await dbContext.AsignacionesOperadorDelegado
                .AnyAsync(a => a.UsuarioId == usuarioId, cancellationToken);

            if (esOperadorDelegado) return true;

            // Filtro de tenant normal (sin IgnoreQueryFilters): a diferencia de
            // cartera/operación, LineaWhatsApp y MiembroPoolLinea son
            // EntidadConTenant y esta cuenta ya se validó como propia del
            // tenant activo (ver EsCuentaPropiaAsync) antes de llegar aquí.
            var esGestorFijoDeWhatsApp = await identidad.LineasWhatsApp
                .AnyAsync(l => l.ComercialAsignadoId == usuarioId, cancellationToken);

            if (esGestorFijoDeWhatsApp) return true;

            var esResponsableDeBuzon = await identidad.ConexionesIntegracion
                .AnyAsync(c => c.ResponsableUsuarioId == usuarioId, cancellationToken);

            if (esResponsableDeBuzon) return true;

            return await identidad.MiembrosPoolLinea
                .AnyAsync(m => m.UsuarioId == usuarioId, cancellationToken);
        }, cancellationToken);

    /// <summary>
    /// Qué usuarios de este lote inician sesión por SSO (tienen al menos un
    /// login externo), en una sola consulta. Soporte TALVEG usa una función booleana
    /// limitada al Tenant del contexto firmado; el runtime consulta <c>AspNetUserLogins</c>.
    ///
    /// Revisión de Codex (2026-09-18): antes de esto, distinguir una cuenta
    /// SSO de una invitación pendiente en <c>/usuarios</c> llamaba
    /// <c>UserManager.GetLoginsAsync</c> una vez por cada fila visible — con N
    /// cuentas, N viajes secuenciales a base de datos, serializados además
    /// bajo <see cref="PuertaAccesoDatos"/>.
    /// </summary>
    public Task<IReadOnlySet<Guid>> ObtenerIdsConLoginExternoAsync(
        IReadOnlyCollection<Guid> usuarioIds, CancellationToken cancellationToken = default) =>
        puertaAccesoDatos.EjecutarAsync<IReadOnlySet<Guid>>(async () =>
        {
            if (usuarioIds.Count == 0) return new HashSet<Guid>();

            return await LeerIdsConLoginExternoAsync(usuarioIds, cancellationToken);
        }, cancellationToken);

    /// <summary>
    /// La lectura en sí, sin la puerta, para quien ya está dentro de ella. Decide por la identidad efectiva de
    /// PostgreSQL y no por la selección de Sesión Privilegiada, que es de lo que deriva: lo que se le niega a
    /// <c>cae_app_soporte</c> es la tabla, y un ámbito elevado con selección vigente no es <c>cae_app_soporte</c>.
    ///
    /// <para>
    /// Con esa identidad, <c>app_cuenta_tiene_login_externo</c> solo responde sobre las cuentas propias del Tenant
    /// del contexto firmado. Una cuenta de otro Tenant que la RLS deja ver, como la de un Operador CAE externo
    /// delegado, sale sin login externo aunque lo tenga.
    /// </para>
    /// </summary>
    internal async Task<HashSet<Guid>> LeerIdsConLoginExternoAsync(
        IReadOnlyCollection<Guid> usuarioIds, CancellationToken cancellationToken)
    {
        if (usuarioIds.Count == 0) return [];

        if (identidad.Database.IsNpgsql() &&
            await identidad.Database.SqlQueryRaw<string>("SELECT current_user::text AS \"Value\"")
                .SingleAsync(cancellationToken) == "cae_app_soporte")
        {
            var ids = usuarioIds.ToArray();
            return (await identidad.Database.SqlQuery<Guid>(
                $"SELECT id AS \"Value\" FROM unnest({ids}) AS id WHERE public.app_cuenta_tiene_login_externo(id)")
                .ToListAsync(cancellationToken)).ToHashSet();
        }

        return (await identidad.UserLogins.Where(l => usuarioIds.Contains(l.UserId))
            .Select(l => l.UserId).Distinct().ToListAsync(cancellationToken)).ToHashSet();
    }

    /// <summary>
    /// El rol de Identity de cada cuenta del lote, en una sola consulta contra
    /// <c>AspNetUserRoles</c> (P1-I2): la lista de <c>/usuarios</c> llamaba
    /// <c>UserManager.GetRolesAsync</c> una vez por fila, y la página ya no toca
    /// <c>UserManager</c>. Es el rol del Tenant de origen de cada cuenta; para un
    /// Operador CAE externo delegado la página muestra el que ejerce aquí
    /// (<see cref="ObtenerRolesDeOperadoresDelegadosAsync(CancellationToken)"/>). Una
    /// cuenta sin rol no aparece en el diccionario.
    /// </summary>
    public Task<IReadOnlyDictionary<Guid, string>> ObtenerRolesDeCuentasAsync(
        IReadOnlyCollection<Guid> usuarioIds, CancellationToken cancellationToken = default) =>
        puertaAccesoDatos.EjecutarAsync<IReadOnlyDictionary<Guid, string>>(
            async () => await LeerRolesDeCuentasAsync(usuarioIds, cancellationToken), cancellationToken);

    /// <summary>
    /// El cuerpo de <see cref="ObtenerRolesDeCuentasAsync"/>, sin la puerta, para reutilizarlo
    /// desde otra lectura que ya está dentro de ella.
    /// </summary>
    private async Task<Dictionary<Guid, string>> LeerRolesDeCuentasAsync(
        IReadOnlyCollection<Guid> usuarioIds, CancellationToken cancellationToken)
    {
        if (usuarioIds.Count == 0) return new Dictionary<Guid, string>();

        var roles = await (
            from usuarioRol in identidad.UserRoles
            where usuarioIds.Contains(usuarioRol.UserId)
            join rol in identidad.Roles on usuarioRol.RoleId equals rol.Id
            select new { usuarioRol.UserId, rol.Name })
            .ToListAsync(cancellationToken);

        // La invariante es un rol por cuenta; si alguna tuviera dos, se
        // muestra uno de forma estable en vez de fallar la lista entera.
        return roles
            .Where(r => r.Name is not null)
            .GroupBy(r => r.UserId)
            .ToDictionary(g => g.Key, g => g.Select(r => r.Name!).Min(StringComparer.Ordinal)!);
    }

    public Task<IReadOnlyList<ApplicationUser>> ObtenerVisiblesAsync(CancellationToken cancellationToken = default) =>
        puertaAccesoDatos.EjecutarAsync<IReadOnlyList<ApplicationUser>>(async () =>
        {
            if (tenantActual.TenantId is not { } tenantId) return [];

            var rolesDelegados = await ObtenerRolesDeOperadoresDelegadosAsync(tenantId, cancellationToken);

            // Sin seguimiento: si otra persona desactiva la cuenta o cambia su doble factor, el circuito abierto lo ve al releer.
            return await userManager.Users.AsNoTracking()
                .Where(u => u.TenantId == tenantId || rolesDelegados.Keys.Contains(u.Id))
                .OrderBy(u => u.Email)
                .ToListAsync(cancellationToken);
        }, cancellationToken);

    /// <summary>
    /// El rol que <b>ejerce</b> en el tenant activo cada Operador Delegado visible, para la
    /// columna Rol de <c>/usuarios</c>. Es la misma regla, y la misma definición, que la lista de
    /// personas de <c>/delegaciones</c>
    /// (<see cref="TenantsBeneficiariosAutorizados.RolEjercidoEnTenantBeneficiario"/>, decisión
    /// Chris 2026-10-20): la persona del Operador CAE externo tiene en la Empresa gestionada su
    /// perfil de origen cuando hay una Asignación de Operación vigente del Tenant entero de su
    /// organización sobre el tenant activo
    /// (<see cref="TenantsBeneficiariosAutorizados.OperacionesDelTenantEntero"/>); si no —operación
    /// acotada, caducada o ausente, perfil desconocido— se muestra el rol guardado
    /// (<c>AsignacionOperadorDelegado.Rol</c>). Si la delegación es de Soporte TALVEG, siempre
    /// <c>Consulta</c>: una persona de soporte es <c>Administrador</c> en el tenant de plataforma,
    /// pero aquí solo lee, guarde lo que guarde su fila.
    ///
    /// <para>
    /// La etiqueta sirve para presentar el rol. La visibilidad de las cuentas sigue saliendo de
    /// <see cref="OperadoresDelegadosVigentes"/> sin mirar el rol.
    /// </para>
    /// </summary>
    public Task<IReadOnlyDictionary<Guid, string>> ObtenerRolesDeOperadoresDelegadosAsync(CancellationToken cancellationToken = default) =>
        puertaAccesoDatos.EjecutarAsync<IReadOnlyDictionary<Guid, string>>(async () =>
        {
            if (tenantActual.TenantId is not { } tenantId) return new Dictionary<Guid, string>();

            var delegados = await OperadoresDelegadosVigentes(tenantId)
                .Select(o => new { o.UsuarioId, o.OperadorTenantId, o.EsSoporte, o.Rol })
                .Distinct()
                .ToListAsync(cancellationToken);

            if (delegados.Count == 0) return new Dictionary<Guid, string>();

            // Solo las organizaciones que ya tienen personas delegadas aquí: la consulta no
            // enseña qué otros Operadores CAE operan el tenant activo.
            var operadorIds = delegados.Select(d => d.OperadorTenantId).Distinct().ToList();
            var operadoresDelTenantEntero = (await TenantsBeneficiariosAutorizados
                    .OperacionesDelTenantEntero(identidad, identidad, DateTime.UtcNow)
                    .Where(o => o.PropietarioTenantId == tenantId && operadorIds.Contains(o.OperadorTenantId))
                    .Select(o => o.OperadorTenantId)
                    .Distinct()
                    .ToListAsync(cancellationToken))
                .ToHashSet();

            var rolesDeOrigen = await LeerRolesDeCuentasAsync(
                delegados.Select(d => d.UsuarioId).Distinct().ToList(), cancellationToken);

            // Un rol por persona; si dos asignaciones dieran dos, uno estable (mismo criterio
            // que ObtenerRolesDeCuentasAsync) en vez de fallar la lista entera.
            return delegados
                .Select(d => new
                {
                    d.UsuarioId,
                    Rol = TenantsBeneficiariosAutorizados.RolEjercidoEnTenantBeneficiario(
                        d.EsSoporte,
                        operadoresDelTenantEntero.Contains(d.OperadorTenantId),
                        d.Rol,
                        rolesDeOrigen.GetValueOrDefault(d.UsuarioId)),
                })
                .GroupBy(d => d.UsuarioId)
                .ToDictionary(g => g.Key, g => g.Select(d => d.Rol).Min(StringComparer.Ordinal)!);
        }, cancellationToken);

    /// <summary>
    /// Las cuentas del rol visibles en el tenant activo, proyectadas: alimenta los
    /// selectores de gestor/ejecutivo y solo trae lo que estos pintan. El orden se
    /// resuelve en memoria, no en la base, para que el desplegable no dependa de
    /// la intercalación de PostgreSQL.
    /// </summary>
    public virtual Task<IReadOnlyList<CuentaVisibleEnRol>> ObtenerVisiblesEnRolAsync(
        string rol, CancellationToken cancellationToken = default) =>
        puertaAccesoDatos.EjecutarAsync<IReadOnlyList<CuentaVisibleEnRol>>(async () =>
        {
            if (tenantActual.TenantId is not { } tenantId) return [];

            var rolesDelegados = await ObtenerRolesDeOperadoresDelegadosAsync(tenantId, cancellationToken);

            var enRol = await (
                from u in identidad.Users.AsNoTracking()
                join ur in identidad.UserRoles on u.Id equals ur.UserId
                join r in identidad.Roles on ur.RoleId equals r.Id
                where r.Name == rol && (u.TenantId == tenantId || rolesDelegados.Keys.Contains(u.Id))
                select new CuentaVisibleEnRol(u.Id, u.NombreCompleto, u.Email, u.Avatar))
                .ToListAsync(cancellationToken);

            return enRol.OrderBy(u => u.NombreCompleto).ToList();
        }, cancellationToken);

    /// <summary>
    /// Correos del resumen del Tenant propietario. Antes de ceder cada dirección se comprueban
    /// de nuevo la elegibilidad y el estado de la cuenta con el mismo criterio que para Visitas urgentes.
    /// </summary>
    internal async IAsyncEnumerable<string> ObtenerCorreosParaResumenVencimientosAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (tenantActual.TenantId is not { } tenantId) yield break;

        var candidatas = await ObtenerIdsDestinatariosAvisosTenantEnteroAsync(cancellationToken);
        foreach (var id in candidatas.OrderBy(id => id))
        {
            var cuenta = await puertaAccesoDatos.EjecutarAsync(
                () => CuentasDestinatariasAvisosTenantEntero(tenantId).SingleOrDefaultAsync(c => c.Id == id, cancellationToken),
                cancellationToken);
            if (cuenta is not null
                && !ApplicationUser.BloqueoDesactivaLaCuenta(cuenta.FinBloqueo, DateTimeOffset.UtcNow)
                && !string.IsNullOrWhiteSpace(cuenta.Email))
                yield return cuenta.Email;
        }
    }

    /// <summary>Depura los destinatarios del recuento de Visitas justo antes de escribir el aviso.</summary>
    internal Task<IReadOnlyList<Guid>> ObtenerDestinatariosAvisoVisitasUrgentesAsync(CancellationToken cancellationToken) =>
        ObtenerIdsDestinatariosAvisosTenantEnteroAsync(cancellationToken);

    private Task<IReadOnlyList<Guid>> ObtenerIdsDestinatariosAvisosTenantEnteroAsync(CancellationToken cancellationToken) =>
        puertaAccesoDatos.EjecutarAsync<IReadOnlyList<Guid>>(async () =>
        {
            if (tenantActual.TenantId is not { } tenantId) return [];

            var cuentas = await CuentasDestinatariasAvisosTenantEntero(tenantId)
                .Select(c => new { c.Id, c.FinBloqueo })
                .ToListAsync(cancellationToken);

            var ahora = DateTimeOffset.UtcNow;
            return cuentas.Where(c => !ApplicationUser.BloqueoDesactivaLaCuenta(c.FinBloqueo, ahora)).Select(c => c.Id).ToList();
        }, cancellationToken);

    /// <summary>
    /// Para avisos sobre el Tenant propietario entero, el rol único de origen debe ser Administrador o Dirección CAE.
    /// Las cuentas externas requieren una Asignación de Operador Delegado vigente de un Operador CAE externo
    /// con una Asignación de Operación Outbound del Tenant entero vigente y amparada, y ambos Tenants sin suspensión.
    /// </summary>
    private IQueryable<CuentaConRol> CuentasDestinatariasAvisosTenantEntero(Guid tenantId)
    {
        var suspendidos = ((IOperacionesQueryContext)identidad).TenantsSuspendidosIds;
        var operaciones = TenantsBeneficiariosAutorizados.OperacionesDelTenantEntero(identidad, identidad, DateTime.UtcNow)
            .Where(o => o.PropietarioTenantId == tenantId && !suspendidos.Contains(o.PropietarioTenantId)
                        && !suspendidos.Contains(o.OperadorTenantId));
        var externos = OperadoresDelegadosVigentes(tenantId).Where(d => !d.EsSoporte);
        var cuentasVisibles = identidad.Users.AsNoTracking().Where(u => u.TenantId == tenantId
            || (externos.Any(d => d.UsuarioId == u.Id && d.OperadorTenantId == u.TenantId)
                && operaciones.Any(o => o.OperadorTenantId == u.TenantId)));
        return CuentasConRolUnico(cuentasVisibles)
            .Where(c => c.Rol == Roles.Administrador || c.Rol == Roles.DireccionCae);
    }

    internal sealed record DestinatarioInbound(Guid UsuarioId, Guid? ClienteEmpresarialId, string? Correo);

    private sealed class AmbitoEfectivo
    {
        public Guid UsuarioId { get; init; }
        public Guid PropietarioTenantId { get; init; }
        public Guid? ClienteEmpresarialId { get; init; }
    }

    // Cada consulta resuelve la vigencia y el origen de la operación. Las dimensiones diferidas
    // y las carteras acotadas por Cliente empresarial no conceden acceso en ninguna de las dos.
    private static IQueryable<AmbitoEfectivo> AmbitosEfectivos(IQueryable<CarteraBajoOperacionVigente> vigentes) =>
        from v in vigentes
        where v.Cartera.AmbitoRelacionClienteId == null
              && v.Cartera.AmbitoCentroId == null && v.Cartera.AmbitoTrabajadorId == null
              && v.Cartera.AmbitoProyectoId == null
              && v.Operacion.AmbitoCentroId == null && v.Operacion.AmbitoTrabajadorId == null
              && v.Operacion.AmbitoProyectoId == null
        select new AmbitoEfectivo
        {
            UsuarioId = v.Cartera.UsuarioId,
            PropietarioTenantId = v.Operacion.PropietarioTenantId,
            ClienteEmpresarialId = v.Operacion.AmbitoRelacionClienteId,
        };

    // Papel de origen, igual que AlcanceDatosService.ObtenerCarteraAsync. La operación interna
    // no depende de delegaciones. Una dimensión que todavía no se resuelve nunca concede acceso.
    internal static async Task<List<DestinatarioInbound>> DestinatariosInboundAsync(
        Persistence.CaeManagerDbContext datos, Guid tenantTceId, DateTimeOffset instante, Guid? usuarioId,
        CancellationToken cancellationToken)
    {
        var ahora = instante.UtcDateTime;
        var cuentas = datos.Users.AsNoTracking().Where(u => u.TenantId == tenantTceId);
        if (usuarioId is { } id)
            cuentas = cuentas.Where(u => u.Id == id);
        var suspendidos = ((IOperacionesQueryContext)datos).TenantsSuspendidosIds;
        var internas =
            from cartera in datos.AsignacionesCartera
            join operacion in datos.AsignacionesOperacion on cartera.AsignacionOperacionId equals operacion.Id
            where cartera.PropietarioTenantId == tenantTceId && operacion.PropietarioTenantId == tenantTceId
                && operacion.OperadorTenantId == tenantTceId && cartera.OperadorTenantId == tenantTceId
                && !suspendidos.Contains(tenantTceId)
                && operacion.Servicio == TenantsBeneficiariosAutorizados.ServicioDelContexto
                && operacion.Estado == EstadoAsignacion.Vigente && cartera.Estado == EstadoAsignacion.Vigente
                && operacion.VigenciaDesde <= ahora && (operacion.VigenciaHasta == null || ahora < operacion.VigenciaHasta)
                && cartera.VigenciaDesde <= ahora && (cartera.VigenciaHasta == null || ahora < cartera.VigenciaHasta)
            select new CarteraBajoOperacionVigente { Cartera = cartera, Operacion = operacion };
        var candidatas = await (
            from ambito in AmbitosEfectivos(internas)
            join cuenta in CuentasConRolUnico(cuentas, datos) on ambito.UsuarioId equals cuenta.Id
            where cuenta.Rol == Roles.GestorCae
            select new { cuenta.Id, ambito.ClienteEmpresarialId, cuenta.FinBloqueo, cuenta.CorreoConfirmado, cuenta.Email })
            .Distinct().ToListAsync(cancellationToken);
        return candidatas.Where(c => !ApplicationUser.BloqueoDesactivaLaCuenta(c.FinBloqueo, instante))
            .Select(c => new DestinatarioInbound(c.Id, c.ClienteEmpresarialId, c.CorreoConfirmado ? c.Email : null))
            .ToList();
    }

    private IQueryable<CuentaConRol> CuentasConRolUnico(IQueryable<ApplicationUser> cuentas) =>
        CuentasConRolUnico(cuentas, identidad);

    // Una cuenta con más de un rol de Identity no tiene un rol de origen inequívoco.
    private static IQueryable<CuentaConRol> CuentasConRolUnico(
        IQueryable<ApplicationUser> cuentas, Persistence.CaeManagerDbContext datos) =>
        from cuenta in cuentas
        join usuarioRol in datos.UserRoles on cuenta.Id equals usuarioRol.UserId
        join rol in datos.Roles on usuarioRol.RoleId equals rol.Id
        where !datos.UserRoles.Any(otro => otro.UserId == cuenta.Id && otro.RoleId != usuarioRol.RoleId)
        select new CuentaConRol
        {
            Id = cuenta.Id,
            Rol = rol.Name,
            FinBloqueo = cuenta.LockoutEnd,
            Email = cuenta.Email,
            CorreoConfirmado = cuenta.EmailConfirmed,
        };

    private sealed class CuentaConRol
    {
        public Guid Id { get; init; }
        public string? Rol { get; init; }
        // Copia de solo lectura de ApplicationUser.LockoutEnd; otro nombre para no parecer un escritor del bloqueo.
        public DateTimeOffset? FinBloqueo { get; init; }
        public string? Email { get; init; }
        public bool CorreoConfirmado { get; init; }
    }

    /// <summary>
    /// Todas las cuentas visibles en el tenant activo, sea cual sea su rol, proyectadas como
    /// <see cref="ObtenerVisiblesEnRolAsync"/>: las propias y las de un Operador CAE externo con Asignación de
    /// Operador Delegado vigente, el mismo universo que alcanza <see cref="ObtenerAsync"/>. Alimenta un selector
    /// cuya regla decide el servidor: filtrar aquí por el rol de Identity dejaría fuera a quien la regla acepta
    /// por otra vía (el rol guardado de la vía heredada de un Operador CAE externo).
    /// </summary>
    public virtual Task<IReadOnlyList<CuentaVisibleEnRol>> ObtenerCuentasVisiblesAsync(
        CancellationToken cancellationToken = default) =>
        puertaAccesoDatos.EjecutarAsync<IReadOnlyList<CuentaVisibleEnRol>>(async () =>
        {
            if (tenantActual.TenantId is not { } tenantId) return [];

            var rolesDelegados = await ObtenerRolesDeOperadoresDelegadosAsync(tenantId, cancellationToken);

            var cuentas = await identidad.Users.AsNoTracking()
                .Where(u => u.TenantId == tenantId || rolesDelegados.Keys.Contains(u.Id))
                .Select(u => new CuentaVisibleEnRol(u.Id, u.NombreCompleto, u.Email, u.Avatar))
                .ToListAsync(cancellationToken);

            return cuentas.OrderBy(u => u.NombreCompleto).ToList();
        }, cancellationToken);

    /// <summary>
    /// Para revalidar en servidor un Id que llegó de un selector: que la UI
    /// solo ofrezca opciones válidas no impide escribir otro Guid a mano
    /// (hallazgo N-10 de Project-Hydra-Negocio/seguridad/INFORME-AUDITORIA-2.md).
    /// </summary>
    public Task<bool> EsVisibleEnTenantActualAsync(Guid usuarioId, CancellationToken cancellationToken = default) =>
        puertaAccesoDatos.EjecutarAsync(async () =>
        {
            if (tenantActual.TenantId is not { } tenantId) return false;

            var esDelTenant = await userManager.Users
                .AnyAsync(u => u.Id == usuarioId && u.TenantId == tenantId, cancellationToken);

            if (esDelTenant) return true;

            return (await ObtenerRolesDeOperadoresDelegadosAsync(tenantId, cancellationToken)).ContainsKey(usuarioId);
        }, cancellationToken);

    /// <summary>
    /// Nombres de los usuarios pedidos, acotados igual que el resto del directorio:
    /// del tenant activo o con asignación delegada viva sobre él. Un Id que no pase
    /// ese filtro no aparece en el resultado en vez de resolverse igualmente.
    /// </summary>
    public virtual Task<IReadOnlyDictionary<Guid, string>> ObtenerNombresVisiblesAsync(
        IReadOnlyCollection<Guid> usuarioIds, CancellationToken cancellationToken = default) =>
        puertaAccesoDatos.EjecutarAsync<IReadOnlyDictionary<Guid, string>>(async () =>
        {
            if (usuarioIds.Count == 0 || tenantActual.TenantId is not { } tenantId)
                return new Dictionary<Guid, string>();

            var rolesDelegados = await ObtenerRolesDeOperadoresDelegadosAsync(tenantId, cancellationToken);

            var usuarios = await userManager.Users
                .Where(u => usuarioIds.Contains(u.Id) && (u.TenantId == tenantId || rolesDelegados.Keys.Contains(u.Id)))
                .Select(u => new { u.Id, u.NombreCompleto, u.Email })
                .ToListAsync(cancellationToken);

            return usuarios.ToDictionary(
                u => u.Id,
                u => string.IsNullOrWhiteSpace(u.NombreCompleto) ? u.Email ?? "—" : u.NombreCompleto);
        }, cancellationToken);

    /// <summary>
    /// Clave del avatar elegido (<c>CatalogoAvatares</c>) de los usuarios pedidos que
    /// tengan uno, con el mismo acotado que <see cref="ObtenerNombresVisiblesAsync"/>:
    /// quien no es visible desde el tenant activo no aparece, y quien no eligió avatar
    /// tampoco (se pintan sus iniciales).
    /// </summary>
    public virtual Task<IReadOnlyDictionary<Guid, string>> ObtenerAvataresVisiblesAsync(
        IReadOnlyCollection<Guid> usuarioIds, CancellationToken cancellationToken = default) =>
        puertaAccesoDatos.EjecutarAsync<IReadOnlyDictionary<Guid, string>>(async () =>
        {
            if (usuarioIds.Count == 0 || tenantActual.TenantId is not { } tenantId)
                return new Dictionary<Guid, string>();

            var rolesDelegados = await ObtenerRolesDeOperadoresDelegadosAsync(tenantId, cancellationToken);

            var avatares = await userManager.Users
                .Where(u => usuarioIds.Contains(u.Id) && u.Avatar != null
                            && (u.TenantId == tenantId || rolesDelegados.Keys.Contains(u.Id)))
                .Select(u => new { u.Id, u.Avatar })
                .ToListAsync(cancellationToken);

            return avatares.ToDictionary(u => u.Id, u => u.Avatar!);
        }, cancellationToken);

    /// <summary>
    /// Cuántas cuentas <b>propias</b> del tenant activo tiene cada rol, en una
    /// sola consulta.
    ///
    /// <para>
    /// <b>Propias, no visibles.</b> A diferencia del resto del directorio, aquí
    /// los Operadores Delegados quedan fuera a propósito. Su fila en
    /// <c>AspNetUserRoles</c> guarda el rol de su tenant de ORIGEN, que no es el
    /// que ejercen aquí —eso lo decide su cartera, ver
    /// <c>ObtenerRolesDeOperadoresDelegadosAsync</c>— así que contarlos sumaría
    /// un "Administrador" que nadie es en este tenant. La pantalla de Roles
    /// gobierna las cuentas de esta organización; el rol de un delegado no se
    /// gobierna desde aquí.
    /// </para>
    ///
    /// <para>
    /// Sin tenant resuelto devuelve vacío, no todo: mismo fallo cerrado que el
    /// resto de la cadena.
    /// </para>
    /// </summary>
    public Task<IReadOnlyDictionary<string, int>> ContarCuentasPropiasPorRolAsync(
        CancellationToken cancellationToken = default) =>
        puertaAccesoDatos.EjecutarAsync<IReadOnlyDictionary<string, int>>(async () =>
        {
            if (tenantActual.TenantId is not { } tenantId) return new Dictionary<string, int>();

            // Una agregación en servidor, no seis materializaciones globales
            // seguidas de un recuento en memoria: el coste deja de crecer con
            // el número total de usuarios del SaaS.
            var porRol = await (
                from usuario in identidad.Users
                where usuario.TenantId == tenantId
                join usuarioRol in identidad.UserRoles on usuario.Id equals usuarioRol.UserId
                join rol in identidad.Roles on usuarioRol.RoleId equals rol.Id
                group usuario by rol.Name into grupo
                select new { Rol = grupo.Key, Cantidad = grupo.Count() })
                .ToListAsync(cancellationToken);

            return porRol
                .Where(x => x.Rol is not null)
                .ToDictionary(x => x.Rol!, x => x.Cantidad, StringComparer.Ordinal);
        }, cancellationToken);

    /// <summary>
    /// Cuentas propias del tenant activo que todavía no tienen ningún rol — la
    /// sala de espera de <c>/roles</c>: cuentas dadas de alta sin rol (el SSO ya
    /// no crea cuentas, D-3).
    ///
    /// <para>
    /// Propias por el mismo motivo que <see cref="ContarCuentasPropiasPorRolAsync"/>,
    /// y con un peso añadido: de esta lista sale una <b>escritura</b>. Ofrecer
    /// ahí la cuenta de otra organización sería ofrecer el botón que le cambia
    /// el rol.
    /// </para>
    ///
    /// <para>
    /// La ausencia de rol se resuelve con un <c>NOT EXISTS</c> en servidor. La
    /// versión anterior traía todos los usuarios del sistema y preguntaba por
    /// los roles de cada uno, uno a uno.
    /// </para>
    /// </summary>
    public Task<IReadOnlyList<CuentaPropiaSinRol>> ObtenerCuentasPropiasSinRolAsync(
        CancellationToken cancellationToken = default) =>
        puertaAccesoDatos.EjecutarAsync<IReadOnlyList<CuentaPropiaSinRol>>(async () =>
        {
            if (tenantActual.TenantId is not { } tenantId) return [];

            return await identidad.Users
                .AsNoTracking()
                .Where(u => u.TenantId == tenantId && !identidad.UserRoles.Any(ur => ur.UserId == u.Id))
                .OrderBy(u => u.FechaCreacion)
                .Select(u => new CuentaPropiaSinRol(u.Id, u.Email, u.NombreCompleto, u.FechaCreacion,
                    VersionCuenta.DesdeSello(u.ConcurrencyStamp)))
                .ToListAsync(cancellationToken);
        }, cancellationToken);

    /// <summary>
    /// Si la cuenta pertenece al tenant activo. <b>No</b> es lo mismo que
    /// <see cref="EsVisibleEnTenantActualAsync"/>, y la diferencia es la que
    /// separa leer de mandar: ese predicado da por buenos también a los
    /// Operadores Delegados, que se ven desde aquí pero cuya cuenta pertenece a
    /// otra organización y cuyo rol se gobierna allí. Toda operación que
    /// MODIFIQUE una cuenta tiene que preguntar por esta, no por aquella.
    /// </summary>
    public Task<bool> EsCuentaPropiaDelTenantActualAsync(
        Guid usuarioId, CancellationToken cancellationToken = default) =>
        puertaAccesoDatos.EjecutarAsync(async () =>
            tenantActual.TenantId is { } tenantId
            && await identidad.Users.AnyAsync(
                u => u.Id == usuarioId && u.TenantId == tenantId, cancellationToken));

    /// <summary>
    /// La cartera vigente de cada usuario <b>sobre el tenant activo</b>, para
    /// que la lista de usuarios pueda decir qué alcanza cada cuenta. Un Gestor
    /// CAE sin Asignación de Cartera vigente no ve absolutamente nada —y es
    /// correcto que así sea—, pero hasta ahora su fila era indistinguible de la
    /// de un gestor con cartera, que es justo la pregunta que se hace quien
    /// abre esa pantalla.
    ///
    /// <para>
    /// <b>Filtro de posición</b> (ADR-011 § 2.7, endurecimiento E1). Los dos
    /// catálogos de asignación están fuera del filtro global de tenant, así que
    /// la acotación es explícita y de dos mitades, las mismas que impone
    /// <c>AlcanceDatosService</c>:
    /// <list type="bullet">
    /// <item><b>Propietario</b>: solo carteras cuyo <c>PropietarioTenantId</c>
    /// es el tenant activo. Quien llama es Administrador o Dirección CAE de ese
    /// tenant, es decir, ocupa la posición de propietario de esos datos y puede
    /// saber quién opera sobre ellos.</item>
    /// <item><b>Operador</b>: la operación que ampara cada cartera tiene que
    /// estar operada por el tenant de ORIGEN del usuario de esa cartera. Es el
    /// mismo invariante que documenta
    /// <c>IDirectorioUsuariosService.ObtenerTenantDeUsuarioAsync</c>, aplicado
    /// aquí a cada fila en vez de al llamante: sin él, una cartera mal formada
    /// cuyo propietario casara con el tenant activo contaría como alcance de
    /// alguien que no ocupa esa posición.</item>
    /// </list>
    /// A diferencia de <c>AlcanceDatosService</c>, el operador no sale del claim
    /// de sesión —que es el de quien mira— sino del tenant de cada usuario
    /// listado, porque aquí la pregunta es por el alcance de OTROS.
    /// </para>
    ///
    /// <para>
    /// Vigencia en los dos niveles: una cartera viva bajo una operación cerrada
    /// o caducada no concede nada, y el cierre en cascada puede no haber
    /// corrido todavía si la operación venció por fecha.
    /// </para>
    ///
    /// <para>
    /// Un usuario sin ninguna cartera vigente no aparece en el diccionario. La
    /// ausencia significa alcance cero, no falta de resolución: es una consulta
    /// única sobre todo el tenant, no una por usuario.
    /// </para>
    /// </summary>
    public Task<IReadOnlyDictionary<Guid, CarteraDeUsuario>> ObtenerCarterasVigentesAsync(
        CancellationToken cancellationToken = default) =>
        puertaAccesoDatos.EjecutarAsync<IReadOnlyDictionary<Guid, CarteraDeUsuario>>(async () =>
        {
            if (tenantActual.TenantId is not { } propietarioTenantId)
                return new Dictionary<Guid, CarteraDeUsuario>();

            var ahora = DateTime.UtcNow;

            var ambitos = await (
                from cartera in identidad.AsignacionesCartera
                where cartera.PropietarioTenantId == propietarioTenantId
                      && cartera.Estado == EstadoAsignacion.Vigente
                      // Defensa en profundidad (D-7): ver AlcanceDatosService; una cartera no cerrada por Cliente
                      // empresarial no concede nada.
                      && cartera.AmbitoRelacionClienteId == null
                      && cartera.VigenciaDesde <= ahora
                      && (cartera.VigenciaHasta == null || ahora < cartera.VigenciaHasta)
                // Con el mismo amparo de la DelegacionTenant de origen que AlcanceDatosService.ObtenerCarteraAsync.
                join operacion in identidad.AsignacionesOperacion.AmparadasPorSuOrigen(identidad.DelegacionesTenant, ahora)
                    on cartera.AsignacionOperacionId equals operacion.Id
                where operacion.Estado == EstadoAsignacion.Vigente
                      // El mismo filtro de servicio que AlcanceDatosService.ObtenerCarteraAsync (B-02a).
                      && operacion.Servicio == TenantsBeneficiariosAutorizados.ServicioDelContexto
                      && operacion.VigenciaDesde <= ahora
                      && (operacion.VigenciaHasta == null || ahora < operacion.VigenciaHasta)
                join usuario in identidad.Users on cartera.UsuarioId equals usuario.Id
                where operacion.OperadorTenantId == usuario.TenantId
                select new
                {
                    cartera.UsuarioId,
                    Operacion = operacion.AmbitoRelacionClienteId,
                    DimensionDiferida = cartera.AmbitoCentroId != null || cartera.AmbitoTrabajadorId != null
                                        || cartera.AmbitoProyectoId != null || operacion.AmbitoCentroId != null
                                        || operacion.AmbitoTrabajadorId != null || operacion.AmbitoProyectoId != null
                })
                .Distinct()
                .ToListAsync(cancellationToken);

            // Mismo ámbito efectivo que AlcanceDatosService: la cartera es siempre el Tenant entero (D-7), así que
            // el ámbito efectivo es el de su operación. Una cartera universal bajo una operación acotada a un
            // Cliente empresarial no se pinta como toda la operación; una dimensión diferida no concede nada.
            var efectivos = ambitos
                .Where(a => !a.DimensionDiferida)
                .Select(a => new { a.UsuarioId, Ambito = a.Operacion });

            return efectivos
                .GroupBy(a => a.UsuarioId)
                .ToDictionary(
                    grupo => grupo.Key,
                    grupo => new CarteraDeUsuario(
                        // Ámbito sin dimensión ninguna: toda la operación de
                        // ESTE tenant, nunca más allá — ver AmbitoAsignacion.
                        EsUniversal: grupo.Any(a => a.Ambito is null),
                        ClienteIds: grupo
                            .Where(a => a.Ambito is not null)
                            .Select(a => a.Ambito!.Value)
                            .Distinct()
                            .ToList()));
        }, cancellationToken);

    /// <summary>
    /// Las Empresas gestionadas (Tenants beneficiarios) que cada persona del Operador CAE
    /// alcanza por sus Asignaciones de Cartera vigentes bajo Asignaciones de Operación
    /// vigentes de su organización: la otra mitad del «Ámbito efectivo» de
    /// <c>/usuarios</c>. <see cref="ObtenerCarterasVigentesAsync"/> solo mira las carteras
    /// cuyo propietario es el Tenant activo, así que, mirada desde el Operador CAE externo,
    /// una Gestora CAE con cinco Empresas gestionadas salía «Sin cartera» mientras su
    /// Mi trabajo decía «Mi cartera · 5 empresas».
    ///
    /// <para>
    /// Parte del mismo predicado que Mi trabajo y el selector
    /// (<see cref="TenantsBeneficiariosAutorizados.CarterasPorOperacionDeLaOrganizacion"/>), con la
    /// única diferencia de las exclusiones del párrafo siguiente,
    /// en la posición de operador de <see cref="CaeManager.Application.Operaciones.IOperacionesQueryContext"/>
    /// y de la RLS de los dos catálogos: <c>OperadorTenantId</c> = Tenant de origen de quien
    /// mira. Solo responde cuando el Tenant activo ES ese origen —quien mira está en su
    /// propia organización y las personas listadas son de ella—; dentro de un Tenant
    /// beneficiario devuelve vacío, para no revelar a su propietario qué otras Empresas
    /// opera el Operador CAE. Solo cuenta personas cuyo Tenant es ese origen.
    /// </para>
    ///
    /// <para>
    /// Es el ámbito <b>efectivo</b>, no solo el acceso: como en <see cref="ObtenerCarterasVigentesAsync"/> y
    /// <c>AlcanceDatosService</c>, una cartera cerrada por Cliente empresarial o con una dimensión diferida
    /// (Centro, Trabajador, Proyecto, en la cartera o en su operación) no concede nada y no se cuenta; una
    /// operación acotada a un Cliente empresarial se cuenta marcada como <c>Parcial</c>.
    /// </para>
    ///
    /// <para>
    /// Devuelve también las Empresas gestionadas que la organización opera <b>enteras</b>
    /// (<see cref="TenantsBeneficiariosAutorizados.OperacionesDelTenantEnteroDeLaOrganizacion"/>): es lo que
    /// alcanza sin cartera un Coordinador CAE (decisión Chris 2026-10-20, <c>AlcanceDatosService</c> le da
    /// alcance universal en ellas) y lo que cuentan su selector y su Mi trabajo.
    /// </para>
    /// </summary>
    public Task<EmpresasGestionadasDeLaOrganizacion> ObtenerEmpresasGestionadasAsync(
        CancellationToken cancellationToken = default) =>
        puertaAccesoDatos.EjecutarAsync(async () =>
        {
            if (tenantActual.TenantId is not { } tenantId
                || await usuarioActual.ObtenerTenantOrigenIdAsync() != tenantId)
                return EmpresasGestionadasDeLaOrganizacion.Ninguna;

            var ahora = DateTime.UtcNow;

            var porCartera = await (
                from v in AmbitosEfectivos(TenantsBeneficiariosAutorizados.CarterasPorOperacionDeLaOrganizacion(identidad, identidad, tenantId, ahora))
                join usuario in identidad.Users on v.UsuarioId equals usuario.Id
                where usuario.TenantId == tenantId
                join tenant in identidad.Tenants on v.PropietarioTenantId equals tenant.Id
                select new
                {
                    v.UsuarioId,
                    TenantId = tenant.Id,
                    tenant.Nombre,
                    Parcial = v.ClienteEmpresarialId != null,
                })
                .Distinct()
                .ToListAsync(cancellationToken);

            var delTenantEntero = await (
                from operacion in TenantsBeneficiariosAutorizados.OperacionesDelTenantEnteroDeLaOrganizacion(identidad, identidad, tenantId, ahora)
                join tenant in identidad.Tenants on operacion.PropietarioTenantId equals tenant.Id
                select new { TenantId = tenant.Id, tenant.Nombre })
                .Distinct()
                .ToListAsync(cancellationToken);

            return new EmpresasGestionadasDeLaOrganizacion(
                delTenantEntero
                    .Select(t => new EmpresaGestionada(t.TenantId, t.Nombre, Parcial: false))
                    .OrderBy(e => e.Nombre, StringComparer.CurrentCulture)
                    .ToList(),
                porCartera
                    .GroupBy(f => f.UsuarioId)
                    .ToDictionary(
                        grupo => grupo.Key,
                        grupo => (IReadOnlyList<EmpresaGestionada>)grupo
                            // Una Empresa gestionada con una cartera entera y otra acotada es entera.
                            .GroupBy(f => new { f.TenantId, f.Nombre })
                            .Select(t => new EmpresaGestionada(t.Key.TenantId, t.Key.Nombre, Parcial: t.All(f => f.Parcial)))
                            .OrderBy(e => e.Nombre, StringComparer.CurrentCulture)
                            .ToList()));
        }, cancellationToken);

    /// <summary>
    /// Lectura sin rastreo, a propósito: el <c>DbContext</c> del circuito puede tener
    /// la cuenta rastreada desde que <c>/usuarios</c> pintó la lista, y el mapa de
    /// identidad devolvería su <c>LockoutEnd</c> de entonces — una cuenta desactivada
    /// después seguiría pareciendo activa (ver <c>GestionCuentasUsuarioIdentity.CargarEnFrescoAsync</c>).
    ///
    /// <para>
    /// El rol que este destino devuelve para un Operador CAE externo es el guardado en su
    /// Asignación de Operador Delegado desde SU Tenant sobre el activo, no el de Identity
    /// —que es el de su organización—, con el mismo filtro de vigencia que
    /// <see cref="ObtenerRolesDeOperadoresDelegadosAsync(Guid, CancellationToken)"/> y la misma
    /// terna que exige <c>AsignacionesOperativasWriter</c>: propietario, operador y usuario.
    /// No es el rol que ejerce y enseña la columna Rol de <c>/usuarios</c>
    /// (<see cref="ObtenerRolesDeOperadoresDelegadosAsync(CancellationToken)"/>, decisión Chris
    /// 2026-10-20): ese solo cambió la etiqueta; alinear aquí la validación del destino de una
    /// cartera sería un cambio de permisos y queda fuera.
    /// </para>
    ///
    /// <para>
    /// Su perfil de origen viaja aparte (<c>PerfilDeOrigen</c>), leído de <c>AspNetUserRoles</c> en la misma
    /// sentencia que sus delegaciones vigentes (<see cref="AccesosDelDestino"/>). El Soporte TALVEG no lo
    /// lleva, por el mismo motivo que <c>RolEjercidoEnTenantBeneficiario</c>: nunca sube a su perfil de origen.
    /// Que sea una sola sentencia cubre la revocación por construcción: una delegación de Soporte que se revoca
    /// a la vez se ve entera, y no hay perfil, o no se ve, y no hay fila; no cabe leer el perfil tras dejar de verla.
    /// </para>
    /// </summary>
    public Task<CaeManager.Application.Clientes.DestinoCartera?> ObtenerAsync(
        Guid usuarioId, CancellationToken cancellationToken = default) =>
        puertaAccesoDatos.EjecutarAsync<CaeManager.Application.Clientes.DestinoCartera?>(async () =>
        {
            if (tenantActual.TenantId is not { } tenantId) return null;

            var cuenta = await identidad.Users
                .AsNoTracking()
                .Where(u => u.Id == usuarioId)
                .Select(u => new { u.TenantId, u.LockoutEnd, u.CoordinadorUsuarioId })
                .FirstOrDefaultAsync(cancellationToken);

            if (cuenta is null) return null;

            var activa = !ApplicationUser.BloqueoDesactivaLaCuenta(cuenta.LockoutEnd, DateTimeOffset.UtcNow);

            if (cuenta.TenantId == tenantId)
                return new(activa, await LeerRolUnicoAsync(usuarioId, cancellationToken), cuenta.CoordinadorUsuarioId, EsOperadorDelegado: false, cuenta.TenantId);

            // Sin delegación vigente la cuenta no es alcanzable desde aquí: null, no
            // "inactiva" ni "sin rol", para no revelar nada de una cuenta ajena.
            return CaeManager.Application.Clientes.DestinoCartera.DeOperadorDelegado(
                activa, cuenta.CoordinadorUsuarioId, cuenta.TenantId,
                await AccesosDelDestino(identidad, tenantId, usuarioId).ToListAsync(cancellationToken));
        }, cancellationToken);

    /// <summary>
    /// Las delegaciones vigentes de la cuenta sobre el Tenant indicado, de cualquier Operador CAE externo, con su
    /// perfil de origen en la misma sentencia y solo en las que no son de Soporte. Una fila por delegación y rol.
    /// </summary>
    public static IQueryable<CaeManager.Application.Clientes.AccesoDelDestino> AccesosDelDestino(
        Persistence.CaeManagerDbContext contexto, Guid tenantId, Guid usuarioId) =>
        from delegado in OperadoresDelegadosVigentes(contexto, tenantId)
        where delegado.UsuarioId == usuarioId
        from perfil in (
            from usuarioRol in contexto.UserRoles
            join rol in contexto.Roles on usuarioRol.RoleId equals rol.Id
            where usuarioRol.UserId == usuarioId && !delegado.EsSoporte
            select rol.Name).DefaultIfEmpty()
        select new CaeManager.Application.Clientes.AccesoDelDestino(
            delegado.OperadorTenantId, delegado.Rol, delegado.EsSoporte, perfil);

    private async Task<string?> LeerRolUnicoAsync(Guid usuarioId, CancellationToken cancellationToken)
    {
        var roles = await (
            from usuarioRol in identidad.UserRoles
            where usuarioRol.UserId == usuarioId
            join rol in identidad.Roles on usuarioRol.RoleId equals rol.Id
            select rol.Name)
            .ToListAsync(cancellationToken);

        return roles.Count == 1 ? roles[0] : null;
    }

    private async Task<Dictionary<Guid, string>> ObtenerRolesDeOperadoresDelegadosAsync(Guid tenantId, CancellationToken cancellationToken) =>
        await OperadoresDelegadosVigentes(tenantId)
            .Select(o => new { o.UsuarioId, o.Rol })
            .Distinct()
            .ToDictionaryAsync(x => x.UsuarioId, x => x.Rol, cancellationToken);

    /// <summary>
    /// Asignaciones de Operador Delegado vigentes sobre <paramref name="tenantId"/>, con el
    /// Tenant del Operador CAE externo del que vienen. Una sola definición de "vigente"
    /// para la lista de <c>/usuarios</c> y para el destino de una cartera.
    /// </summary>
    private IQueryable<OperadorDelegadoVigente> OperadoresDelegadosVigentes(Guid tenantId) =>
        OperadoresDelegadosVigentes(dbContext, tenantId);

    // Activa y no caducada — ver DelegacionTenant.EstaVigente.
    private static IQueryable<OperadorDelegadoVigente> OperadoresDelegadosVigentes(ITenantsQueryContext contexto, Guid tenantId) =>
        from fila in TenantsBeneficiariosAutorizados.AsignacionesHeredadasQueRigen(contexto)
        where fila.Concesion.Activa && fila.Concesion.TenantClienteId == tenantId
              && (fila.Concesion.ExpiraEnUtc == null || fila.Concesion.ExpiraEnUtc > DateTime.UtcNow)
        select new OperadorDelegadoVigente
        {
            UsuarioId = fila.Asignacion.UsuarioId,
            OperadorTenantId = fila.Concesion.TenantConsultoraId,
            EsSoporte = fila.Concesion.Proposito == CaeManager.Domain.Tenants.PropositoDelegacion.Soporte,
            Rol = fila.Asignacion.Rol,
        };

    private sealed class OperadorDelegadoVigente
    {
        public Guid UsuarioId { get; init; }
        public Guid OperadorTenantId { get; init; }
        public bool EsSoporte { get; init; }
        public string Rol { get; init; } = string.Empty;
    }
}

/// <summary>
/// Lo que una persona alcanza dentro de un tenant por sus Asignaciones de
/// Cartera vigentes. <c>EsUniversal</c> no significa "todo el sistema": es todo
/// el ámbito operativo de esa asignación dentro de su terna (propietario,
/// servicio, asignación) — ver <c>AmbitoAsignacion</c>.
/// </summary>
public record CarteraDeUsuario(bool EsUniversal, IReadOnlyList<Guid> ClienteIds);

/// <summary>
/// Una Empresa gestionada (Tenant beneficiario) que alcanza una persona del Operador CAE. <c>Parcial</c>: solo
/// por una operación acotada a un Cliente empresarial, no el Tenant beneficiario entero.
/// </summary>
public record EmpresaGestionada(Guid TenantBeneficiarioId, string Nombre, bool Parcial);

/// <summary>
/// Las Empresas gestionadas del Operador CAE que se mira en <c>/usuarios</c>: las que opera enteras (lo que
/// alcanza un Coordinador CAE sin cartera) y las de la Asignación de Cartera vigente de cada persona.
/// </summary>
public record EmpresasGestionadasDeLaOrganizacion(
    IReadOnlyList<EmpresaGestionada> DelTenantEntero,
    IReadOnlyDictionary<Guid, IReadOnlyList<EmpresaGestionada>> PorCartera)
{
    public static readonly EmpresasGestionadasDeLaOrganizacion Ninguna = new([], new Dictionary<Guid, IReadOnlyList<EmpresaGestionada>>());
}
