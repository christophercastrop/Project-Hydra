using CaeManager.Domain.Common;

namespace CaeManager.Domain.Inbound.EvidenciasInbound;

/// <summary>Qué decide el Gestor CAE sobre un Documento original. Lista cerrada: la repite <c>CK_VeredictosInbound_Tipo</c>.</summary>
public enum TipoVeredictoInbound
{
    Validado,

    /// <summary>
    /// Rechazado con causa y motivo. «Marcar incompleto» es un rechazo con la causa «Incompleto» (DECISION_LOG 2026-12-10,
    /// B-22): no hay un tercer tipo.
    /// </summary>
    Rechazado,
}

/// <summary>
/// Por qué vía llega el veredicto. Lista cerrada: la repite <c>CK_VeredictosInbound_Via</c>. Las dos son de una persona, el
/// usuario del contexto firmado. El plan de backend de Inbound (§ 2) prevé también «sistema» (B-24) y «convalidado» (B-36):
/// entran con su propia regla de identidad, porque no las da una persona.
/// </summary>
public enum ViaVeredictoInbound
{
    Manual,
    Lote,
}

/// <summary>Ciclo de vida del veredicto previo. Lista cerrada: la repite <c>CK_VeredictosInbound_Estado</c>.</summary>
public enum EstadoVeredictoInbound
{
    /// <summary>Registrado y todavía dentro de la ventana de Deshacer: no tiene efectos.</summary>
    EnVentana,

    /// <summary>Deshecho dentro de la ventana por quien lo dio. No deja evidencia, ni copia, ni aviso.</summary>
    Deshecho,

    /// <summary>Pasada la ventana, sus efectos ya se aplicaron: la evidencia existe y la fila la nombra.</summary>
    Materializado,

    /// <summary>
    /// Pasada la ventana, sus efectos ya no pueden aplicarse (el original cambió o ya no se puede leer): no deja evidencia,
    /// ni copia, ni aviso, y libera el par para un veredicto nuevo. Sin esta salida, el veredicto quedaría en ventana para
    /// siempre y bloquearía su par.
    /// </summary>
    Descartado,
}

