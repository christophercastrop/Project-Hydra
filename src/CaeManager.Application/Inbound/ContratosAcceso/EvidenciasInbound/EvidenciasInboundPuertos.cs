using CaeManager.Application.Common.Archivos;
using CaeManager.Application.Inbound.ContratosAcceso.LecturaInbound;
using CaeManager.Domain.Inbound.EvidenciasInbound;

namespace CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;

/// <summary>Devuelve solo los identificadores confirmados del lote para el día de la pasada.</summary>
public delegate Task<Guid[]> ConfirmarLoteCaducidades(Guid[] evidencias, CancellationToken cancellationToken);

public interface IRevisionIdentidadInbound
{
    Task<bool> PendienteAsync(Guid evidenciaId, CancellationToken ct);
    Task<Guid?> TestigoDiferidoAsync(Guid evidenciaId, CancellationToken ct) => Task.FromResult<Guid?>(null);
}

public sealed record RevisionIdentidadVisible
{
    public required Guid EvidenciaId { get; init; }
    public Guid? TestigoDiferido { get; init; }
}

/// <summary>Estado de la escritura en la base actual. No concede autoridad para decidir sobre ningún documento.</summary>
public interface IDisponibilidadDevolucionCertificado
{
    Task<bool> EstaAbiertaAsync(CancellationToken cancellationToken);
}

public interface IEvidenciasInboundQueryContext
{
    IQueryable<EvidenciaInbound> EvidenciasInbound { get; }

    // Los contextos de simulación sin persistencia de cambios de identidad carecen de cola.
    IQueryable<Guid>? PendientesDeIdentidad => null;
    IQueryable<RevisionIdentidadVisible>? RevisionesVisibles => PendientesDeIdentidad?
        .Select(id => new RevisionIdentidadVisible { EvidenciaId = id });

    /// <summary>Solo para el Actor Sistema en un ámbito explícito del Tenant TCE. Una lectura fallida aborta la pasada.</summary>
    ConfirmarLoteCaducidades EvidenciasDeTrabajadoresParaCaducidades(DateOnly dia) =>
        throw new NotSupportedException("Este contexto no admite la lectura de caducidades de Inbound.");
}

/// <summary>Lectura sin seguimiento de los veredictos previos (B-22) del Tenant del contexto; la RLS repite el filtro.</summary>
public interface IVeredictosInboundQueryContext
{
    IQueryable<VeredictoInbound> VeredictosInbound { get; }
}

/// <summary>
/// Lectura del binario de un Documento original del Tenant de la Empresa contratista desde la petición del Tenant del
/// Cliente empresarial (Inbound M1, PR 4). El almacenamiento está particionado y cifrado por Tenant, así que el Tenant
/// propietario del archivo va explícito: es el <c>TenantContratistaId</c> del contrato de acceso, nunca una entrada del
/// usuario. Recibe el <see cref="ArchivoInboundDto"/> entero que devolvió <c>app_inbound_archivo_autorizado</c>, con el
/// Tenant propietario que la propia función tomó del contrato, y no un par libre (Tenant, cadena). Solo la consumen los
/// handlers que antes deciden la autoridad (<see cref="LecturaInbound.LecturaInboundAutoridad"/>), en Application, Web e
/// Infrastructure (<c>ConsumidoresDelLectorInboundAcotadosTests</c>). La implementa un adaptador del módulo Inbound
/// (<c>AdaptadorAlmacenOriginalesInbound</c>) sobre la lectura entre Tenants del almacén del Núcleo, que solo ese adaptador
/// consume (<c>AlmacenDeDiscoSoloPorSusPuertosTests</c>; ADR-013, K-3).
/// </summary>
public interface IAlmacenOriginalesInbound
{
    /// <summary>
    /// El contenido descifrado del original. <see cref="FileNotFoundException"/> si no tiene referencia, si la referencia
    /// no es de la carpeta de <see cref="ArchivoInboundDto.TenantPropietarioId"/> o si no existe. Sin la carpeta o sin permiso,
    /// los fallos de <see cref="AperturaDeArchivo.NoLlegoAAbrirse"/> que son del almacén y no del original.
    /// </summary>
    Task<Stream> AbrirOriginalAsync(ArchivoInboundDto archivo, CancellationToken cancellationToken = default);
}

