using CaeManager.Application.Inbound.ConsentimientoLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura.Queries.ObtenerAvisosContratoNuevo;
using CaeManager.Application.Inbound.TrabajadoresContratistas;
using CaeManager.Application.Inbound.ConsentimientoLectura.Queries.ObtenerQuienLee;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Features.Inbound.TenantTec.Servicios;

public enum ResultadoAccionTec
{
    Hecho,
    NoDisponible,
    Error,
}

/// <summary>
/// Lo que respondió una acción de «Quién lee mis documentos». <paramref name="Mensaje"/> es el motivo, ya en el idioma
/// de la pantalla, cuando la acción no se hizo por una regla de negocio; null si no hay nada más que decir.
/// </summary>
public sealed record RespuestaAccionTec(ResultadoAccionTec Resultado, string? Mensaje = null)
{
    public static implicit operator RespuestaAccionTec(ResultadoAccionTec resultado) => new(resultado);
}

/// <summary>La autorización única de reutilización de la Empresa (consentimiento único, CA-22).</summary>
/// <param name="ConsentimientoId">El consentimiento que se muestra, para que retirarlo (revocación global, B-09c) envíe
/// exactamente este y no «el vigente» (E13); null si no hay ninguno concedido.</param>
public sealed record AutorizacionUnicaTec(bool Concedida, DateOnly? Fecha, string? Por, Guid? ConsentimientoId = null,
    DateTime? OtorgadaEnUtc = null);

/// <summary>
/// Si un Cliente empresarial lee hoy los documentos y, si no, el primer motivo (el mismo orden que
/// <c>EstadoLecturaTenantTce</c> de Application). Solo <c>Lee</c> es una lectura efectiva.
/// </summary>
public enum EstadoLecturaClienteTec
{
    Lee,
    RevocadaPorTi,
    SinConfirmar,
    Rechazado,
    SinContratoEnVigor,
    SinAutorizacion,
}

/// <summary>Un Cliente empresarial que lee, o dejó de leer, los documentos del Tenant TEC.</summary>
/// <param name="ContratosActivos">Contratos por los que este Tenant TCE lee hoy los documentos del Tenant TEC: en vigor y con su
/// Participación vigente vinculada al Tenant TEC.</param>
/// <param name="RevocadoEl">Desde cuándo tiene la lectura revocada, para poder restablecerla; null si no.</param>
/// <param name="Estado">Si lee hoy y, si no, por qué. La etiqueta «Lee» sale solo de aquí.</param>
/// <param name="RevocacionId">La revocación vigente que se muestra, para restablecer exactamente esa y no otra escrita
/// después; null si no hay revocación vigente.</param>
public sealed record LecturaClienteTec(
    Guid ClienteEmpresarialId,
    string Cliente,
    int ContratosActivos,
    IReadOnlyList<string> Centros,
    int Trabajadores,
    int Vehiculos,
    DateTimeOffset? UltimaLectura,
    DateOnly? RevocadoEl,
    EstadoLecturaClienteTec Estado,
    Guid? RevocacionId = null)
{
    public IReadOnlyList<AsignacionTec> AsignacionesSinContratoVisible { get; init; } = [];
    public string RotuloSinContratoVisible { get; init; } = string.Empty;
}

public sealed record PanoramaLecturaTec(
    AutorizacionUnicaTec Autorizacion, IReadOnlyList<LecturaClienteTec> Clientes, bool TieneCuentaPropiaAdministradora,
    EmpresaAutorizanteTec? Autorizante = null, bool DatosEmpresaIncompletos = false)
{
    public IReadOnlyList<EmpresaAutorizanteTec> OpcionesAutorizantes { get; init; } = [];
    public bool PuedeConceder => Autorizante is not null || OpcionesAutorizantes.Count > 0;
    public EmpresaAutorizanteTec? EmpresaAutorizada { get; init; }
}

/// <summary>Una página de aperturas de una única organización, sin datos de la persona que abrió el Documento.</summary>
public sealed record RegistroLecturaTec(
    IReadOnlyDictionary<Guid, OpcionDocumentoTec> Documentos, IReadOnlyList<AperturaTec> Aperturas, CursorAperturas? Siguiente);

public sealed record OpcionDocumentoTec(string Texto, int? Ordinal = null);

public sealed record AperturaTec(Guid DocumentoId, string Fecha, string Documento, string TitularDocumento);

/// <summary>
/// Quién lee los documentos de la Empresa: autorización única, lectura por Cliente empresarial,
/// revocación y registro de lecturas.
/// </summary>
/// <remarks>
/// Con datos reales en <see cref="QuienLeeTenantTecConBackend"/> (B-09b). Deuda terminológica: <c>clienteEmpresarialId</c>
/// es el Tenant TCE que lee (<c>TenantTceId</c>), no un Cliente empresarial; renombrarlo es un incremento propio.
/// </remarks>
public interface IQuienLeeTenantTec
{
    bool Disponible { get; }

