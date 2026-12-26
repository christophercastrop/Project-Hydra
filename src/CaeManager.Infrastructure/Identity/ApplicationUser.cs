using CaeManager.Domain.Auditoria;
using Microsoft.AspNetCore.Identity;

namespace CaeManager.Infrastructure.Identity;

/// <summary>Usuario interno de CAE Manager. Extiende Identity solo con lo que ya se necesita en Fase 0.</summary>
public class ApplicationUser : IdentityUser<Guid>, IAccionAuditoriaPropia
{
    public string NombreCompleto { get; set; } = string.Empty;
    public TemaPreferido Tema { get; set; } = TemaPreferido.Sistema;

    /// <summary>
    /// Idioma de la interfaz de esta cuenta: la fuente canónica de la
    /// preferencia. La cookie de cultura (<c>.AspNetCore.Culture</c>) es solo
    /// su proyección en un navegador concreto — se reescribe desde aquí en
    /// cada inicio de sesión (local, 2FA y Microsoft) y al cambiarla desde el
    /// selector, así que borrar cookies o entrar desde otro dispositivo no
    /// pierde la preferencia. Cambiar de Tenant no la cambia.
    /// </summary>
    public IdiomaPreferido Idioma { get; set; } = IdiomaPreferido.Espanol;

    /// <summary>
    /// Clave del avatar elegido en <c>CatalogoAvatares</c> (<c>zorro-verde</c>), o
    /// <c>null</c> si la persona no eligió ninguno y se pintan sus iniciales. Es de la
    /// cuenta, como <see cref="Idioma"/>: cambiar de Tenant no lo cambia. Solo lo
    /// escribe su dueño (<c>ElegirAvatarPropioCommand</c>).
    /// </summary>
    public string? Avatar { get; set; }

    /// <summary>
    /// Solo relevante para el rol GestorCae — el CoordinadorCae al que
    /// reporta (ver Roles.cs y IAlcanceDatosService). Un GestorCae sin
    /// coordinador asignado solo es visible para Administrador/DireccionCae
    /// hasta que se le asigne uno. Guid suelto (sin navegación EF) — mismo
    /// patrón que EntidadBase.EliminadoPorUsuarioId, porque Identity no
    /// tiene FK real hacia sí mismo por conveniencia de migraciones.
    /// </summary>
    public Guid? CoordinadorUsuarioId { get; set; }

    /// <summary>
    /// Solo relevante para el rol Cliente — la Empresa contraparte
    /// (CaeManager.Domain.Empresas.Empresa) que este usuario representa.
    /// Se vincula por CIF al crear el usuario (ver Usuarios.razor,
    /// BuscarEmpresaPorCifQuery). Nombre físico "ClienteId" conservado por
    /// ahora (F4.2a cambió la semántica, no la columna); un rename físico se
    /// evalúa aparte si hace falta. Antes de F4.2a
    /// apuntaba a la tabla legacy <c>Clientes</c> — ya retirada de este
    /// flujo, ver Project-Hydra-Negocio/tecnico/f4-diseno-fisico-relacionempresarial-2026-08-26.md. Un
    /// usuario Cliente sin ClienteId no ve ningún dato (alcance vacío, no
    /// alcance total) — nunca se interpreta null aquí como "sin
    /// restricción", a diferencia del resto de roles.
    /// </summary>
    public Guid? ClienteId { get; set; }

    /// <summary>
    /// True cuando un Administrador acaba de crear este usuario con una
    /// contraseña temporal (ver Usuarios.razor.cs) y todavía no la ha
    /// cambiado por una propia. Se comprueba tras cada inicio de sesión
    /// (ver Login.razor) y se hace cumplir en cada navegación desde
    /// MainLayout — nunca se marca en true para el Administrador inicial
    /// (IdentitySeeder) ni para los usuarios de DatosPruebaSeeder, porque
    /// ambos usan una contraseña conocida y elegida deliberadamente, no una
    /// temporal de un tercero.
    /// </summary>
    public bool DebeCambiarContrasena { get; set; }

