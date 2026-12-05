using CaeManager.Domain.Common;

namespace CaeManager.Domain.Tenants;

/// <summary>
/// Organización que compra y utiliza Hydra — la frontera absoluta de
/// aislamiento del sistema (ver Project-Hydra-Negocio/tecnico/docs/MULTITENANCY.md § 1). No es lo mismo que
/// la entidad <c>Cliente</c> del dominio CAE (empresa a la que un Tenant
/// presta servicio de coordinación) — un Tenant puede tener muchos Clientes.
///
/// Deliberadamente extiende <see cref="Entity"/>, no <see cref="EntidadBase"/>
/// ni <see cref="EntidadConTenant"/>: un Tenant no pertenece a sí mismo (no
/// tiene <c>TenantId</c>), y su ciclo de vida operativo se modela con
/// <see cref="EstadoTenant"/> (Activo/Suspendido), no con soft delete —
/// suspender un tenant es una operación de negocio explícita, no un borrado.
/// </summary>
public class Tenant : Entity
{
    public const int LongitudMaximaNombre = 200;

    public string Nombre { get; private set; } = string.Empty;
    public EstadoTenant Estado { get; private set; }
    public DateTime CreadoEnUtc { get; private set; } = DateTime.UtcNow;

    /// <summary>
    /// El tenant desde el que se opera Hydra como producto: el único que
    /// puede recibir delegaciones de soporte sobre cualquier otro.
    ///
    /// Es un marcador explícito y no "el tenant con Id …0001" a propósito: ese
    /// Id es determinista y público en el código (hallazgo N-14 de
    /// Project-Hydra-Negocio/seguridad/INFORME-AUDITORIA-2.md), y hacer depender de adivinarlo un privilegio
    /// que cruza la frontera entre organizaciones sería exactamente el tipo de
    /// autorización implícita que este sistema evita en todo lo demás.
    /// </summary>
    public bool EsPlataforma { get; private set; }

    /// <summary>
    /// DDL-072 — capa de presentación, nunca rama de dominio. "Se declara, no
    /// se infiere" se refiere a no derivarlo del número de Empresas del
    /// tenant (DDL-072, Project-Hydra-Negocio/tecnico/DESIGN_DECISION_LOG.md) — las tres altas
    /// reales (seed del tenant #1, CrearClienteDeleganteCommand,
    /// SegundoTenantSeeder/DelegacionDemoSeeder) lo pasan explícitamente. El
    /// valor por defecto de este parámetro es conveniencia para el resto de
    /// tests, que no ejercitan DDL-072 y no deberían tener que declarar un
    /// perfil que no les importa — mismo criterio que <c>esPlataforma</c>.
    /// </summary>
    public PerfilVocabularioTenant PerfilVocabulario { get; private set; }

    /// <summary>
    /// Capacidad explícita de negocio: este Tenant puede actuar como Operador
    /// CAE externo (aparecer en el alta de Tenants propietarios y en el
    /// listado de <c>/delegaciones</c>). Sustituye el criterio interino
    /// <c>PerfilVocabulario == Consultora &amp;&amp; !EsPlataforma</c> — DDL-072 es
    /// una capa de presentación (cómo el tenant se ve a sí mismo) y nunca fue
    /// una autorización real, solo lo parecía porque hasta ahora coincidían.
    /// Mismo criterio que <see cref="EsPlataforma"/>: se concede, no se
    /// infiere de otro campo.
    /// </summary>
    public bool PuedeActuarComoOperadorCaeExterno { get; private set; }

    /// <summary>
    /// Estado de la suscripción de pago (Horizonte 1.7, "Billing mínimo
    /// viable") — ver <see cref="EstadoComercialTenant"/> para por qué es un
    /// campo aparte de <see cref="Estado"/> y no una reutilización suya.
    /// </summary>
    public EstadoComercialTenant EstadoComercial { get; private set; } = EstadoComercialTenant.SinSuscripcion;

    /// <summary>Id del Customer en Stripe. Null hasta <see cref="VincularSuscripcionStripe"/>.</summary>
    public string? StripeCustomerId { get; private set; }

