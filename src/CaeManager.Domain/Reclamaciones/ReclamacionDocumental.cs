using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;

namespace CaeManager.Domain.Reclamaciones;

/// <summary>
/// Registro de un lote de reclamación documental enviado al titular de la
/// documentación — agrupa varios Documentos que vencen en la misma ventana
/// (1 a 3 meses) en un único correo, en vez de uno por Documento (ver el
/// hilo de trabajo que originó esta feature: no se pueden mandar 30 correos
/// por cada vencimiento suelto). Append-only: una vez enviado no se edita ni
/// se borra, es el historial de qué se reclamó y cuándo.
///
/// Un mismo lote puede pedir, además de los que vencen, lo que no tiene fecha a la que
/// anclarse: un Documento «Sin confirmar» (una línea con <c>DocumentoId</c>) o un documento
/// que nunca se subió (una línea sin Documento, con su Tipo y a quién le falta:
/// <see cref="DocumentoQueFaltaPedido"/>). Cuentan igual: mismo registro y mismo efecto.
///
/// UltimaReclamacionFechaUtc (ver ObtenerLoteReclamacionQuery) se calcula
/// para que el Gestor CAE decida informado, no para bloquear: no existe ni
/// debe existir una guarda temporal que impida reclamar de nuevo el mismo
/// lote — reclamar otra vez puede ser una acción operativa legítima (DEC-17,
/// 2026-09-02). Un control técnico contra doble envío accidental o
/// concurrencia, si algún día se añade, no es esta regla ni la sustituye.
///
/// El titular es polimórfico y excluyente, mismo patrón que
/// <see cref="Documento"/> (una y solo una ancla informada):
/// <list type="bullet">
/// <item><see cref="ClienteId"/> — reclamación de documentos de Trabajador,
/// cuyo titular es la Empresa contraparte dueña del Centro donde están
/// asignados (ver ObtenerLoteReclamacionQuery);</item>
/// <item><see cref="EmpresaId"/> — reclamación de documentos de empresa,
/// cuyo titular es la propia Empresa contraparte a la que pertenecen (DEC-7,
/// caso literal "todos los documentos de empresa de una empresa"), o de
/// documentos de los Trabajadores que esa Empresa emplea, reclamados con
/// «Gestionar» (<see cref="ParaEmpresaEmpleadora"/>).</item>
/// </list>
/// Las dos anclas repuntan contra <c>Empresas</c> (ADR-011: Empresa es una
/// entidad única sin rol; "Cliente" y "proveedora" son posiciones en una
/// RelacionEmpresarial, no tipos distintos) — se guardan por separado, y no
/// como un par (TitularId, Ambito), porque una misma Empresa puede ocupar
/// las dos posiciones a la vez y colapsarlas haría indistinguibles dos
/// reclamaciones con significado y alcance distintos.
///
/// MVP1 es solo vista previa + envío manual por el Gestor CAE — no hay
/// todavía un job en segundo plano que envíe solo (decisión explícita del
/// usuario, 2026-08-08).
/// </summary>
public class ReclamacionDocumental : EntidadBase, CaeManager.Domain.Auditoria.IPropiedadesSensiblesAuditoria
{
    // Mismo criterio que DEC-37: el registro de auditoría dice quién cambió la fila y cuándo, sin copiar estos textos. La
    // marca es del Núcleo; el interceptor no nombra este tipo (ADR-013).
    IReadOnlyCollection<string> CaeManager.Domain.Auditoria.IPropiedadesSensiblesAuditoria.PropiedadesSensiblesAuditoria =>
        [nameof(DestinatarioEmail)];

    public const int LongitudMaximaDestinatarioEmail = 500;

    private readonly List<ReclamacionDocumentalDocumento> _documentos = [];

    /// <summary>Empresa contraparte en posición de cliente, cuando la reclamación agrupa documentos de Trabajador. Null en una reclamación de ámbito Empresa.</summary>
    public Guid? ClienteId { get; private set; }

    /// <summary>Empresa contraparte titular de los documentos de empresa reclamados. Null en una reclamación de ámbito Trabajador.</summary>
    public Guid? EmpresaId { get; private set; }