    /// <summary>
    /// Si <see cref="RegistroAsync"/> tiene datos reales. Si es false, la pantalla dice que el registro todavía no está
    /// disponible y no llama a <see cref="RegistroAsync"/>: una lista vacía afirmaría que no hubo ninguna lectura.
    /// </summary>
    bool RegistroDisponible { get; }

    /// <summary>El panorama; null si no está disponible o si quien lo pide no puede verlo.</summary>
    Task<PanoramaLecturaTec?> ObtenerAsync(CancellationToken ct = default);

    /// <summary>Solo con cuenta administradora del propio Tenant TEC. Devuelve null si se deniega la consulta.</summary>
    Task<RegistroLecturaTec?> RegistroAsync(FiltroAperturas filtro, CancellationToken ct = default);

    /// <summary>Envía la versión y la identificación de la Empresa propia que se mostraron al autorizar.</summary>
    Task<RespuestaAccionTec> ConcederAutorizacionUnicaAsync(
        string versionMostrada, EmpresaAutorizanteTec autorizanteMostrada, CancellationToken ct = default);

    /// <summary>
    /// Vuelve a autorizar la lectura de un Cliente empresarial cuya lectura se había revocado: cierra solo la revocación
    /// <paramref name="revocacionId"/> que se mostró, nunca una escrita después.
    /// </summary>
    Task<RespuestaAccionTec> AutorizarAsync(Guid clienteEmpresarialId, Guid revocacionId, CancellationToken ct = default);

    Task<RespuestaAccionTec> RevocarAsync(Guid clienteEmpresarialId, CancellationToken ct = default);

    Task<RespuestaAccionTec> RevocarAutorizacionUnicaAsync(Guid consentimientoId, CancellationToken ct = default);
}

/// <summary>
/// Sustituto sin datos de antes de B-09b. Ya no se registra (<see cref="QuienLeeTenantTecConBackend"/>); queda para
/// probar el estado «todavía no se puede consultar» de la pantalla.
/// </summary>
public sealed class QuienLeeTenantTecSinBackend : IQuienLeeTenantTec
{
    public bool Disponible => false;

    public bool RegistroDisponible => false;

    public Task<PanoramaLecturaTec?> ObtenerAsync(CancellationToken ct = default) => Task.FromResult<PanoramaLecturaTec?>(null);

    public Task<RegistroLecturaTec?> RegistroAsync(FiltroAperturas filtro, CancellationToken ct = default) =>
        throw new NotSupportedException("Sin backend no hay registro de lecturas: RegistroDisponible es false.");

    public Task<RespuestaAccionTec> ConcederAutorizacionUnicaAsync(
        string versionMostrada, EmpresaAutorizanteTec autorizanteMostrada, CancellationToken ct = default) =>
        Task.FromResult<RespuestaAccionTec>(ResultadoAccionTec.NoDisponible);

    public Task<RespuestaAccionTec> AutorizarAsync(Guid clienteEmpresarialId, Guid revocacionId, CancellationToken ct = default) =>
        Task.FromResult<RespuestaAccionTec>(ResultadoAccionTec.NoDisponible);

    public Task<RespuestaAccionTec> RevocarAsync(Guid clienteEmpresarialId, CancellationToken ct = default) =>
        Task.FromResult<RespuestaAccionTec>(ResultadoAccionTec.NoDisponible);

    public Task<RespuestaAccionTec> RevocarAutorizacionUnicaAsync(Guid consentimientoId, CancellationToken ct = default) =>
        Task.FromResult<RespuestaAccionTec>(ResultadoAccionTec.NoDisponible);
}

/// <summary>Un Centro del aviso. Si hay activos y pendientes, se muestra una fila por contrato con su estado y vigencia.</summary>
public sealed record CentroAvisoTec(string Nombre, string? Direccion, int? Cupo, int? Requisitos, IReadOnlyList<string> Propios,
    bool? PendienteDeConfirmar = null, string? Vigencia = null);

/// <summary>Contratos de acceso activos o pendientes de confirmar de un Tenant TCE con el que el par está sin decidir.</summary>
/// <remarks>Los campos que admiten null no los da todavía la lectura vinculada (<see cref="AvisoContratoTenantTecConBackend"/>): el aviso omite su fila en vez de inventarla.</remarks>
public sealed record AvisoContratoTec(
    Guid ClienteEmpresarialId,
    string Cliente,
    string Iniciales,
    DateOnly? Fecha,
    string? Por,
    int Contratos,
    string? Tipo,
    string? Vigencia,
    string? Actividades,
    string? Entran,
    IReadOnlyList<CentroAvisoTec> Centros,
    int? DocumentosAportados,
    int? DocumentosPedidos,
    bool TienePendientes)
{
    // La presentación agrupa Centros y puede ocultar un contrato sustituido por otro con las mismas fechas.
    internal AvisoContratoNuevoDto? Lectura { get; init; }

    internal bool MismaLectura(AvisoContratoTec otro) =>
        ClienteEmpresarialId == otro.ClienteEmpresarialId && Cliente == otro.Cliente && Contratos == otro.Contratos
        && (Lectura is null ? otro.Lectura is null : otro.Lectura is { } anterior && Lectura.MismaLectura(anterior));
}

