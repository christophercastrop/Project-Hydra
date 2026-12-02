using CaeManager.Domain.Common;

namespace CaeManager.Domain.Inbound.PendientesValidacion;

/// <summary>
/// En qué punto está una entrada del índice de pendientes de validar. Lista cerrada: la repite el CHECK
/// <c>CK_PendientesValidacionInbound_Estado</c>.
/// </summary>
public enum EstadoPendienteValidacionInbound
{
    /// <summary>Subido por la Empresa contratista y todavía sin veredicto del Tenant TCE: no se le reclama (IN-D7).</summary>
    PendienteDeVeredicto,

    /// <summary>El Tenant TCE ya dio su veredicto (aceptado o rechazado). Sale del índice; un rechazo se vuelve a reclamar.</summary>
    ConVeredicto,

    /// <summary>El Documento dejó de poder leerse por el contrato (retirado, sustituido, sin X-1). Sale del índice.</summary>
    Retirado,
}

/// <summary>
/// Entrada del índice de documentos por validar del Tenant TCE (B-21; IN-D7 y D-4 del plan de Inbound): un Documento que el
/// Tenant TEC subió, que el Tenant TCE puede leer por un contrato de acceso suyo y sobre el que aún no hay veredicto. Sirve
/// para que «Documentación pendiente» y el reclamo diario sepan qué está subido sin validar sin leer el Tenant TEC en cada
/// consulta. Vive en el Tenant TCE, que es su Tenant propietario.
///
/// <para>
/// <b>Solo metadatos (D-4).</b> Ids, fechas del Documento y estado: ni archivo, ni referencia de archivo, ni nombre, ni
/// documento de identidad del sujeto. Lo que la pantalla necesite enseñar se lee por X-1, con su traza en el Tenant TEC.
/// <see cref="TenantOrigenId"/>, <see cref="DocumentoOrigenId"/> y <see cref="TrabajadorOrigenId"/> son ids del Tenant TEC
/// sin FK, como en <c>EvidenciaInbound</c>. <see cref="ContratoAccesoId"/> y <see cref="TipoDocumentoId"/> son de este
/// Tenant (FK compuestas); la Empresa contratista sale del contrato y no se copia.
/// </para>
///
/// <para>
/// <b>Solo avanza.</b> Nace <see cref="EstadoPendienteValidacionInbound.PendienteDeVeredicto"/> y pasa una sola vez a
/// <see cref="EstadoPendienteValidacionInbound.ConVeredicto"/> o a <see cref="EstadoPendienteValidacionInbound.Retirado"/>;
/// no se borra. Si el mismo Documento vuelve a estar pendiente por el mismo contrato, es otra fila (un índice único filtrado
/// deja una sola pendiente). Lo repiten en la base un disparador, los CHECK y los privilegios por columna.
/// </para>
/// </summary>
public class PendienteValidacionInbound : EntidadConTenant
{
    /// <summary>El contrato de acceso de este Tenant TCE por el que se lee el Documento.</summary>
    public Guid ContratoAccesoId { get; private set; }

    /// <summary>El Tenant TEC, propietario del Documento. Sin FK.</summary>
    public Guid TenantOrigenId { get; private set; }

    /// <summary>El Documento en el Tenant TEC. Sin FK.</summary>
    public Guid DocumentoOrigenId { get; private set; }

    /// <summary>El sujeto: el Trabajador en el Tenant TEC (sin FK), o null si el Documento es de la Empresa contratista.</summary>
    public Guid? TrabajadorOrigenId { get; private set; }

    /// <summary>
    /// El tipo de documento del catálogo de este Tenant TCE que el Documento acredita, o null si todavía no hay
    /// correspondencia de tipos (B-21). Con él se cruza el requisito en el selector de reclamación.
    /// </summary>
    public Guid? TipoDocumentoId { get; private set; }

    public DateOnly FechaEmision { get; private set; }
    public DateOnly? FechaVencimiento { get; private set; }

    /// <summary>Cuándo entró en el índice. Ordena la cola.</summary>
    public DateTime IndexadoEnUtc { get; private set; }