    public Guid EnviadoPorUsuarioId { get; private set; }

    /// <summary>
    /// Snapshot del/los email(s) usados en el envío (varios destinatarios se
    /// unen con "; ") — no una referencia viva al usuario de portal, para que
    /// el historial no cambie de significado si ese contacto cambia de email
    /// después.
    /// </summary>
    public string DestinatarioEmail { get; private set; } = string.Empty;

    public DateTime FechaEnvioUtc { get; private set; }

    /// <summary>
    /// Identificador de la conversación generada en Comunicaciones si se envió por un buzón conectado (P3-33, Fase A). Null si se envió por IEmailService (sin buzón) o en reclamaciones históricas.
    /// </summary>
    public Guid? ConversacionId { get; private set; }

    public IReadOnlyList<ReclamacionDocumentalDocumento> Documentos => _documentos.AsReadOnly();

    /// <summary>
    /// Qué ancla está informada — derivado, nunca persistido: el ámbito ES
    /// cuál de las dos columnas tiene valor, y guardarlo aparte permitiría
    /// que se contradijeran.
    /// </summary>
    public AmbitoAplicacion AmbitoTitular =>
        ClienteId is not null ? AmbitoAplicacion.Cliente : AmbitoAplicacion.Empresa;

    /// <summary>La Empresa a la que se le reclamó, sea cual sea la posición que ocupa — para los lectores que solo necesitan "a quién".</summary>
    public Guid TitularId => ClienteId ?? EmpresaId!.Value;

    private ReclamacionDocumental()
    {
    }

    private ReclamacionDocumental(
        Guid? clienteId, Guid? empresaId, Guid enviadoPorUsuarioId, string destinatarioEmail, DateTime fechaEnvioUtc,
        IEnumerable<Guid> documentoIds, Guid? conversacionId, IEnumerable<DocumentoQueFaltaPedido>? documentosQueFaltan,
        bool documentosDeTrabajadores = false)
    {
        if (enviadoPorUsuarioId == Guid.Empty)
            throw new ArgumentException("La reclamación debe registrar quién la envió.", nameof(enviadoPorUsuarioId));
        if (string.IsNullOrWhiteSpace(destinatarioEmail))
            throw new ArgumentException("La reclamación debe tener al menos un destinatario.", nameof(destinatarioEmail));

        var destinatarioNormalizado = destinatarioEmail.Trim();
        if (destinatarioNormalizado.Length > LongitudMaximaDestinatarioEmail)
            throw new ArgumentException(
                $"El destinatario no puede superar {LongitudMaximaDestinatarioEmail} caracteres.", nameof(destinatarioEmail));

        var idsUnicos = documentoIds.Distinct().ToList();
        var faltanUnicos = (documentosQueFaltan ?? []).Distinct().ToList();
        if (idsUnicos.Count == 0 && faltanUnicos.Count == 0)
            throw new ArgumentException("La reclamación debe incluir al menos un documento.", nameof(documentoIds));

        // Un documento de Empresa que falta no lleva Trabajador, y uno de Trabajador sí: en una reclamación de ámbito
        // Cliente (documentos de Trabajador) todo lo que falta es de un Trabajador; en una de ámbito Empresa, de la Empresa,
        // salvo la de documentos de sus Trabajadores (ParaEmpresaEmpleadora), donde lo que falta de un Trabajador lo nombra y lo
        // que falta de la propia Empresa (reclamación por acceso, 2026-10-19: lo de la Empresa y lo de sus Trabajadores salen en
        // un solo correo) va sin Trabajador.
        if (clienteId is not null && faltanUnicos.Any(f => f.TrabajadorId is null))
            throw new ArgumentException("Un documento que falta en una reclamación a un cliente debe indicar a qué trabajador le falta.", nameof(documentosQueFaltan));
        if (empresaId is not null && !documentosDeTrabajadores && faltanUnicos.Any(f => f.TrabajadorId is not null))
            throw new ArgumentException("Un documento que falta en una reclamación a una empresa es de la empresa, no de un trabajador.", nameof(documentosQueFaltan));

        ClienteId = clienteId;
        EmpresaId = empresaId;
        EnviadoPorUsuarioId = enviadoPorUsuarioId;
        DestinatarioEmail = destinatarioNormalizado;
        FechaEnvioUtc = fechaEnvioUtc;
        ConversacionId = conversacionId;

        foreach (var documentoId in idsUnicos)
            _documentos.Add(new ReclamacionDocumentalDocumento(Id, documentoId));

        foreach (var falta in faltanUnicos)
            _documentos.Add(ReclamacionDocumentalDocumento.DeDocumentoQueFalta(Id, falta.TipoDocumentoId, falta.TrabajadorId));
    }