    /// <summary>
    /// Cuándo se creó la cuenta — Identity no trae esto de serie. Usado para
    /// ordenar la lista de "Pendientes de asignar" (ver Roles.razor): un
    /// usuario sin ningún rol asignado (por ejemplo, dado de alta sin rol y que
    /// ya entró con Microsoft, ver IdentityEndpointsExtensions) queda ahí hasta
    /// que un Administrador le asigna uno.
    /// </summary>
    public DateTime FechaCreacion { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Cuándo se dio de baja la cuenta (<see cref="Desactivar"/>); null mientras esté activa.
    /// De aquí cuentan los 12 meses de conservación tras la baja (decisión de 2026-10-31).
    /// Repetir la baja no reinicia el plazo, y <see cref="Reactivar"/> lo anula.
    /// </summary>
    public DateTime? FechaBajaUtc { get; private set; }

    /// <summary>
    /// Tenant al que pertenece este usuario (ver Project-Hydra-Negocio/tecnico/docs/MULTITENANCY.md § 8,
    /// Tenant Resolution Strategy — se estampa como claim de sesión al
    /// autenticar, ver TenantClaimsPrincipalFactory). Todo usuario nuevo
    /// debe crearse con un TenantId explícito (Etapa 3 de
    /// Project-Hydra-Negocio/tecnico/PLAN-MIGRACION-MULTITENANT.md — cierre). Sin filtro global aplicado
    /// a esta tabla (a diferencia del resto del dominio): el login necesita
    /// poder resolver el usuario, y por tanto su tenant, antes de conocerlo.
    /// <c>NormalizedUserName</c>/<c>NormalizedEmail</c> se mantienen únicos
    /// globalmente en v1 (no por tenant) — limitación aceptada mientras la
    /// resolución de tenant sea por claim y no por subdominio.
    /// </summary>
    public Guid TenantId { get; set; }

    /// <summary>
    /// Última interacción autenticada con la plataforma, en cualquier
    /// pantalla — no solo el Home (Project-Hydra-Negocio/tecnico/docs/blueprints/OPERATIONAL-HOME.md § 6,
    /// DDL-068). La escribe <c>ActividadUsuarioService</c> desde MainLayout
    /// en cada navegación, con un throttle de un minuto para no escribir en
    /// cada clic. Alimenta el resumen de ausencia: null significa "nunca
    /// tuvo actividad registrada todavía" (usuario recién creado).
    /// </summary>
    public DateTime? UltimaActividadUtc { get; set; }

    /// <summary>
    /// DEC-36 (REC-099): «Administrador del Tenant propietario, mediante
    /// permiso específico; no los gestores ordinarios por defecto». El rol
    /// Administrador es necesario pero no suficiente para consultar el
    /// rastro de acceso a documentos sensibles
    /// (<c>Domain.Auditoria.RegistroAccesoDocumentoSensible</c>) — hace
    /// falta además este permiso, concedido explícitamente por otro
    /// Administrador (ver <c>Usuarios.razor.cs</c>). Empieza en <c>false</c>
    /// para todo usuario nuevo, incluido un Administrador recién creado:
    /// nadie hereda esta consulta solo por el rol. Viaja como claim de
    /// sesión (ver <c>TenantClaimsPrincipalFactory</c>), mismo criterio que
    /// <see cref="DebeCambiarContrasena"/>, para que la política de
    /// autorización no dependa de una consulta a base en cada petición.
    /// </summary>
    public bool PermisoConsultarAccesoDocumentosSensibles { get; set; }

    /// <summary>
    /// «Cuenta desactivada» tal como la deja <c>Desactivar</c> en Usuarios:
    /// <c>LockoutEnd</c> indefinido (<see cref="DateTimeOffset.MaxValue"/>). Se
    /// decide por «más de un año en el futuro» y no por <c>IsLockedOut</c>
    /// a secas, a propósito: el bloqueo temporal por intentos fallidos
    /// (15 minutos, ver IdentityOptions.Lockout) también es un
    /// <c>LockoutEnd</c> vigente, y si tumbara sesiones ya abiertas cualquiera
    /// que conociera un correo podría expulsar a esa persona con cinco
    /// contraseñas erróneas. Solo la desactivación deliberada corta sesiones.
    /// </summary>
    public bool EstaDesactivada(DateTimeOffset ahora) => BloqueoDesactivaLaCuenta(LockoutEnd, ahora);

    /// <summary>
    /// El criterio de <see cref="EstaDesactivada"/> sobre el dato suelto, para las
    /// lecturas que proyectan <c>LockoutEnd</c> sin materializar la cuenta.
    /// </summary>
    public static bool BloqueoDesactivaLaCuenta(DateTimeOffset? finDeBloqueo, DateTimeOffset ahora) =>
        finDeBloqueo is { } fin && fin > ahora.Add(UmbralDeCuentaDesactivada);

    /// <summary>
    /// Bloqueada unos minutos por intentos fallidos (contraseña o código de verificación) (<c>IdentityOptions.Lockout</c>): hay un bloqueo vigente
    /// y no es una desactivación. Excluye <see cref="EstaDesactivada"/>.
    /// </summary>
    public bool EstaBloqueadaTemporalmente(DateTimeOffset ahora) => LockoutEnd > ahora && !EstaDesactivada(ahora);

    /// <summary>
    /// Instante de la última reactivación: una clave de API de esta cuenta solo vale si se
    /// emitió después. Lo que el stamp nuevo hace con las cookies, también con la clave que
    /// se emitiera mientras la cuenta estaba desactivada (ver <see cref="AdmiteClaveEmitidaEn"/>).
    /// </summary>
    public DateTime? ClavesApiValidasDesdeUtc { get; private set; }

    /// <summary>
    /// ¿Una clave de API emitida por esta cuenta en <paramref name="emitidaEnUtc"/> sigue
    /// respaldada por ella? No si la cuenta está desactivada, ni si se reactivó después de
    /// emitirla: desactivar invalida la clave para siempre
    /// (decisión del 2026-10-28; OWASP ASVS 4.0.3 V4.1.3 y V4.1.5). El bloqueo temporal por
    /// intentos fallidos no la corta, por el mismo motivo que no corta sesiones.
    /// Recibe los datos y no la cuenta porque al autenticar la clave la fila no se puede
    /// leer: es de otro Tenant y solo llegan estos dos valores
    /// (<c>app_estado_cuenta_emisora</c>).
    /// </summary>
    public static bool AdmiteClaveEmitidaEn(
        DateTimeOffset? finBloqueo, DateTime? clavesApiValidasDesdeUtc, DateTime emitidaEnUtc, DateTimeOffset ahora) =>
        !BloqueoDesactivaLaCuenta(finBloqueo, ahora)
        && (clavesApiValidasDesdeUtc is null || clavesApiValidasDesdeUtc < emitidaEnUtc);

    /// <summary>
    /// Lo que <see cref="Desactivar"/> escribe en <c>LockoutEnd</c>. Con
    /// <see cref="EstaDesactivada"/> forma un par: cambiar uno sin el otro
    /// dejaría cuentas desactivadas que ya no lo parecen.
    /// </summary>
    public static readonly DateTimeOffset FinDeBloqueoDeCuentaDesactivada = DateTimeOffset.MaxValue;

    /// <summary>
    /// Desactiva la cuenta: bloqueo indefinido <b>y</b> security stamp nuevo, en
    /// la misma escritura que persista quien llame (un solo <c>UpdateAsync</c>).
    /// El bloqueo impide entrar y, con <see cref="EstaDesactivada"/>, corta las
    /// sesiones abiertas; el stamp es lo que impide que <see cref="Reactivar"/>
    /// devuelva la vida a una cookie o a un token de extensión emitidos antes
    /// (con solo el bloqueo, quitarlo resucitaba lo anterior). Juntos en un
    /// método para que ninguna pantalla pueda hacer una mitad sin la otra.
    /// </summary>
    public void Desactivar()
    {
        LockoutEnabled = true;
        LockoutEnd = FinDeBloqueoDeCuentaDesactivada;
        FechaBajaUtc ??= DateTime.UtcNow;
        SecurityStamp = Guid.NewGuid().ToString();
    }

    /// <summary>
    /// Security stamp nuevo, en la misma escritura que persista quien llame. Lo usa el
    /// cambio de rol (SEG-1, auditoría 2026-10-29): Identity no rota el sello al añadir
    /// o quitar roles, y la cookie y el circuito abiertos conservaban el rol anterior.
    /// Con el sello nuevo, su próxima revalidación los da por caducados.
    /// </summary>
    public void RotarSelloDeSeguridad() => SecurityStamp = Guid.NewGuid().ToString();

    /// <summary>
    /// Deshace <see cref="Desactivar"/>; sobre una cuenta que no está desactivada no hace nada, tampoco levantar un
    /// bloqueo temporal: eso es <see cref="LevantarBloqueoTemporal"/>, con su autorización y su fila de auditoría.
    /// No toca el security stamp: el que rotó en
    /// <see cref="Desactivar"/> sigue manteniendo muertas las sesiones anteriores.
    /// Fecha <see cref="ClavesApiValidasDesdeUtc"/>, que
    /// mantiene muertas las claves de API emitidas antes de este momento, incluida la que
    /// una sesión aún abierta emitiera con la cuenta ya desactivada.
    /// </summary>
    public void Reactivar()
    {
        if (!EstaDesactivada(DateTimeOffset.UtcNow))
            return;

        ClavesApiValidasDesdeUtc = DateTime.UtcNow;
        LockoutEnabled = true;
        LockoutEnd = null;
        FechaBajaUtc = null;
    }

    /// <summary>
    /// Levanta el bloqueo temporal por intentos fallidos y deja fila de auditoría con acción propia. Devuelve
    /// <c>false</c> sin tocar nada si no hay ninguno vigente o si la cuenta está desactivada: esta vía nunca
    /// reactiva. No rota el sello ni toca <see cref="FechaBajaUtc"/> o <see cref="ClavesApiValidasDesdeUtc"/>:
    /// el bloqueo temporal no cortó sesiones ni claves. El contador de fallos ya lo puso a cero Identity al bloquear.
    /// </summary>
    public bool LevantarBloqueoTemporal(DateTimeOffset ahora)
    {
        if (!EstaBloqueadaTemporalmente(ahora))
            return false;

        LockoutEnd = null;
        _accionAuditoria = RegistroAuditoria.AccionCuentaDesbloqueada;
        return true;
    }

    /// <summary>
    /// Prepara la emisión de un enlace de activación: security stamp nuevo, en la
    /// misma escritura que persista quien llame (un solo <c>UpdateAsync</c>), y fila
    /// de auditoría con acción propia. El enlace lleva dentro el sello con el que se
    /// generó, así que cambiarlo ANTES de generar el nuevo deja sin valor todos los
    /// emitidos hasta entonces. Es una credencial al portador
    /// —quien lo tiene fija la contraseña—, y un enlace anterior que siguiera vivo
    /// en un buzón equivocado seguiría entregando la cuenta.
    /// </summary>
    public void PrepararEmisionDeEnlaceDeActivacion()
    {
        SecurityStamp = Guid.NewGuid().ToString();
        _accionAuditoria = RegistroAuditoria.AccionActivacionEmitida;
    }

    /// <summary>
    /// Corrige el correo de una cuenta que sigue pendiente de activación: dirección y
    /// nombre de usuario nuevos (son el mismo dato; los normalizados los recalcula
    /// <c>UpdateAsync</c>) <b>y</b> sello nuevo, en la misma escritura. Juntos en un
    /// método para que no pueda guardarse el correo corregido dejando vivo un enlace
    /// enviado a la dirección anterior. Que la cuenta siga pendiente lo comprueba quien
    /// llama, sobre esta misma instancia.
    /// </summary>
    public void CorregirCorreoPendiente(string correoNuevo)
    {
        Email = correoNuevo;
        UserName = correoNuevo;
        PrepararEmisionDeEnlaceDeActivacion();
        _accionAuditoria = RegistroAuditoria.AccionCorreoCorregido;
    }

    // Solo campo: sin propiedad, EF no lo mapea y nunca llega a la base de datos.
    private string? _accionAuditoria;

    string? IAccionAuditoriaPropia.ConsumirAccionAuditoria()
    {
        var accion = _accionAuditoria;
        _accionAuditoria = null;
        return accion;
    }

    /// <summary>Un bloqueo más largo que esto no es un castigo temporal: es una desactivación.</summary>
    public static readonly TimeSpan UmbralDeCuentaDesactivada = TimeSpan.FromDays(365);
}