    /// <summary>Id de la Subscription en Stripe. Null hasta <see cref="VincularSuscripcionStripe"/>.</summary>
    public string? StripeSubscriptionId { get; private set; }

    /// <summary>
    /// Cuándo se escribió por última vez <see cref="EstadoComercial"/>. El webhook de Stripe y la
    /// resincronización manual solo lo escriben cuando el estado cambia, así que es la fecha del
    /// último cambio, no la de la última comprobación.
    /// </summary>
    public DateTime? EstadoComercialActualizadoEnUtc { get; private set; }

    /// <summary>
    /// El Add-on de subida automática está activo para este Tenant beneficiario: sin él, ninguna
    /// conexión con una plataforma CAE de terceros llama a la plataforma. Lo cambia un Actor de
    /// Plataforma TALVEG, y dice para quién está activo el producto, no quién lo paga.
    /// </summary>
    public bool AddOnSubidaAutomaticaActivo { get; private set; }

    /// <summary>
    /// La vía de integración duradera está habilitada para este Tenant propietario: sin ella, ninguna
    /// de sus Claves de Integración autentica, y al recuperarla vuelven a valer. Lo cambia un Actor de
    /// Plataforma TALVEG (decisión D-5 de la vía de integración).
    /// </summary>
    public bool IntegracionHabilitada { get; private set; }

    /// <summary>
    /// Marcador único de Tenant participante TEC (D3, acordado con Inbound el 2026-11-19): solo
    /// restringe, nunca concede. Nace en falso y sin backfill, así que ningún Tenant actual cambia.
    /// Lo lee <c>IOutboundCerradoTenantTec</c>: un Tenant marcado sin línea Outbound vigente no
    /// ejecuta lo que D3 cierra. Solo lo escribe <see cref="MarcarComoParticipanteTec"/>, y a ese
    /// método solo lo llaman el servicio de plataforma <c>MarcarTenantComoParticipanteTecCommand</c> y,
    /// en la demostración, <c>ParticipanteTecDemoSeeder</c> (test de arquitectura de único escritor); en
    /// la base, el trigger <c>proteger_es_participante_tec</c> solo deja cambiarlo a
    /// <c>cae_app_aprovisionamiento</c> o a un superusuario.
    /// </summary>
    public bool EsParticipanteTec { get; private set; }

    /// <summary>
    /// Marca de finalización de <c>DatosPruebaSeeder</c> para ESTE tenant —
    /// null hasta que una siembra completa termina sin cortarse. Incidente de
    /// producción del 2026-08-28: el guard anterior ("¿existe algún Cliente
    /// en este tenant?") no distinguía "sembrado a fondo" de "tiene algún
    /// dato suelto de otro origen" (un volcado, una siembra interrumpida a
    /// mitad) — un tenant en ese segundo estado se quedaba con el guard
    /// disparado para siempre, sin cartera completa y sin ninguna señal de
    /// que algo faltaba. Esta marca es deliberada y explícita, no inferida
    /// del volumen de datos: solo <see cref="MarcarDatosDemoCompletados"/>,
    /// llamado al FINAL de una siembra completa, la establece.
    /// <para>
    /// Excepción deliberada: <c>SiembraDemoDireccionAdministrativa</c> (la demo a
    /// dirección en un entorno real) la pone AL CREAR el Tenant, no al final, porque ahí
    /// el marcador cumple otro papel —es lo que permite retirar el lote aunque la siembra
    /// se corte a medias y lo que distingue un Tenant de demo de uno real con el mismo
    /// nombre—; <c>DatosPruebaSeeder</c> no interviene en esos Tenants (la siembra se niega
    /// con <c>DatosPrueba:Activo</c> activo).
    /// </para>
    /// </summary>
    public DateTime? DatosDemoCompletadosEnUtc { get; private set; }

    public const int LongitudMaximaLogoArchivoClave = 200;
    public const int LongitudLogoVersion = 16;

    /// <summary>
    /// Clave del blob del logo del Tenant (selector de Tenant beneficiario, lote 1): la que genera
    /// <c>IFileStorageService.GuardarAsync</c> bajo este mismo Tenant, <c>{Id:N}/{guid}.png</c>. La
    /// pertenencia la fija esta columna, no la ruta: ninguna otra entidad guarda esta clave, y un blob
    /// que no esté aquí (huérfano de una subida interrumpida) nunca se sirve. Null = sin logo, se pintan
    /// las iniciales.
    /// </summary>
    public string? LogoArchivoClave { get; private set; }

