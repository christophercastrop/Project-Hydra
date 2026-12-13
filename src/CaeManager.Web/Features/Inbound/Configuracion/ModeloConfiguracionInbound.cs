using CaeManager.Domain.Inbound.Configuracion;

namespace CaeManager.Web.Features.Inbound.Configuracion;

/// <summary>
/// Respuesta de los servicios de configuración de Inbound (Reglas de aviso y Gobierno). «No disponible» no es un
/// error: es la pantalla sin backend, que no pinta datos ni inventa ninguno. <see cref="Mensaje"/> lleva el motivo cuando el
/// servidor rechaza una petición.
/// </summary>
public sealed record RespuestaConfiguracion<T>(bool Disponible, T? Valor, string? Mensaje = null)
{
    public static RespuestaConfiguracion<T> NoDisponible { get; } = new(false, default);

    public static RespuestaConfiguracion<T> Correcta(T valor) => new(true, valor);

    public static RespuestaConfiguracion<T> Rechazada(string mensaje) => new(true, default, mensaje);

    public bool Aceptada => Disponible && Mensaje is null && Valor is not null;
}

// ------------------------------------------------------------------------------------------------ Reglas de aviso (pantalla 18, B-31)

public enum DisparadorAviso
{
    Vencimiento,
    EstadoDelRequerimiento,
    DocumentoNuevo,
    ResumenPeriodico,
}

/// <summary>
/// Una regla de aviso del Tenant TCE (CA-19). <see cref="Centros"/> vacío es «todos los Centros». Las reglas de serie
/// (<see cref="DeSerie"/>) las pone TALVEG: se pausan o se editan, no se eliminan.
/// </summary>
public sealed record ReglaAviso(
    Guid Id, string Nombre, bool DeSerie, DisparadorAviso Disparador, int DiasUmbral, int RepetirCadaDias,
    IReadOnlyList<string> Estados, string DiaResumen, bool ParaEmpresa, bool ParaGestor, bool PorCorreo, bool AlIniciarSesion,
    IReadOnlyList<string> Centros, bool Activa, string Asunto, string Cuerpo);

public sealed record ReglasDeAviso(string TenantTce, IReadOnlyList<ReglaAviso> Reglas, IReadOnlyList<string> Centros);

/// <summary>
/// Puerto de las Reglas de aviso. Sin backend fusionado: el motor de reglas con las de serie y la vista previa son B-31.
/// </summary>
public interface IServicioReglasAviso
{
    Task<RespuestaConfiguracion<ReglasDeAviso>> ObtenerAsync(CancellationToken cancellationToken = default);

    Task<RespuestaConfiguracion<ReglaAviso>> CrearAsync(ReglaAviso regla, CancellationToken cancellationToken = default);

    Task<RespuestaConfiguracion<ReglaAviso>> EditarAsync(ReglaAviso regla, CancellationToken cancellationToken = default);

    Task<RespuestaConfiguracion<ReglaAviso>> CambiarEstadoAsync(Guid id, bool activa, CancellationToken cancellationToken = default);

    Task<RespuestaConfiguracion<Guid>> EliminarAsync(Guid id, CancellationToken cancellationToken = default);
}

public sealed class ServicioReglasAvisoSinBackend : IServicioReglasAviso
{
    // shortcut: sin backend, cablear cuando entre B-31 (contacto publicado y motor de reglas de aviso con las de serie; no hay B-xx
    // propio de CA-19 en el plan de backend: las Commands y Queries de la tarjeta 18 cuelgan de B-31).
    public Task<RespuestaConfiguracion<ReglasDeAviso>> ObtenerAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(RespuestaConfiguracion<ReglasDeAviso>.NoDisponible);

    // shortcut: sin backend, cablear cuando entre B-31 (CrearReglaAviso). El Id lo asigna el servidor y «de serie» no se acepta del DTO.
    public Task<RespuestaConfiguracion<ReglaAviso>> CrearAsync(ReglaAviso regla, CancellationToken cancellationToken = default) =>
        Task.FromResult(RespuestaConfiguracion<ReglaAviso>.NoDisponible);

    // shortcut: sin backend, cablear cuando entre B-31 (EditarReglaAviso). «De serie» se deriva del registro: el valor del DTO no se fía.
    public Task<RespuestaConfiguracion<ReglaAviso>> EditarAsync(ReglaAviso regla, CancellationToken cancellationToken = default) =>
        Task.FromResult(RespuestaConfiguracion<ReglaAviso>.NoDisponible);

    // shortcut: sin backend, cablear cuando entre B-31 (DesactivarReglaAviso).
    public Task<RespuestaConfiguracion<ReglaAviso>> CambiarEstadoAsync(Guid id, bool activa, CancellationToken cancellationToken = default) =>
        Task.FromResult(RespuestaConfiguracion<ReglaAviso>.NoDisponible);