    /// <summary>Reclamación de documentos de Trabajador, dirigida a la Empresa contraparte en posición de cliente.</summary>
    /// <param name="documentosQueFaltan">Documentos de Trabajador que nunca se subieron y se piden en el mismo correo (no hay Documento: los identifica el Tipo y a quién le falta).</param>
    public static ReclamacionDocumental ParaCliente(
        Guid clienteId, Guid enviadoPorUsuarioId, string destinatarioEmail, DateTime fechaEnvioUtc,
        IEnumerable<Guid> documentoIds, Guid? conversacionId = null, IEnumerable<DocumentoQueFaltaPedido>? documentosQueFaltan = null)
    {
        if (clienteId == Guid.Empty)
            throw new ArgumentException("La reclamación debe pertenecer a un cliente.", nameof(clienteId));

        return new ReclamacionDocumental(
            clienteId, null, enviadoPorUsuarioId, destinatarioEmail, fechaEnvioUtc, documentoIds, conversacionId, documentosQueFaltan);
    }

    /// <summary>Reclamación de documentos de empresa, dirigida a la Empresa contraparte titular de esos documentos (DEC-7).</summary>
    /// <param name="documentosQueFaltan">Documentos de la Empresa que nunca se subieron y se piden en el mismo correo (sin Trabajador: el sujeto es esta Empresa).</param>
    public static ReclamacionDocumental ParaEmpresa(
        Guid empresaId, Guid enviadoPorUsuarioId, string destinatarioEmail, DateTime fechaEnvioUtc,
        IEnumerable<Guid> documentoIds, Guid? conversacionId = null, IEnumerable<DocumentoQueFaltaPedido>? documentosQueFaltan = null)
    {
        if (empresaId == Guid.Empty)
            throw new ArgumentException("La reclamación debe pertenecer a una empresa.", nameof(empresaId));

        return new ReclamacionDocumental(
            null, empresaId, enviadoPorUsuarioId, destinatarioEmail, fechaEnvioUtc, documentoIds, conversacionId, documentosQueFaltan);
    }

    /// <summary>
    /// Reclamación de documentos de Trabajador dirigida a la Empresa que los emplea (decisión de Chris, 2026-10-18: «Gestionar»
    /// reclama los documentos de un Trabajador a su Empresa, nunca al Trabajador, y al contacto de su Delegación cuando lo
    /// hay). Se ancla por <see cref="EmpresaId"/>, como la de documentos de empresa, porque el titular es esa Empresa; lo
    /// que cambia es que lo que falta de un Trabajador lo nombra. En la reclamación por acceso (2026-10-19) el mismo correo
    /// puede pedir también un documento que falta a la propia Empresa: esa línea va sin Trabajador.
    /// </summary>
    public static ReclamacionDocumental ParaEmpresaEmpleadora(
        Guid empresaId, Guid enviadoPorUsuarioId, string destinatarioEmail, DateTime fechaEnvioUtc,
        IEnumerable<Guid> documentoIds, Guid? conversacionId = null, IEnumerable<DocumentoQueFaltaPedido>? documentosQueFaltan = null)
    {
        if (empresaId == Guid.Empty)
            throw new ArgumentException("La reclamación debe pertenecer a una empresa.", nameof(empresaId));

        return new ReclamacionDocumental(
            null, empresaId, enviadoPorUsuarioId, destinatarioEmail, fechaEnvioUtc, documentoIds, conversacionId, documentosQueFaltan,
            documentosDeTrabajadores: true);
    }
}
