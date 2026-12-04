namespace CaeManager.Application.Inbound.ContratosAcceso.Queries.CotejarCifEmpresaContratista;

/// <summary>
/// El cotejo de CIF del alta de una Empresa contratista (B-07; migración <c>AnadeCotejoCifInbound</c>), por la función
/// <c>app_inbound_empresa_por_cif</c>: la Empresa propia del Tenant TEC es de otro Tenant propietario y la RLS la oculta,
/// como debe, a la conexión del Tenant TCE. El Tenant TCE y el Usuario los toma la función del contexto firmado, nunca de
/// un parámetro; la función exige además la línea Inbound vigente, cuenta los dos límites y deja la traza en
/// <c>ConsultasCifInbound</c>, en la misma sentencia.
/// <para>
/// Por eso la implementación rechaza la llamada si hay una transacción abierta (la de EF o una ambiental): un ROLLBACK
/// del llamante desharía la traza y el contador de límites de un cotejo cuyo resultado ya se ha leído.
/// </para>
/// </summary>
public interface ICotejoCifInbound
{
    /// <param name="cifNormalizado">
    /// El identificador ya normalizado (<c>ValidadorIdentificacion.Normalizar</c>) y con la forma de un DNI, un NIE o un NIF
    /// de empresa (<c>ValidadorIdentificacion.EsIdentificacionFiscalValida</c>): la forma que exige la función.
    /// </param>
    Task<RespuestaCotejoCif> CotejarAsync(string cifNormalizado, CancellationToken cancellationToken = default);
}

/// <summary>Qué respondió la función, sin más detalle del que ella misma da.</summary>
public enum ResultadoCotejoCif
{
    /// <summary>
    /// Una sola forma para «no existe», «existe pero no se revela» (autónomo, Tenant TEC suspendido o sin una sola Empresa
    /// propia) y «no participa»: la función no las distingue y la aplicación tampoco.
    /// </summary>
    SinCoincidencia,

    /// <summary>El CIF es de un Tenant TEC que participa: solo razón social y CIF.</summary>
    Coincidencia,

    /// <summary>
    /// La función rechazó el cotejo por uno de los dos límites (54000) antes de buscar: no dice si el CIF existía.
    /// </summary>
    LimiteSuperado,

    /// <summary>La función negó el cotejo (42501): sin contexto firmado o sin la línea Inbound vigente.</summary>
    Denegado,
}

/// <summary>La respuesta del cotejo. <see cref="RazonSocial"/> y <see cref="Cif"/> solo con <see cref="ResultadoCotejoCif.Coincidencia"/>.</summary>
public sealed record RespuestaCotejoCif(ResultadoCotejoCif Resultado, string? RazonSocial = null, string? Cif = null)
{
    public static RespuestaCotejoCif SinCoincidencia { get; } = new(ResultadoCotejoCif.SinCoincidencia);

    public static RespuestaCotejoCif LimiteSuperado { get; } = new(ResultadoCotejoCif.LimiteSuperado);

    public static RespuestaCotejoCif Denegado { get; } = new(ResultadoCotejoCif.Denegado);

    public static RespuestaCotejoCif Coincidencia(string razonSocial, string cif) =>
        new(ResultadoCotejoCif.Coincidencia, razonSocial, cif);
}