/// <summary>Reglas comunes a quien abre un original Inbound: de qué Tenant es la referencia y con qué tipo MIME se sirve.</summary>
public static class OriginalesInbound
{
    /// <summary>
    /// ¿Es la referencia de la carpeta del Tenant de la Empresa contratista? Las referencias del almacenamiento empiezan por
    /// la carpeta de su Tenant propietario (<c>{tenantId:N}/archivo</c>). Una que no lo cumple no se abre: la función de
    /// la base devolvió algo que no es del Tenant del contrato, y servirla sería leer otra cosa con su autorización. La forma
    /// de la clave es la del almacén del Núcleo (<see cref="ClavesDeAlmacen.EsDeLaCarpetaDelTenant"/>).
    /// </summary>
    public static bool EsDelTenant(string referencia, Guid tenantPropietarioId) =>
        ClavesDeAlmacen.EsDeLaCarpetaDelTenant(referencia, tenantPropietarioId);

    /// <summary>
    /// ¿Se puede abrir esta apertura para el contrato cuyo Tenant de la Empresa contratista es
    /// <paramref name="tenantDelContrato"/>? El Tenant que devolvió la función tiene que ser el del contrato, y la referencia
    /// tiene que ser de su carpeta.
    /// </summary>
    public static bool EsDelTenantDelContrato(ArchivoInboundDto archivo, Guid tenantDelContrato) =>
        archivo.TenantPropietarioId == tenantDelContrato
        && archivo.ArchivoUrl is { } referencia
        && EsDelTenant(referencia, archivo.TenantPropietarioId);

    public static string TipoMime(string referencia) =>
        Path.GetExtension(referencia).ToLowerInvariant() switch
        {
            ".pdf" => "application/pdf",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".png" => "image/png",
            _ => "application/octet-stream",
        };

    public static async Task<byte[]> LeerAsync(
        IAlmacenOriginalesInbound almacen, ArchivoInboundDto archivo, CancellationToken cancellationToken)
    {
        await using var flujo = await almacen.AbrirOriginalAsync(archivo, cancellationToken);
        using var memoria = new MemoryStream();
        await flujo.CopyToAsync(memoria, cancellationToken);
        return memoria.ToArray();
    }
}

/// <summary>
/// Una evidencia Inbound, sin la referencia de su archivo: el binario se sirve aparte. <see cref="SujetoNombre"/> y
/// <see cref="SujetoDocumentoIdentidad"/> van a null en una evidencia de Empresa cuya Empresa contratista queda fuera del
/// ámbito de lectura de Empresas de quien lee (A-2).
/// </summary>
public record EvidenciaInboundDto(
    Guid Id,
    Guid ContratoAccesoId,
    Guid TenantOrigenId,
    Guid DocumentoOrigenId,
    Guid AutorizacionId,
    Guid TipoDocumentoId,
    string TipoDocumentoNombre,
    Guid? TrabajadorOrigenId,
    string? SujetoNombre,
    string? SujetoDocumentoIdentidad,
    DateOnly FechaEmision,
    DateOnly? FechaVencimiento,
    bool SoloConclusionAptitud,
    ConclusionAptitud? ConclusionAptitud,
    bool TieneArchivo,
    string? HuellaSha256,
    EstadoEvidenciaInbound Estado,
    CausaRechazoEvidenciaInbound? CausaRechazo,
    string? MotivoRechazo,
    Guid ValidadaPorUsuarioId,
    DateTime ValidadaEnUtc,
    Guid Version)
{
    public bool PendientePorIdentidad { get; init; }
    public RevisionValidacionInbound? Revision { get; init; }
}