    /// <summary>
    /// Hash corto del PNG reencodado. Rompe la caché de la URL (<c>?v=</c>) y es el token de
    /// concurrencia optimista del logo; <b>nunca</b> autoriza nada.
    /// </summary>
    public string? LogoVersion { get; private set; }

    public DateTime? LogoActualizadoEnUtc { get; private set; }

    /// <summary>
    /// Tipo de Tenant propietario (P, E u O). Null = sin declarar: los Tenants creados antes del alta
    /// autónoma y los que crean los Commands de alta de plataforma no lo llevan. Es dato comercial, no
    /// autorización (ver <see cref="Domain.Tenants.TipoTenant"/>).
    /// </summary>
    public TipoTenant? TipoTenant { get; private set; }

    private Tenant()
    {
        // Requerido por EF Core.
    }

    public Tenant(string nombre, PerfilVocabularioTenant perfilVocabulario = PerfilVocabularioTenant.ClienteDirecto, bool esPlataforma = false)
    {
        EstablecerNombre(nombre);
        Estado = EstadoTenant.Activo;
        EsPlataforma = esPlataforma;
        PerfilVocabulario = perfilVocabulario;
    }

    /// <summary>
    /// Corrige el perfil declarado al alta. Operación de negocio explícita,
    /// no un setter público — mismo criterio que <see cref="MarcarComoPlataforma"/>:
    /// cambia cómo se lee toda la interfaz para este tenant.
    /// </summary>
    public void CambiarPerfilVocabulario(PerfilVocabularioTenant perfilVocabulario) =>
        PerfilVocabulario = perfilVocabulario;

    /// <summary>
    /// Marca este tenant como el de la plataforma. Operación aparte y no un
    /// setter porque conceder o retirar este marcador cambia quién puede
    /// entrar en los datos de todos los demás.
    /// </summary>
    public void MarcarComoPlataforma() => EsPlataforma = true;

    /// <summary>
    /// Concede la capacidad de Operador CAE externo. Operación de negocio
    /// explícita, no un setter — mismo criterio que <see cref="MarcarComoPlataforma"/>:
    /// cambia quién puede aparecer como Operador ante el resto del sistema.
    /// Sin método inverso todavía: nada en el dominio actual retira esta
    /// capacidad una vez concedida (mismo comportamiento que el criterio
    /// interino que sustituye, que tampoco se revocaba).
    /// </summary>
    public void HabilitarComoOperadorCaeExterno() => PuedeActuarComoOperadorCaeExterno = true;

    /// <summary>
    /// Marca este Tenant como participante TEC (D3). Idempotente y sin método inverso: el marcador
    /// solo restringe, y retirarlo abriría Outbound sin línea de pago, que no tiene regla de producto.
    /// Su único llamador de producción es el servicio de plataforma
    /// <c>MarcarTenantComoParticipanteTecCommand</c>, que escribe como <c>cae_app_aprovisionamiento</c>;
    /// el otro es la siembra de demostración <c>ParticipanteTecDemoSeeder</c> (solo los Tenants TEC de la
    /// siembra Inbound, en Development o por el modo de CLI de staging, con la identidad de bootstrap).
    /// </summary>
    public void MarcarComoParticipanteTec() => EsParticipanteTec = true;

    /// <summary>
    /// Declara el tipo de Tenant. Solo una vez: cambiar el tipo de un Tenant propietario ya declarado no
    /// tiene regla de producto todavía. El CIF del Tenant propietario no vive aquí sino en
    /// <see cref="CifPropietarioTenant"/>, en una tabla que ningún rol de la aplicación lee (solo
    /// <c>cae_app_aprovisionamiento</c> inserta la fila de su Tenant), porque el NIF de una persona física
    /// es un dato personal y la tabla <c>Tenants</c> la leen todos (DA-11).
    /// </summary>
    public void DeclararTipo(TipoTenant tipo)
    {
        if (!Enum.IsDefined(tipo))
            throw new ArgumentOutOfRangeException(nameof(tipo), tipo, "Tipo de Tenant desconocido.");

        if (TipoTenant is not null)
            throw new InvalidOperationException("El tipo del Tenant propietario ya está declarado.");

        TipoTenant = tipo;
    }

