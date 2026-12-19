using CaeManager.Domain.Common;

namespace CaeManager.Domain.Inbound.PendientesValidacion;

/// <summary>
/// En qué punto está una entrada del índice de documentos por validar. Lista cerrada: la repiten el CHECK
/// <c>CK_PendientesValidacionInbound_Estado</c> y el disparador <c>TR_PendientesValidacionInbound_SoloAvanza</c>.
/// </summary>
public enum EstadoPendienteValidacionInbound
{
    /// <summary>Subido por la Empresa contratista y todavía sin veredicto del Tenant TCE: no se le reclama (IN-D7).</summary>
    PendienteDeVeredicto,

    /// <summary>El Tenant TCE ya dio su veredicto. Sale del índice; un rechazo se vuelve a reclamar (IN-D7).</summary>
    ConVeredicto,

    /// <summary>El Documento dejó de poder leerse por el contrato (retirado, sustituido, sin X-1). Sale del índice.</summary>
    Retirado,
}

/// <summary>
/// Entrada del índice de documentos por validar del Tenant TCE (B-21; IN-D7 y D-4 del plan de Inbound): un Documento que el
/// Tenant TEC subió, que el Tenant TCE puede leer por un contrato de acceso suyo y sobre el que aún no hay veredicto. Sirve
/// para que el selector de reclamación y la cola de «Documentación pendiente» sepan qué está subido sin validar sin leer el
/// Tenant TEC en cada consulta. Vive en el Tenant TCE, que es su Tenant propietario.
///
/// <para>
/// <b>Solo metadatos (D-4).</b> Ids, el instante de entrada y salida y el estado: ni archivo, ni referencia de archivo, ni
/// fechas del Documento, ni nombre, ni documento de identidad del sujeto, ni texto libre. Lo que la pantalla necesite enseñar
/// se lee por X-1, con su traza en el Tenant TEC. <see cref="DocumentoOrigenId"/> y <see cref="TrabajadorOrigenId"/> son ids
/// del Tenant TEC sin FK, como en <c>EvidenciaInbound</c>. <see cref="ContratoAccesoId"/> y <see cref="TipoDocumentoId"/> son
/// de este Tenant (FK compuestas). El Tenant TEC y la Empresa contratista salen del contrato y no se copian: así ningún lector
/// puede tomar de esta fila una coordenada de otro Tenant que el contrato no respalde.
/// </para>
///
/// <para>
/// <b>Solo avanza.</b> Nace <see cref="EstadoPendienteValidacionInbound.PendienteDeVeredicto"/> y pasa una sola vez a
/// <see cref="EstadoPendienteValidacionInbound.ConVeredicto"/> o a <see cref="EstadoPendienteValidacionInbound.Retirado"/>;
/// no se borra. Mientras está pendiente solo puede cambiar su tipo de documento (<see cref="CorresponderTipo"/>), porque la
/// correspondencia de tipos puede llegar o corregirse después de indexar. Si el mismo Documento vuelve a estar pendiente por
/// el mismo contrato, es otra fila: el índice único filtrado <c>IX_PendientesValidacionInbound_UnaPendiente</c> deja una sola
/// pendiente y hace idempotente la escritura del procesador (B-12b). Lo repiten en la base el disparador, los CHECK y los
/// privilegios por columna.
/// </para>
/// </summary>
public class PendienteValidacionInbound : EntidadConTenant
{
    /// <summary>El contrato de acceso de este Tenant TCE por el que se lee el Documento. De él salen el Tenant TEC y la Empresa contratista.</summary>
    public Guid ContratoAccesoId { get; private set; }

    /// <summary>El Documento en el Tenant TEC del contrato. Sin FK.</summary>
    public Guid DocumentoOrigenId { get; private set; }

    /// <summary>El sujeto: el Trabajador en el Tenant TEC (sin FK), o null si el Documento es de la Empresa contratista.</summary>
    public Guid? TrabajadorOrigenId { get; private set; }

    /// <summary>
    /// El tipo de documento del catálogo de este Tenant TCE que el Documento acredita, o null si todavía no hay
    /// correspondencia de tipos (B-21). Con él se cruza el requisito en el selector de reclamación. Puede llegar o corregirse
    /// mientras la entrada está pendiente.
    /// </summary>
    public Guid? TipoDocumentoId { get; private set; }

    /// <summary>Cuándo entró en el índice. Ordena la cola.</summary>
    public DateTime IndexadoEnUtc { get; private set; }

    /// <summary>Instante de la subida original en el Tenant TEC. Las entradas históricas pueden carecer de él.</summary>
    public DateTime? SubidoEnUtc { get; private set; }