    // shortcut: sin backend, cablear cuando entre B-31 (EliminarReglaAviso, solo reglas propias).
    public Task<RespuestaConfiguracion<Guid>> EliminarAsync(Guid id, CancellationToken cancellationToken = default) =>
        Task.FromResult(RespuestaConfiguracion<Guid>.NoDisponible);
}

// ------------------------------------------------------------------------------------------------ Gobierno de Inbound (pantalla 20, B-36)

public sealed record CadenaConfigurada(CadenaInbound Id, string Situacion, ModoCadena Modo, string RotuloModo, string Funcionamiento);

public sealed record CambioDeAjusteInbound(int Version, DateTime CuandoUtc, string Ajuste, string Antes, string Despues);

public sealed record ConfiguracionCadenasInbound(
    int Version, bool EsPorOmision, IReadOnlyList<CadenaConfigurada> Cadenas,
    IReadOnlyList<CambioDeAjusteInbound> Historial, int? AntesDeVersion, bool PuedeCambiarModo);

public enum ResultadoCambioCadena
{
    Guardado,
    Conflicto,
    SinPermiso,
    Rechazado,
    SeleccionObsoleta,
    OrganizacionSuspendida,
    SoloLecturaComercial,
    RolSoloLectura,
    SesionPrivilegiadaSoloLectura,
    SinLineaInbound,
}

public interface IConfiguracionCadenasInbound
{
    Task<ConfiguracionCadenasInbound?> ObtenerAsync(int? antesDeVersion = null, CancellationToken cancellationToken = default);
    Task<ResultadoCambioCadena> CambiarModoAsync(CadenaInbound cadena, ModoCadena modo, int versionEsperada, CancellationToken cancellationToken = default);
}

public sealed record TenantTceConvalidable(Guid Id, string Nombre, string Nota);

/// <param name="Clave">Identifica el tipo entre entidades (dos entidades pueden tener un tipo con el mismo nombre).</param>
public sealed record TipoRequisitoConvalidable(string Clave, string Nombre, string Entidad);

public sealed record CambioGobierno(DateTime CuandoUtc, string Quien, string Cambio);

/// <summary>La configuración de convalidación entre Tenants TCE (CA-21) guardada. <see cref="Tipos"/> son las <see cref="TipoRequisitoConvalidable.Clave"/>.</summary>
public sealed record ConvalidacionConfigurada(bool Activa, IReadOnlyList<Guid> Tenants, IReadOnlyList<string> Tipos);

public sealed record GobiernoInbound(
    string TenantTce, string OperadorCae, string AsignacionDeOperacion, DateOnly? AsignacionDesde, DateOnly? AsignacionHasta,
    IReadOnlyList<string> OtrosTenantsGestionados, ConvalidacionConfigurada Convalidacion,
    IReadOnlyList<TenantTceConvalidable> TenantsConvalidables, IReadOnlyList<TipoRequisitoConvalidable> Tipos,
    IReadOnlyList<CambioGobierno> Registro);

/// <summary>
/// Puerto de «Gobierno de Inbound». Sin backend fusionado: la convalidación entre Tenants TCE, su registro de cambios y la
/// Asignación de Operación vigente son B-36. La validación automática por tipo de documento llega en la ola siguiente y
/// la pantalla la enseña como «Próximamente».
/// </summary>
public interface IServicioGobiernoInbound
{
    Task<RespuestaConfiguracion<GobiernoInbound>> ObtenerAsync(CancellationToken cancellationToken = default);

    Task<RespuestaConfiguracion<GobiernoInbound>> GuardarConvalidacionAsync(ConvalidacionConfigurada configuracion, CancellationToken cancellationToken = default);
}

public sealed class ServicioGobiernoInboundSinBackend : IServicioGobiernoInbound
{
    // shortcut: sin backend, cablear cuando entre B-36 (ObtenerGobiernoInboundQuery: Asignación de Operación vigente y registro de cambios). B-36 fija qué
    // nombres de otras organizaciones gestionadas por el mismo Operador CAE externo puede ver un Administrador (aislamiento entre Tenants ≠ delegación operativa),
    // y comprueba que cada organización de la configuración está gestionada por el mismo Operador CAE externo con Asignación de Operación vigente,
    // y cierra el comando en Application con los actos excluidos del encargo (la página ya se reserva sola).
    public Task<RespuestaConfiguracion<GobiernoInbound>> ObtenerAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(RespuestaConfiguracion<GobiernoInbound>.NoDisponible);

    // shortcut: sin backend, cablear cuando entre B-36 (ActivarConvalidacionCommand y DesactivarConvalidacionCommand, CA-21).
    public Task<RespuestaConfiguracion<GobiernoInbound>> GuardarConvalidacionAsync(ConvalidacionConfigurada configuracion, CancellationToken cancellationToken = default) =>
        Task.FromResult(RespuestaConfiguracion<GobiernoInbound>.NoDisponible);
}
