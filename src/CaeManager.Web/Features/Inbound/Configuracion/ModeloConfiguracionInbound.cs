using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Comercial;
using CaeManager.Application.Inbound.ConfiguracionTenant;
using CaeManager.Application.Inbound.ReglasAviso;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.Configuracion;
using CaeManager.Web.Features.Inbound.Configuracion.Recursos;
using MediatR;
using Microsoft.Extensions.Localization;

namespace CaeManager.Web.Features.Inbound.Configuracion;

/// <summary>
/// Respuesta del servicio de Gobierno de Inbound. «No disponible» no es un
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

public interface IServicioReglasAviso
{
    bool AvisosInternosHabilitados => false;
    Task<Result<ReglasAvisoDto>> ObtenerAsync(CursorAvisos? antesDe = null, CancellationToken cancellationToken = default);
    Task<ResultadoReglaAviso> GuardarAsync(GuardarReglaAvisoInboundCommand comando, CancellationToken cancellationToken = default);
}

public sealed record ResultadoReglaAviso(string? Error = null, bool Conflicto = false);

public sealed class ServicioReglasAvisoConBackend(ISender mediador, IStringLocalizer<TextosReglasAviso> textos,
    OpcionesAvisosInternosInbound? opciones = null) : IServicioReglasAviso
{
    public bool AvisosInternosHabilitados => opciones?.Habilitados == true;

    public Task<Result<ReglasAvisoDto>> ObtenerAsync(CursorAvisos? antesDe = null, CancellationToken cancellationToken = default) =>
        mediador.Send(new ObtenerReglasAvisoInboundQuery(antesDe), cancellationToken);

    public async Task<ResultadoReglaAviso> GuardarAsync(GuardarReglaAvisoInboundCommand comando, CancellationToken cancellationToken = default)
    {
        var resultado = await mediador.Send(comando, cancellationToken);
        if (resultado.EsExitoso)
            return new();

        var error = resultado.Error;
        if (error.Equals(ConfiguracionInboundErrores.Conflicto))
            return new(textos["Conflicto"], true);
        if (error.Equals(ConfiguracionInboundErrores.SinLineaInbound) || error.Equals(ErroresPuertaLineaInbound.SinLineaInbound))
            return new(textos["SinLinea"]);
        if (error.Equals(AutorizacionInboundErrores.SinCapacidad))
            return new(textos["SinPermiso"]);
        if (error.Equals(ErroresReglaAviso.Ocultos))
            return new(textos["Ocultos"]);
        if (error.Equals(ErroresReglaAviso.Nombre))
            return new(textos["NombreInvalido"]);
        if (error.Equals(ErroresReglaAviso.Seleccion))
            return new(textos["FaltaCentro"]);
        if (error.Equals(ErroresReglaAviso.Empresa))
            return new(textos["EmpresaPendiente"]);
        return new(error.Equals(ErroresReglaAviso.Invalida) ? textos["Invalida"] : textos["ErrorGuardar"]);
    }
}

// ------------------------------------------------------------------------------------------------ Gobierno de Inbound (pantalla 20, B-36)

public sealed record CadenaConfigurada(CadenaInbound Id, string Situacion, ModoCadena Modo, string RotuloModo, string Funcionamiento);

public sealed record CambioDeAjusteInbound(int Version, DateTime CuandoUtc, string Ajuste, string Antes, string Despues);

public sealed record ConfiguracionCadenasInbound(
    int Version, bool EsPorOmision, IReadOnlyList<CadenaConfigurada> Cadenas,
    IReadOnlyList<CambioDeAjusteInbound> Historial, int? AntesDeVersion, bool PuedeCambiarModo,
    bool RechazaNoVisualizables);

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
    Task<ResultadoCambioCadena> CambiarRechazoNoVisualizablesAsync(bool rechazar, int versionEsperada, CancellationToken cancellationToken = default);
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