    public void CambiarAddOnSubidaAutomatica(bool activo) => AddOnSubidaAutomaticaActivo = activo;

    public void CambiarIntegracionHabilitada(bool habilitada) => IntegracionHabilitada = habilitada;

    /// <summary>
    /// Sella <see cref="ClavesApiValidasDesdeUtc"/> al suspender, no solo al reactivar: una clave
    /// anterior queda fuera aunque la reactivación no pase por <see cref="Reactivar"/>.
    /// </summary>
    public void Suspender()
    {
        ClavesApiValidasDesdeUtc = DateTime.UtcNow;
        Estado = EstadoTenant.Suspendido;
    }

    /// <summary>
    /// Reactivar la suspensión operativa no devuelve las claves de API anteriores: quedan fuera
    /// por <see cref="ClavesApiValidasDesdeUtc"/>, igual que con la cuenta emisora (decisión del
    /// 2026-10-28 concretada el 2026-10-31). Una clave emitida durante la suspensión tampoco vale.
    /// </summary>
    public void Reactivar()
    {
        if (Estado is EstadoTenant.Suspendido)
            ClavesApiValidasDesdeUtc = DateTime.UtcNow;

        Estado = EstadoTenant.Activo;
    }

    /// <summary>Instante de la última suspensión o reactivación: una clave de API de este Tenant solo vale si se emitió después.</summary>
    public DateTime? ClavesApiValidasDesdeUtc { get; private set; }

    /// <summary>
    /// ¿Este Tenant propietario admite una clave de API emitida en <paramref name="emitidaEnUtc"/>?
    /// No mientras esté suspendido, operativa o comercialmente, ni en
    /// <see cref="EstadoComercialTenant.SoloLectura"/>, ni si se reactivó de la suspensión operativa
    /// después de emitirla. Los dos cortes comerciales son reversibles: al revertirse, la clave vuelve
    /// a valer. Es la regla única de las dos clases de clave, la Clave de Soporte TALVEG y la Clave de
    /// Integración del Tenant. Recibe los datos y no el Tenant porque se evalúa sobre una proyección.
    /// </summary>
    public static bool AdmiteClaveEmitidaEn(
        EstadoTenant estado, EstadoComercialTenant estadoComercial, DateTime? clavesApiValidasDesdeUtc, DateTime emitidaEnUtc) =>
        estado is EstadoTenant.Activo
        && estadoComercial is not (EstadoComercialTenant.Suspendida or EstadoComercialTenant.SoloLectura)
        && (clavesApiValidasDesdeUtc is null || clavesApiValidasDesdeUtc < emitidaEnUtc);

    public void RenombrarA(string nombre) => EstablecerNombre(nombre);

    /// <summary>
    /// Alta manual de la suscripción (plan de negocio § 1.7: "alta manual de
    /// suscripción + Stripe... link de pago + registro manual del estado en
    /// el tenant") — vincula este Tenant a un Customer/Subscription ya
    /// creados en Stripe (fuera de Hydra, vía Payment Link) y aplica el
    /// primer estado comercial real, tal como lo reporta Stripe en el
    /// momento del alta (nunca se asume "Activa" a ciegas: la Subscription
    /// podría empezar en "incomplete" o similar).
    /// </summary>
    public void VincularSuscripcionStripe(string stripeCustomerId, string stripeSubscriptionId, EstadoComercialTenant estadoInicial)
    {
        if (string.IsNullOrWhiteSpace(stripeCustomerId))
            throw new ArgumentException("El Id de cliente de Stripe es obligatorio.", nameof(stripeCustomerId));

        if (string.IsNullOrWhiteSpace(stripeSubscriptionId))
            throw new ArgumentException("El Id de suscripción de Stripe es obligatorio.", nameof(stripeSubscriptionId));

        StripeCustomerId = stripeCustomerId;
        StripeSubscriptionId = stripeSubscriptionId;
        EstadoComercial = estadoInicial;
        EstadoComercialActualizadoEnUtc = DateTime.UtcNow;
    }