    public EstadoPendienteValidacionInbound Estado { get; private set; }

    /// <summary>Cuándo salió del índice (veredicto o retirada). Null mientras está pendiente.</summary>
    public DateTime? ResueltoEnUtc { get; private set; }

    public bool EstaPendiente => Estado == EstadoPendienteValidacionInbound.PendienteDeVeredicto;

    private PendienteValidacionInbound()
    {
        // Requerido por EF Core.
    }

    /// <summary>Procedencia de la lectura: por qué contrato propio, de qué Tenant TEC y de qué Documento.</summary>
    public sealed record Procedencia(Guid ContratoAccesoId, Guid TenantOrigenId, Guid DocumentoOrigenId);

    /// <summary>
    /// Mete en el índice un Documento subido y sin veredicto. Que el Tenant TEC no sea el propio Tenant no se puede comprobar
    /// aquí (el interceptor sella <see cref="EntidadConTenant.TenantId"/> al guardar): lo repite el CHECK
    /// <c>CK_PendientesValidacionInbound_OrigenEnOtroTenant</c>.
    /// </summary>
    public static PendienteValidacionInbound Indexar(
        Procedencia procedencia,
        Guid? trabajadorOrigenId,
        Guid? tipoDocumentoId,
        DateOnly fechaEmision,
        DateOnly? fechaVencimiento,
        DateTime ahoraUtc)
    {
        ArgumentNullException.ThrowIfNull(procedencia);
        ExigirId(procedencia.ContratoAccesoId, "el contrato de acceso");
        ExigirId(procedencia.TenantOrigenId, "el Tenant de la Empresa contratista");
        ExigirId(procedencia.DocumentoOrigenId, "el Documento de origen");
        if (trabajadorOrigenId == Guid.Empty)
            throw new ArgumentException("El Trabajador, si lo hay, debe tener id.", nameof(trabajadorOrigenId));
        if (tipoDocumentoId == Guid.Empty)
            throw new ArgumentException("El tipo de documento, si lo hay, debe tener id.", nameof(tipoDocumentoId));
        if (fechaVencimiento is not null && fechaVencimiento < fechaEmision)
            throw new ArgumentException("El vencimiento no puede ser anterior a la emisión.", nameof(fechaVencimiento));

        return new PendienteValidacionInbound
        {
            ContratoAccesoId = procedencia.ContratoAccesoId,
            TenantOrigenId = procedencia.TenantOrigenId,
            DocumentoOrigenId = procedencia.DocumentoOrigenId,
            TrabajadorOrigenId = trabajadorOrigenId,
            TipoDocumentoId = tipoDocumentoId,
            FechaEmision = fechaEmision,
            FechaVencimiento = fechaVencimiento,
            IndexadoEnUtc = ahoraUtc,
            Estado = EstadoPendienteValidacionInbound.PendienteDeVeredicto,
        };
    }

    /// <summary>El Tenant TCE dio su veredicto: la entrada sale del índice.</summary>
    public void ResolverConVeredicto(DateTime ahoraUtc) => Resolver(EstadoPendienteValidacionInbound.ConVeredicto, ahoraUtc);

    /// <summary>El Documento ya no se lee por el contrato: la entrada sale del índice.</summary>
    public void Retirar(DateTime ahoraUtc) => Resolver(EstadoPendienteValidacionInbound.Retirado, ahoraUtc);

    private void Resolver(EstadoPendienteValidacionInbound estado, DateTime ahoraUtc)
    {
        if (!EstaPendiente)
            throw new InvalidOperationException("La entrada ya salió del índice.");
        if (ahoraUtc < IndexadoEnUtc)
            throw new ArgumentException("La entrada no sale del índice antes de entrar.", nameof(ahoraUtc));

        Estado = estado;
        ResueltoEnUtc = ahoraUtc;
    }

    private static void ExigirId(Guid id, string que)
    {
        if (id == Guid.Empty)
            throw new ArgumentException($"La entrada del índice necesita {que}.");
    }
}
