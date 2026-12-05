using CaeManager.Domain.Common;

namespace CaeManager.Domain.Inbound.AccesoFisico;

/// <summary>
/// Credencial de acceso físico de un Trabajador de una Empresa contratista (plan de control de acceso físico, AF-02;
/// decisión M8: una por Trabajador y Tenant TCE). Vive en el Tenant TCE, que es su Tenant propietario: la emite el Gestor
/// CAE para que el Trabajador entre a los Centros de ese Tenant, y otro Tenant TCE que acredite al mismo Trabajador tiene la
/// suya, que este no ve.
///
/// <para>
/// <b>Procedencia sin FK hacia el otro Tenant.</b> <see cref="TenantOrigenId"/> (el Tenant TEC de la Empresa contratista) y
/// <see cref="TrabajadorOrigenId"/> son identificadores del otro Tenant, no claves foráneas, como en
/// <c>EvidenciaInbound</c>: RLS no deja ver sus filas y la credencial tiene que sobrevivir a que el Trabajador cambie o
/// desaparezca en su Tenant. Por lo mismo el sujeto es una instantánea (<see cref="SujetoNombre"/>,
/// <see cref="SujetoDocumentoIdentidad"/>).
/// </para>
///
/// <para>
/// <b>Serie.</b> La primera credencial del Trabajador en el Tenant TCE nace en 1, y la serie sube en cada
/// <see cref="Regenerar"/>: el QR firmado de AF-03 lleva la serie, y una serie anterior deja de valer al instante. Una
/// credencial <see cref="EstadoCredencialAcceso.Revocada"/> o <see cref="EstadoCredencialAcceso.Caducada"/> no se reactiva:
/// se emite otra (fila nueva, otro Id) con la serie siguiente a la más alta que el Trabajador tuvo en ese Tenant TCE, de modo
/// que el carné nuevo nunca repite la serie de uno perdido (decisiones n.º 12 y 13 de Chris del 2026-12-05: un carné perdido
/// se revoca siempre y se emite uno nuevo con otra serie). El índice único parcial de la tabla solo admite una
/// <see cref="EstadoCredencialAcceso.Emitida"/> por Trabajador y Tenant TCE; la serie no es única en la base (dos emisiones
/// simultáneas tras una revocación calcularían la misma, y el índice deja pasar solo una).
/// </para>
///
/// <para>
/// <b>Sin texto libre.</b> El motivo de revocación es un enum cerrado (<see cref="MotivoRevocacionCredencial"/>): la
/// credencial no guarda razones escritas, que acabarían siendo datos personales o de salud en una tabla que lee la
/// portería. Esta entidad no firma ni genera QR (AF-03) ni registra entradas (AF-06).
/// </para>
/// </summary>
public class CredencialAcceso : EntidadBase, CaeManager.Domain.Auditoria.IPropiedadesSensiblesAuditoria,
    CaeManager.Domain.Auditoria.IAccionAuditoriaPropia, CaeManager.Domain.Auditoria.IAccionAuditoriaAlta
{
    // Solo campo: sin propiedad, EF no lo mapea y nunca llega a la base de datos (patrón de ContratoAcceso). Regenerar y
    // Revocar dejan su acción de negocio en la fila de auditoría; emitir, la suya en el alta (IAccionAuditoriaAlta).
    private string? _accionAuditoria;

    // Toda alta de una credencial es una emisión: no hay otra fábrica.
    string? CaeManager.Domain.Auditoria.IAccionAuditoriaAlta.AccionAuditoriaAlta =>
        CaeManager.Domain.Auditoria.RegistroAuditoria.AccionCredencialEmitida;

    string? CaeManager.Domain.Auditoria.IAccionAuditoriaPropia.ConsumirAccionAuditoria()
    {
        var accion = _accionAuditoria;
        _accionAuditoria = null;
        return accion;
    }

    // La instantánea del Trabajador (nombre y documento, de otro Tenant) no llega en claro al historial de auditoría:
    // cae_app_soporte lee RegistrosAuditoria aunque no pueda leer esta tabla. La marca es del Núcleo; el interceptor
    // no nombra este tipo.
    IReadOnlyCollection<string> CaeManager.Domain.Auditoria.IPropiedadesSensiblesAuditoria.PropiedadesSensiblesAuditoria =>
        [nameof(SujetoNombre), nameof(SujetoDocumentoIdentidad)];

    public const int LongitudMaximaSujetoNombre = 300;
    public const int LongitudMaximaDocumentoIdentidad = 50;

    public Guid TenantOrigenId { get; private set; }
    public Guid TrabajadorOrigenId { get; private set; }

    public string SujetoNombre { get; private set; } = string.Empty;
    public string? SujetoDocumentoIdentidad { get; private set; }

    /// <summary>
    /// La siguiente a la más alta que el Trabajador tuvo en este Tenant TCE (1 la primera vez), y sube al regenerar. Lo que
    /// firma el QR junto con el Id.
    /// </summary>
    public int Serie { get; private set; }

    public EstadoCredencialAcceso Estado { get; private set; }

    public Guid EmitidaPorUsuarioId { get; private set; }
    public DateTime EmitidaEnUtc { get; private set; }

    /// <summary>Última regeneración, si hubo alguna. La serie anterior dejó de valer en ese momento.</summary>
    public DateTime? RegeneradaEnUtc { get; private set; }
    public Guid? RegeneradaPorUsuarioId { get; private set; }

    public MotivoRevocacionCredencial? MotivoRevocacion { get; private set; }
    public DateTime? RevocadaEnUtc { get; private set; }
    public Guid? RevocadaPorUsuarioId { get; private set; }

    public DateTime? CaducadaEnUtc { get; private set; }

    private CredencialAcceso()
    {
    }

    /// <summary>Instantánea del sujeto: el Trabajador en el Tenant TEC, tal como lo conoce la evidencia que lo acredita.</summary>
    public sealed record Sujeto(Guid TenantOrigenId, Guid TrabajadorOrigenId, string Nombre, string? DocumentoIdentidad);

    /// <param name="serieAnterior">
    /// La serie más alta que el Trabajador tuvo en una credencial de este Tenant TCE, de cualquier estado
    /// (<see cref="ICredencialAccesoRepository.ObtenerUltimaSerieDelTrabajadorAsync"/>); nula si nunca tuvo ninguna. Sin valor por
    /// defecto a propósito: quien emite tiene que decir de dónde sale la serie.
    /// </param>
    public static CredencialAcceso Emitir(Sujeto sujeto, Guid emitidaPorUsuarioId, DateTime emitidaEnUtc, int? serieAnterior)
    {
        ArgumentNullException.ThrowIfNull(sujeto);
        ExigirId(sujeto.TenantOrigenId, "el Tenant de la Empresa contratista");
        ExigirId(sujeto.TrabajadorOrigenId, "el Trabajador");
        ExigirId(emitidaPorUsuarioId, "el usuario que emite");
        ValidarSujeto(sujeto.Nombre, sujeto.DocumentoIdentidad);
        if (serieAnterior is < 1 or int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(serieAnterior), "La serie anterior empieza en 1 y tiene que admitir una siguiente.");

        return new CredencialAcceso
        {
            TenantOrigenId = sujeto.TenantOrigenId,
            TrabajadorOrigenId = sujeto.TrabajadorOrigenId,
            SujetoNombre = sujeto.Nombre.Trim(),
            SujetoDocumentoIdentidad = LimpiarDocumento(sujeto.DocumentoIdentidad),
            Serie = (serieAnterior ?? 0) + 1,
            Estado = EstadoCredencialAcceso.Emitida,
            EmitidaPorUsuarioId = emitidaPorUsuarioId,
            EmitidaEnUtc = emitidaEnUtc,
        };
    }

    /// <summary>
    /// Invalida la serie anterior: sube la serie y refresca la instantánea del sujeto (un nombre o un documento corregido
    /// en el Tenant TEC llega al carné nuevo). Solo una credencial <see cref="EstadoCredencialAcceso.Emitida"/>; una
    /// revocada o caducada no vuelve, se emite otra.
    /// </summary>
    public void Regenerar(string nombre, string? documentoIdentidad, Guid usuarioId, DateTime momentoUtc)
    {
        ExigirId(usuarioId, "el usuario que regenera");
        ValidarSujeto(nombre, documentoIdentidad);
        if (Estado != EstadoCredencialAcceso.Emitida)
            throw new InvalidOperationException("Solo una credencial emitida se regenera.");

        Serie++;
        SujetoNombre = nombre.Trim();
        SujetoDocumentoIdentidad = LimpiarDocumento(documentoIdentidad);
        RegeneradaEnUtc = momentoUtc;
        RegeneradaPorUsuarioId = usuarioId;
        _accionAuditoria = CaeManager.Domain.Auditoria.RegistroAuditoria.AccionCredencialRegenerada;
    }

    public void Revocar(MotivoRevocacionCredencial motivo, Guid usuarioId, DateTime momentoUtc)
    {
        if (!Enum.IsDefined(motivo))
            throw new ArgumentException("El motivo de la revocación no es válido.", nameof(motivo));
        ExigirId(usuarioId, "el usuario que revoca");
        if (Estado != EstadoCredencialAcceso.Emitida)
            throw new InvalidOperationException("Solo una credencial emitida se revoca.");

        Estado = EstadoCredencialAcceso.Revocada;
        MotivoRevocacion = motivo;
        RevocadaEnUtc = momentoUtc;
        RevocadaPorUsuarioId = usuarioId;
        _accionAuditoria = CaeManager.Domain.Auditoria.RegistroAuditoria.AccionCredencialRevocada;
    }

    /// <summary>Paso por vencimiento, sin usuario: lo da una regla de la plataforma, no una persona.</summary>
    public void Caducar(DateTime momentoUtc)
    {
        if (Estado != EstadoCredencialAcceso.Emitida)
            throw new InvalidOperationException("Solo una credencial emitida caduca.");

        Estado = EstadoCredencialAcceso.Caducada;
        CaducadaEnUtc = momentoUtc;
    }

    private static void ValidarSujeto(string nombre, string? documentoIdentidad)
    {
        if (string.IsNullOrWhiteSpace(nombre))
            throw new ArgumentException("La credencial necesita el nombre de su sujeto.", nameof(nombre));
        if (nombre.Trim().Length > LongitudMaximaSujetoNombre)
            throw new ArgumentException($"El nombre del sujeto no puede superar {LongitudMaximaSujetoNombre} caracteres.", nameof(nombre));
        if (documentoIdentidad?.Trim().Length > LongitudMaximaDocumentoIdentidad)
            throw new ArgumentException(
                $"El documento de identidad no puede superar {LongitudMaximaDocumentoIdentidad} caracteres.", nameof(documentoIdentidad));
    }

    private static string? LimpiarDocumento(string? documentoIdentidad) =>
        string.IsNullOrWhiteSpace(documentoIdentidad) ? null : documentoIdentidad.Trim();

    private static void ExigirId(Guid id, string que)
    {
        if (id == Guid.Empty)
            throw new ArgumentException($"La credencial necesita {que}.");
    }
}