    /// <summary>
    /// Aplica un cambio de estado comercial reportado por Stripe (webhook o
    /// resincronización manual desde el panel de plataforma) — el mapeo de
    /// estado de Stripe a <see cref="EstadoComercialTenant"/> vive en
    /// Application (<c>MapeoEstadoComercialTenant</c>), no aquí: el dominio no
    /// conoce los nombres de estado de ningún proveedor de pago concreto.
    /// </summary>
    public void ActualizarEstadoComercial(EstadoComercialTenant nuevoEstado)
    {
        if (StripeSubscriptionId is null)
            throw new InvalidOperationException(
                "No se puede actualizar el estado comercial de un tenant sin una suscripción de Stripe vinculada.");

        EstadoComercial = nuevoEstado;
        EstadoComercialActualizadoEnUtc = DateTime.UtcNow;
    }

    /// <summary>
    /// Llamarlo dos veces es válido (empuja la fecha) — <c>DatosPruebaSeeder</c>
    /// no reintenta una siembra ya marcada, así que en la práctica esto corre
    /// una sola vez por tenant salvo que se retire y se resiembre desde cero.
    /// </summary>
    public void MarcarDatosDemoCompletados() => DatosDemoCompletadosEnUtc = DateTime.UtcNow;

    /// <summary>
    /// Fija o sustituye el logo. La clave tiene que estar en la carpeta de ESTE Tenant: un blob, un
    /// propietario (invariante I12 del contrato del selector); una clave de otro Tenant se rechaza
    /// aunque exista.
    /// </summary>
    public void EstablecerLogo(string archivoClave, string version, DateTime ahoraUtc)
    {
        if (string.IsNullOrWhiteSpace(archivoClave) || archivoClave.Length > LongitudMaximaLogoArchivoClave)
            throw new ArgumentException("La clave del logo no es válida.", nameof(archivoClave));

        var carpeta = $"{Id:N}/";
        var nombre = archivoClave.StartsWith(carpeta, StringComparison.Ordinal)
            ? archivoClave[carpeta.Length..]
            : null;
        if (nombre is null
            || nombre.Contains('/') || nombre.Contains('\\')
            || !nombre.EndsWith(".png", StringComparison.Ordinal)
            || nombre.Length <= ".png".Length)
            throw new ArgumentException("La clave del logo tiene que ser un PNG de la carpeta de este Tenant.", nameof(archivoClave));

        if (string.IsNullOrWhiteSpace(version) || version.Length != LongitudLogoVersion)
            throw new ArgumentException("La versión del logo no es válida.", nameof(version));

        LogoArchivoClave = archivoClave;
        LogoVersion = version;
        LogoActualizadoEnUtc = ahoraUtc;
    }

    /// <summary>
    /// Devuelve los tres campos del logo a un estado anterior leído de este mismo Tenant, para que un
    /// guardado fallido no deje pendiente en el contexto rastreado una referencia a un blob que ya se
    /// borró. No valida: restaura valores que ya eran válidos.
    /// </summary>
    public void RestaurarLogo(string? archivoClave, string? version, DateTime? actualizadoEnUtc)
    {
        LogoArchivoClave = archivoClave;
        LogoVersion = version;
        LogoActualizadoEnUtc = actualizadoEnUtc;
    }

    public void RetirarLogo(DateTime ahoraUtc)
    {
        LogoArchivoClave = null;
        LogoVersion = null;
        LogoActualizadoEnUtc = ahoraUtc;
    }

    private void EstablecerNombre(string nombre)
    {
        if (string.IsNullOrWhiteSpace(nombre))
            throw new ArgumentException("El nombre del tenant es obligatorio.", nameof(nombre));

        var normalizado = nombre.Trim();

        if (normalizado.Length > LongitudMaximaNombre)
            throw new ArgumentException(
                $"El nombre del tenant no puede superar {LongitudMaximaNombre} caracteres.", nameof(nombre));

        Nombre = normalizado;
    }
}