    public EstadoPendienteValidacionInbound Estado { get; private set; }

    /// <summary>Cuándo salió del índice (veredicto o retirada). Null mientras está pendiente.</summary>
    public DateTime? ResueltoEnUtc { get; private set; }

    public bool EstaPendiente => Estado == EstadoPendienteValidacionInbound.PendienteDeVeredicto;

    private PendienteValidacionInbound()
    {
        // Requerido por EF Core.
    }

    /// <summary>Procedencia de la lectura: por qué contrato propio y qué Documento del Tenant TEC de ese contrato.</summary>
    public sealed record Procedencia(Guid ContratoAccesoId, Guid DocumentoOrigenId);

    /// <summary>Mete en el índice un Documento subido y sin veredicto.</summary>
    public static PendienteValidacionInbound Indexar(
        Procedencia procedencia,
        Guid? trabajadorOrigenId,
        Guid? tipoDocumentoId,
        DateTime ahoraUtc,
        DateTime? subidoEnUtc = null)
    {
        ArgumentNullException.ThrowIfNull(procedencia);
        ExigirId(procedencia.ContratoAccesoId, "el contrato de acceso");
        ExigirId(procedencia.DocumentoOrigenId, "el Documento de origen");
        if (trabajadorOrigenId == Guid.Empty)
            throw new ArgumentException("El Trabajador, si lo hay, debe tener id.", nameof(trabajadorOrigenId));
        ExigirTipo(tipoDocumentoId);
        ExigirUtc(ahoraUtc);
        if (subidoEnUtc is { } subida)
        {
            ExigirUtc(subida);
            if (subida > ahoraUtc)
                throw new ArgumentException("La subida no puede ser posterior a la indexación.", nameof(subidoEnUtc));
        }

        return new PendienteValidacionInbound
        {
            ContratoAccesoId = procedencia.ContratoAccesoId,
            DocumentoOrigenId = procedencia.DocumentoOrigenId,
            TrabajadorOrigenId = trabajadorOrigenId,
            TipoDocumentoId = tipoDocumentoId,
            IndexadoEnUtc = ahoraUtc,
            SubidoEnUtc = subidoEnUtc,
            Estado = EstadoPendienteValidacionInbound.PendienteDeVeredicto,
        };
    }

    /// <summary>
    /// Fija o corrige el tipo de documento del Tenant TCE mientras la entrada está pendiente: la correspondencia de tipos puede
    /// llegar después de indexar, y sin ella el selector no encuentra la entrada y se reclamaría lo ya subido (IN-D7).
    /// </summary>
    public void CorresponderTipo(Guid? tipoDocumentoId)
    {
        ExigirPendiente();
        ExigirTipo(tipoDocumentoId);
        TipoDocumentoId = tipoDocumentoId;
    }

    /// <summary>El Tenant TCE dio su veredicto: la entrada sale del índice.</summary>
    public void ResolverConVeredicto(DateTime ahoraUtc) => Resolver(EstadoPendienteValidacionInbound.ConVeredicto, ahoraUtc);

    /// <summary>El Documento ya no se lee por el contrato: la entrada sale del índice.</summary>
    public void Retirar(DateTime ahoraUtc) => Resolver(EstadoPendienteValidacionInbound.Retirado, ahoraUtc);

    private void Resolver(EstadoPendienteValidacionInbound estado, DateTime ahoraUtc)
    {
        ExigirPendiente();
        ExigirUtc(ahoraUtc);
        if (ahoraUtc < IndexadoEnUtc)
            throw new ArgumentException("La entrada no sale del índice antes de entrar.", nameof(ahoraUtc));

        Estado = estado;
        ResueltoEnUtc = ahoraUtc;
    }

    private void ExigirPendiente()
    {
        if (!EstaPendiente)
            throw new InvalidOperationException("La entrada ya salió del índice.");
    }

    private static void ExigirId(Guid id, string que)
    {
        if (id == Guid.Empty)
            throw new ArgumentException($"La entrada del índice necesita {que}.");
    }

    private static void ExigirTipo(Guid? tipoDocumentoId)
    {
        if (tipoDocumentoId == Guid.Empty)
            throw new ArgumentException("El tipo de documento, si lo hay, debe tener id.", nameof(tipoDocumentoId));
    }

    private static void ExigirUtc(DateTime ahoraUtc)
    {
        if (ahoraUtc.Kind != DateTimeKind.Utc || ahoraUtc == default)
            throw new ArgumentException("El instante debe ser UTC y no el valor por defecto.", nameof(ahoraUtc));
    }
}