public enum EstadoCredencialAcceso
{
    /// <summary>Vale (con su serie vigente). Es la única que se regenera, se revoca o caduca.</summary>
    Emitida = 0,

    Revocada = 1,
    Caducada = 2
}

/// <summary>
/// Motivo cerrado de una revocación. Nunca texto libre. DECISION provisional de AF-02 (Chris no fijó la lista): los
/// valores cubren lo operativo sin dato personal; ampliar es añadir un valor y su CHECK.
/// </summary>
public enum MotivoRevocacionCredencial
{
    PerdidaOExtravio = 0,
    UsoIndebido = 1,
    FinDeLaRelacion = 2,
    Otro = 3
}

public interface ICredencialAccesoRepository
{
    Task<CredencialAcceso?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// La credencial con ese id en el Tenant TCE actual, leída de la base sin seguimiento: la comprobación en portería (AF-05b) no
    /// debe recibir una copia rastreada por el contexto, que en un circuito largo seguiría Emitida después de que otra sesión la
    /// revoque. No sirve para modificarla.
    /// </summary>
    Task<CredencialAcceso?> ObtenerParaComprobarAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>La credencial Emitida de ese Trabajador de ese Tenant TEC en el Tenant TCE actual, si la hay.</summary>
    Task<CredencialAcceso?> ObtenerEmitidaDelTrabajadorAsync(
        Guid tenantOrigenId, Guid trabajadorOrigenId, CancellationToken cancellationToken = default);

    /// <summary>
    /// La serie más alta de las credenciales de ese Trabajador de ese Tenant TEC en el Tenant TCE actual, de cualquier estado; nula
    /// si no tuvo ninguna. La serie de la emisión siguiente (<see cref="CredencialAcceso.Emitir"/>).
    /// </summary>
    Task<int?> ObtenerUltimaSerieDelTrabajadorAsync(
        Guid tenantOrigenId, Guid trabajadorOrigenId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Las credenciales del Tenant TCE actual, de cualquier estado, de esos Trabajadores (por su <c>TrabajadorOrigenId</c>), leídas
    /// sin seguimiento. Solo para leer: la pantalla de credenciales de un contrato de acceso.
    /// </summary>
    Task<IReadOnlyList<CredencialAcceso>> ListarDeLosTrabajadoresAsync(
        IReadOnlyCollection<Guid> trabajadorOrigenIds, CancellationToken cancellationToken = default);

    void Agregar(CredencialAcceso credencial);
}