/// <summary>
/// Veredicto previo a la copia (B-22; R-2 del DECISION_LOG; plan de backend de Inbound del 2026-11-14, § 2 y § 4): lo que el
/// Gestor CAE del Tenant TCE decide sobre un Documento original del Tenant TEC leído por un contrato de acceso, antes de que
/// tenga efectos. Vive en el Tenant TCE, que es su Tenant propietario.
///
/// <para>
/// <b>Efectos diferidos.</b> El veredicto nace <see cref="EstadoVeredictoInbound.EnVentana"/> y no tiene efectos durante
/// <see cref="VentanaDeshacer"/>: ni evidencia, ni copia del binario, ni recálculo de la aptitud, ni aviso a la Empresa
/// contratista. Dentro de la ventana, quien lo dio puede deshacerlo (<see cref="Deshacer"/>). Pasada la ventana, se
/// materializa (<see cref="Materializar"/>): la evidencia se crea entonces, porque <c>EvidenciasInbound</c> no admite
/// <c>DELETE</c> y una evidencia ya creada no se puede deshacer.
/// </para>
///
/// <para>
/// <b>Sin archivo ni datos personales del otro Tenant.</b> Lleva el contrato, el Tenant TEC y el Documento original (sin FK:
/// son del Tenant TEC), el tipo elegido, las fechas que vio el Gestor CAE, la huella SHA-256 del binario que vio (para comprobar
/// al materializar que el original no cambió, ni sus fechas ni su archivo) y, si es un rechazo, su causa y su motivo. El
/// sujeto y el binario se leen al materializar.
/// </para>
///
/// <para>
/// <b>La base repite las reglas.</b> Los CHECK de <c>VeredictosInbound</c> y el disparador
/// <c>TR_VeredictosInbound_SoloAvanza</c> repiten este agregado para una escritura que se salte el dominio: la fila nace con
/// el momento del reloj de la base (con una tolerancia de <c>5 s</c> por el desfase entre la aplicación y la base) y a nombre
/// del usuario del contexto firmado, avanza una sola vez desde <see cref="EstadoVeredictoInbound.EnVentana"/>, deshacer exige
/// el mismo usuario y llegar como mucho a <see cref="EfectivoDesdeUtc"/> (≤ 10 s, R-2) según el reloj de la base, y
/// materializar exige haberlo pasado (&gt; 10 s), también según el reloj de la base, igual que descartarlo. La hora de cada transición es la del reloj de la base,
/// con la misma tolerancia. La evidencia de la materialización es del mismo par (contrato, Documento original).
/// </para>
/// </summary>
public class VeredictoInbound : EntidadConTenant, CaeManager.Domain.Auditoria.IPropiedadesSensiblesAuditoria,
    CaeManager.Domain.Auditoria.IAccionAuditoriaAlta, CaeManager.Domain.Auditoria.IAccionAuditoriaPropia
{
    // Solo campo: EF no lo mapea.
    private string? _accionAuditoria;

    string? CaeManager.Domain.Auditoria.IAccionAuditoriaPropia.ConsumirAccionAuditoria()
    {
        var accion = _accionAuditoria;
        _accionAuditoria = null;
        return accion;
    }

    string? CaeManager.Domain.Auditoria.IAccionAuditoriaAlta.AccionAuditoriaAlta =>
        Via == ViaVeredictoInbound.Lote && Tipo == TipoVeredictoInbound.Validado ? "Validado en lote" : null;

    // El motivo literal de un rechazo puede describir datos de salud (un certificado de aptitud), como el de la evidencia
    // que materializa: no llega en claro al historial de auditoría.
    IReadOnlyCollection<string> CaeManager.Domain.Auditoria.IPropiedadesSensiblesAuditoria.PropiedadesSensiblesAuditoria =>
        [nameof(MotivoRechazo), nameof(SelloAutorSha256), nameof(CriteriosIncumplidos), nameof(IdentidadConfirmada)];

    /// <summary>Plazo para deshacer un veredicto (R-2). La base lo repite en <c>CK_VeredictosInbound_Ventana</c>.</summary>
    public static readonly TimeSpan VentanaDeshacer = TimeSpan.FromSeconds(10);

    public const int LongitudMaximaMotivoRechazo = EvidenciaInbound.LongitudMaximaMotivoRechazo;

    public Guid ContratoAccesoId { get; private set; }

    /// <summary>El Tenant TEC del Documento original, tal como lo dio la lectura. Sin FK: es otro Tenant.</summary>
    public Guid TenantOrigenId { get; private set; }

    /// <summary>Nulo en decisiones anteriores a la captura de criterios. Cero indica una revisión sin fallos.</summary>
    public FallosValidacionInbound? CriteriosIncumplidos { get; private set; }
    public bool? IdentidadConfirmada { get; private set; }

    /// <summary>El Documento original en el Tenant TEC. Sin FK: es otro Tenant.</summary>
    public Guid DocumentoOrigenId { get; private set; }

    /// <summary>
    /// SHA-256 en hexadecimal minúsculo del binario que vio el Gestor CAE. Null solo si no se acreditó; un
    /// certificado de aptitud no pasa por el veredicto previo.
    /// </summary>
    public string? HuellaOriginalSha256 { get; private set; }

    /// <summary>El tipo del catálogo del Tenant TCE que eligió el Gestor CAE (FK compuesta).</summary>
    public Guid TipoDocumentoId { get; private set; }

    public TipoVeredictoInbound Tipo { get; private set; }
    public ViaVeredictoInbound Via { get; private set; }

    /// <summary>Solo en <see cref="TipoVeredictoInbound.Rechazado"/>.</summary>
    public CausaRechazoEvidenciaInbound? CausaRechazo { get; private set; }

    /// <summary>Solo en <see cref="TipoVeredictoInbound.Rechazado"/>.</summary>
    public string? MotivoRechazo { get; private set; }

    public DateOnly FechaEmisionVista { get; private set; }
    public DateOnly? FechaVencimientoVista { get; private set; }

    /// <summary>La base fija el corte de identidad del Cliente empresarial vigente al guardar el veredicto, también en lote.</summary>
    public long GeneracionIdentidadVista { get; private set; }

    /// <summary>Perfil, periodo y huella del requisito efectivo al decidir. Nulo si no se acreditaron.</summary>
    public string? CriterioOficial { get; private set; }

    public Guid RegistradoPorUsuarioId { get; private set; }
    public DateTime RegistradoEnUtc { get; private set; }

    /// <summary>
    /// SHA-256 del sello de seguridad que traía la sesión de quien decidió; nunca el sello, que firma
    /// enlaces y cookies. No cambia después del alta. Nulo si la sesión no lo traía o la decisión es anterior a la columna:
    /// el servidor no la aplica solo y queda para una persona.
    /// </summary>
    public string? SelloAutorSha256 { get; private set; }

    /// <summary>
    /// La primera vez que, pasada la ventana, el Documento original faltó en un listado bien leído con la autorización
    /// vigente. Nulo si no ha faltado o si después volvió a listarse. Una lectura que falla no lo cambia.
    /// </summary>
    public DateTime? OriginalFaltaDesdeUtc { get; private set; }

    /// <summary>
    /// <see cref="OriginalFaltaDesdeUtc"/> cuando la ausencia está confirmada. Mientras no lo está, la columna guarda una fecha
    /// de <see cref="AplazamientoSinConfirmar"/> en adelante, que no cuenta para ningún plazo.
    /// </summary>
    public DateTime? AusenciaConfirmadaDesdeUtc => OriginalFaltaDesdeUtc < InicioDeLoSinConfirmar ? OriginalFaltaDesdeUtc : null;

    private const int AplazamientoSinConfirmar = 1000;
    private static readonly DateTime InicioDeLoSinConfirmar = new(2500, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>Fin de la ventana de Deshacer: <see cref="RegistradoEnUtc"/> más <see cref="VentanaDeshacer"/>.</summary>
    public DateTime EfectivoDesdeUtc { get; private set; }

    public EstadoVeredictoInbound Estado { get; private set; }
    public DateTime? DeshechoEnUtc { get; private set; }
    public DateTime? MaterializadoEnUtc { get; private set; }
    public DateTime? DescartadoEnUtc { get; private set; }

    /// <summary>La evidencia que dejó la materialización (FK compuesta). Solo en <see cref="EstadoVeredictoInbound.Materializado"/>.</summary>
    public Guid? EvidenciaId { get; private set; }

    private VeredictoInbound()
    {
        // Requerido por EF Core.
    }

    /// <summary>Lo que el Gestor CAE vio y eligió: contrato, Tenant TEC, Documento original y su huella, tipo y fechas.</summary>
    public sealed record Objeto(
        Guid ContratoAccesoId, Guid TenantOrigenId, Guid DocumentoOrigenId, string? HuellaOriginalSha256, Guid TipoDocumentoId,
        DateOnly FechaEmision, DateOnly? FechaVencimiento)
    {
        public RevisionValidacionInbound Revision { get; init; }
    }

    public static VeredictoInbound Validar(Objeto objeto, ViaVeredictoInbound via, Guid usuarioId, DateTime ahoraUtc,
        string? criterioOficial = null, string? selloAutorSha256 = null) =>
        Nuevo(objeto, TipoVeredictoInbound.Validado, via, causa: null, motivo: null, usuarioId, ahoraUtc, criterioOficial,
            selloAutorSha256);

    /// <summary>Rechazo con causa tipificada y motivo literal, los dos obligatorios, como <see cref="EvidenciaInbound.Rechazar(CausaRechazoEvidenciaInbound, string, Guid, DateTime)"/>.</summary>
    public static VeredictoInbound Rechazar(
        Objeto objeto, ViaVeredictoInbound via, CausaRechazoEvidenciaInbound causa, string motivo, Guid usuarioId, DateTime ahoraUtc,
        string? criterioOficial = null, string? selloAutorSha256 = null)
    {
        if (!Enum.IsDefined(causa) || (causa == CausaRechazoEvidenciaInbound.Incompleto && via != ViaVeredictoInbound.Manual))
            throw new ArgumentException("La causa del rechazo no es válida.", nameof(causa));
        if (string.IsNullOrWhiteSpace(motivo))
            throw new ArgumentException("El motivo del rechazo es obligatorio.", nameof(motivo));
        if (motivo.Trim().Length > LongitudMaximaMotivoRechazo)
            throw new ArgumentException($"El motivo no puede superar {LongitudMaximaMotivoRechazo} caracteres.", nameof(motivo));
        return Nuevo(objeto, TipoVeredictoInbound.Rechazado, via, causa, motivo.Trim(), usuarioId, ahoraUtc, criterioOficial,
            selloAutorSha256);
    }

    private static VeredictoInbound Nuevo(
        Objeto objeto, TipoVeredictoInbound tipo, ViaVeredictoInbound via, CausaRechazoEvidenciaInbound? causa, string? motivo,
        Guid usuarioId, DateTime ahoraUtc, string? criterioOficial, string? selloAutorSha256)
    {
        ArgumentNullException.ThrowIfNull(objeto);
        ExigirId(objeto.ContratoAccesoId, "el contrato de acceso");
        ExigirId(objeto.TenantOrigenId, "el Tenant de la Empresa contratista");
        ExigirId(objeto.DocumentoOrigenId, "el Documento original");
        ExigirId(objeto.TipoDocumentoId, "el tipo de documento");
        ExigirId(usuarioId, "el usuario que da el veredicto");
        if (!Enum.IsDefined(via))
            throw new ArgumentException("La vía del veredicto no es válida.", nameof(via));
        if (objeto.HuellaOriginalSha256 is not null && !EvidenciaInbound.EsHuellaSha256(objeto.HuellaOriginalSha256))
            throw new ArgumentException("La huella del original debe ser un SHA-256 en hexadecimal minúsculo.", nameof(objeto));
        if (objeto.FechaVencimiento is { } vencimiento && vencimiento < objeto.FechaEmision)
            throw new ArgumentException("El vencimiento no puede ser anterior a la emisión.", nameof(objeto));
        if (selloAutorSha256 is not null && !EvidenciaInbound.EsHuellaSha256(selloAutorSha256))
            throw new ArgumentException("El sello de quien decide va como SHA-256 en hexadecimal minúsculo.", nameof(selloAutorSha256));
        ExigirUtc(ahoraUtc);

        if (!objeto.Revision.Admite(tipo == TipoVeredictoInbound.Validado)
            || (via == ViaVeredictoInbound.Lote && objeto.Revision != default))
            throw new ArgumentException("Revisión incompatible con la decisión.", nameof(objeto));

        return new VeredictoInbound
        {
            ContratoAccesoId = objeto.ContratoAccesoId,
            TenantOrigenId = objeto.TenantOrigenId,
            DocumentoOrigenId = objeto.DocumentoOrigenId,
            HuellaOriginalSha256 = objeto.HuellaOriginalSha256,
            TipoDocumentoId = objeto.TipoDocumentoId,
            CriteriosIncumplidos = objeto.Revision.Fallos,
            IdentidadConfirmada = objeto.Revision.IdentidadConfirmada,
            Tipo = tipo,
            Via = via,
            CausaRechazo = causa,
            MotivoRechazo = motivo,
            FechaEmisionVista = objeto.FechaEmision,
            FechaVencimientoVista = objeto.FechaVencimiento,
            CriterioOficial = criterioOficial,
            RegistradoPorUsuarioId = usuarioId,
            RegistradoEnUtc = ahoraUtc,
            SelloAutorSha256 = selloAutorSha256,
            EfectivoDesdeUtc = ahoraUtc + VentanaDeshacer,
            Estado = EstadoVeredictoInbound.EnVentana,
        };
    }

    /// <summary>
    /// Deshace el veredicto: solo quien lo dio, solo en ventana, no antes de registrarlo y como mucho en
    /// <see cref="EfectivoDesdeUtc"/> (≤ 10 s, R-2). Pasado el plazo, lo rechaza también la base con su propio reloj.
    /// </summary>
    public void Deshacer(Guid usuarioId, DateTime ahoraUtc)
    {
        ExigirUtc(ahoraUtc);
        if (Estado != EstadoVeredictoInbound.EnVentana)
            throw new InvalidOperationException("Solo un veredicto en su ventana se deshace.");
        if (usuarioId != RegistradoPorUsuarioId)
            throw new InvalidOperationException("Solo quien dio el veredicto lo deshace.");
        if (ahoraUtc < RegistradoEnUtc)
            throw new InvalidOperationException("Un veredicto no se deshace antes de registrarse.");
        if (ahoraUtc > EfectivoDesdeUtc)
            throw new InvalidOperationException("El plazo para deshacer el veredicto ha pasado.");

        Estado = EstadoVeredictoInbound.Deshecho;
        DeshechoEnUtc = ahoraUtc;
    }

    /// <summary>Anota que los efectos ya se aplicaron, con la evidencia que dejaron. Solo pasada la ventana (al menos 10 s y 1 µs).</summary>
    public void Materializar(Guid evidenciaId, DateTime ahoraUtc)
    {
        ExigirId(evidenciaId, "la evidencia que deja");
        ExigirUtc(ahoraUtc);
        if (Estado != EstadoVeredictoInbound.EnVentana)
            throw new InvalidOperationException("Solo un veredicto en su ventana se materializa.");
        if (!PasadaLaVentana(ahoraUtc))
            throw new InvalidOperationException("El veredicto no se materializa antes de que acabe su ventana.");

        Estado = EstadoVeredictoInbound.Materializado;
        MaterializadoEnUtc = ahoraUtc;
        EvidenciaId = evidenciaId;
    }

    /// <summary>
    /// Anota que, pasada la ventana, los efectos ya no pueden aplicarse: el veredicto no deja evidencia y el par queda libre
    /// para decidir de nuevo. El motivo queda en el registro de la aplicación, no en la Auditoría.
    /// </summary>
    public void Descartar(DateTime ahoraUtc)
    {
        ExigirUtc(ahoraUtc);
        if (Estado != EstadoVeredictoInbound.EnVentana)
            throw new InvalidOperationException("Solo un veredicto en su ventana se descarta.");
        if (!PasadaLaVentana(ahoraUtc))
            throw new InvalidOperationException("El veredicto no se descarta antes de que acabe su ventana: dentro de ella se deshace.");

        Estado = EstadoVeredictoInbound.Descartado;
        DescartadoEnUtc = ahoraUtc;
    }

    /// <summary>
    /// Primer paso: deja escrito que se va a confirmar una ausencia. El valor es distinto en cada intento, así que solo lo
    /// confirma quien lo escribió, y quien vea el original entretanto lo borra como cualquier otra marca.
    /// </summary>
    public void ProponerOriginalAusente(DateTime ahoraUtc)
    {
        ExigirAusenciaAnotable(ahoraUtc);
        if (AusenciaConfirmadaDesdeUtc is null)
            OriginalFaltaDesdeUtc = ahoraUtc.AddYears(AplazamientoSinConfirmar);
    }

    /// <summary>Anota la ausencia confirmada, si todavía no había una.</summary>
    public void AnotarOriginalAusente(DateTime ahoraUtc)
    {
        ExigirAusenciaAnotable(ahoraUtc);
        if (AusenciaConfirmadaDesdeUtc is null)
            OriginalFaltaDesdeUtc = ahoraUtc;
    }

    private void ExigirAusenciaAnotable(DateTime ahoraUtc)
    {
        ExigirUtc(ahoraUtc);
        if (Estado != EstadoVeredictoInbound.EnVentana || !PasadaLaVentana(ahoraUtc))
            throw new InvalidOperationException("Solo se anota la ausencia del original de un veredicto en ventana y vencido.");
    }

    /// <summary>El original volvió a listarse: la cuenta de <see cref="OriginalFaltaDesdeUtc"/> empieza de cero.</summary>
    public void AnotarOriginalPresente()
    {
        if (Estado != EstadoVeredictoInbound.EnVentana)
            throw new InvalidOperationException("Solo cambia un veredicto en su ventana.");
        OriginalFaltaDesdeUtc = null;
    }

    /// <summary><see cref="Descartar"/> por decisión de una persona: la acción de su fila de auditoría dice la causa.</summary>
    public void CerrarAMano(CausaCierreVeredictoInbound causa, DateTime ahoraUtc)
    {
        Descartar(ahoraUtc);
        _accionAuditoria = causa switch
        {
            CausaCierreVeredictoInbound.SinAutorizacion => CaeManager.Domain.Auditoria.RegistroAuditoria.AccionDecisionCerradaSinLectura,
            CausaCierreVeredictoInbound.SinArchivo => CaeManager.Domain.Auditoria.RegistroAuditoria.AccionDecisionCerradaSinArchivo,
            _ => CaeManager.Domain.Auditoria.RegistroAuditoria.AccionDecisionCerrada
        };
    }

    // PostgreSQL guarda microsegundos y Npgsql trunca los ticks sobrantes: un instante a menos de 1 µs del fin de la ventana
    // llega a la base igual que el fin, y el CHECK (estricto) lo rechazaría. Pasada la ventana es, por eso, al menos 1 µs
    // después de su fin, que tras truncar los dos queda siempre estrictamente después.
    /// <summary>¿Ha pasado la ventana de Deshacer en <paramref name="ahoraUtc"/>? Lo que exigen materializar y descartar.</summary>
    public bool PasadaLaVentana(DateTime ahoraUtc) => ahoraUtc >= EfectivoDesdeUtc.AddMicroseconds(1);
    private static void ExigirUtc(DateTime momento)
    {
        if (momento.Kind != DateTimeKind.Utc)
            throw new ArgumentException("El momento del veredicto va en UTC.", nameof(momento));
    }

    private static void ExigirId(Guid id, string que)
    {
        if (id == Guid.Empty)
            throw new ArgumentException($"El veredicto necesita {que}.");
    }
}