/// <summary>Los avisos de cada Tenant TCE con el que el par está sin decidir y la confirmación de ese par.</summary>
/// <remarks>
/// Con datos reales en <see cref="AvisoContratoTenantTecConBackend"/> (B-09b). No ofrece el rechazo del par (decisión de Chris, 2026-12-05) mientras la
/// UI no lo pueda deshacer: <c>DecidirTenantTceCommand</c> con <c>Confirmar: false</c> se repondrá con la reversión.
/// </remarks>
public interface IAvisoContratoTenantTec
{
    bool Disponible { get; }

    Task<IReadOnlyList<AvisoContratoTec>> PendientesAsync(CancellationToken ct = default);

    Task<ResultadoAccionTec> ConfirmarAsync(AvisoContratoTec aviso, CancellationToken ct = default);
}

/// <summary>Sustituto sin datos de antes de B-09b. Ya no se registra; queda para probar el estado sin backend del aviso.</summary>
public sealed class AvisoContratoTenantTecSinBackend : IAvisoContratoTenantTec
{
    public bool Disponible => false;

    public Task<IReadOnlyList<AvisoContratoTec>> PendientesAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<AvisoContratoTec>>([]);

    public Task<ResultadoAccionTec> ConfirmarAsync(AvisoContratoTec aviso, CancellationToken ct = default) =>
        Task.FromResult(ResultadoAccionTec.NoDisponible);
}

public static class InboundTenantTecServiceCollectionExtensions
{
    /// <summary>
    /// Registra los servicios de las pantallas del Tenant TEC. «Contratos de acceso» (confirmar al Tenant TCE y aceptar un
    /// contrato) lee de ObtenerQuienLeeQuery y decide con los Commands de B-09b, PR 2. Los requerimientos ya leen datos reales (demo Inbound, P1,
    /// lectura inversa X-2) y la subida a un requerimiento ya guarda el documento (P2, sin el filtro de contenido de salud de
    /// B-20), los carnés de los Trabajadores salen de la lectura entre Tenants de AF-04 y «Quién lee mis documentos», del
    /// consentimiento único (B-09b, PR 1), y el aviso de contrato nuevo, de la confirmación del par (B-09b).
    /// </summary>
    public static IServiceCollection AddInboundTenantTec(this IServiceCollection servicios)
    {
        servicios.AddSingleton(sp =>
        {
            var entorno = sp.GetRequiredService<IHostEnvironment>();
            var configuracion = sp.GetRequiredService<IConfiguration>();
            return new DisponibilidadAutorizacionUnica(entorno.EnvironmentName, () => configuracion[DisponibilidadAutorizacionUnica.Clave],
                () => IdentificadorDeDespliegue.Leer(configuracion, Environment.GetEnvironmentVariables()));
        });
        // La escritura de Trabajadores del Tenant TCE lee el mismo identificador de despliegue: con «produccion» está cerrada.
        servicios.AddSingleton(sp =>
        {
            var entorno = sp.GetRequiredService<IHostEnvironment>();
            var configuracion = sp.GetRequiredService<IConfiguration>();
            return new DisponibilidadEscrituraTrabajadoresContratistas(entorno.EnvironmentName,
                () => configuracion[DisponibilidadEscrituraTrabajadoresContratistas.Clave],
                () => IdentificadorDeDespliegue.Leer(configuracion, Environment.GetEnvironmentVariables()));
        });
        servicios.AddMemoryCache();
        servicios.AddScoped<AvisoAutorizacionUnica>();
        servicios.AddScoped<IContratosAccesoTenantTec, ContratosAccesoTenantTecConBackend>();
        servicios.AddScoped<IAsignacionesContratoTenantTec, AsignacionesContratoTenantTecConBackend>();
        servicios.AddScoped<IRequerimientosTenantTec, RequerimientosTenantTecConBackend>();
        servicios.AddScoped<ICarnesTenantTec, CarnesTenantTecConBackend>();
        servicios.AddScoped<IInformacionCentroTenantTec, InformacionCentroTenantTecConBackend>();
        servicios.AddScoped<IIngresosTenantTec, IngresosTenantTecConBackend>();
        servicios.AddScoped<ISubidaDocumentoTenantTec, SubidaDocumentoTenantTecConBackend>();
        servicios.AddScoped<IQuienLeeTenantTec, QuienLeeTenantTecConBackend>();
        servicios.AddScoped<IAvisoContratoTenantTec, AvisoContratoTenantTecConBackend>();
        return servicios;
    }
}
