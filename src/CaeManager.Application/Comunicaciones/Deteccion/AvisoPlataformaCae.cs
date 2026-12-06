using CaeManager.Application.Documentos.Commands.MarcarAcreditacionRechazada;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Integraciones;

namespace CaeManager.Application.Comunicaciones.Deteccion;

public sealed class AvisoPlataformaCae
{
    public Guid MensajeId { get; }
    public Guid TenantId { get; }
    public Guid ProveedorPlataformaCaeId { get; }
    public RechazoEGestiona? Rechazo { get; }

    private AvisoPlataformaCae(Guid mensajeId, Guid tenantId, Guid proveedorPlataformaCaeId, RechazoEGestiona? rechazo)
    {
        MensajeId = mensajeId;
        TenantId = tenantId;
        ProveedorPlataformaCaeId = proveedorPlataformaCaeId;
        Rechazo = rechazo;
    }

    /// <param name="clasificacion">Clasificación automática del Mensaje.</param>
    /// <param name="proveedor">Proveedor de plataforma CAE identificado en la clasificación.</param>
    /// <param name="asunto">El llamador proporciona el <see cref="Conversacion.Asunto"/>.</param>
    /// <param name="cuerpoTexto">Texto plano. El llamador convierte <see cref="Mensaje.CuerpoHtml"/> y conserva los saltos entre campos.</param>
    public static AvisoPlataformaCae? Analizar(
        ClasificacionRuidoMensaje? clasificacion, ProveedorPlataformaCae? proveedor, string? asunto, string? cuerpoTexto)
    {
        if (clasificacion is not { EsNotificacionAutomatica: true, ProveedorPlataformaCaeId: { } proveedorId } ||
            proveedorId == Guid.Empty)
            return null;

        var rechazo = proveedor is { Codigo: "egestiona" } && proveedor.Id == proveedorId
            ? ParserRechazoEGestiona.Analizar(asunto, cuerpoTexto)
            : null;
        return new AvisoPlataformaCae(clasificacion.MensajeId, clasificacion.TenantId, proveedorId, rechazo);
    }

    /// <summary>Recibe las Acreditaciones visibles para el Gestor CAE con sus referencias verificadas en la plataforma.</summary>
    public PropuestaRechazoAcreditacion? ProponerRechazo(IEnumerable<AcreditacionCandidataEGestiona> acreditacionesVisibles)
    {
        if (TenantId == Guid.Empty || Rechazo is not
            { TipoEntidad: TipoEntidadRechazoEGestiona.Trabajador, CentroPlataformaLiteral: { } centro, Causa: { } causa } rechazo)
            return null;

        var coincidencias = acreditacionesVisibles
            .Where(a => a.TenantId == TenantId
                && a.ProveedorPlataformaCaeId == ProveedorPlataformaCaeId
                && a.TrabajadorEnPlataforma == rechazo.EntidadLiteral
                && a.TipoDocumentoEnPlataforma == rechazo.DocumentoLiteral
                && a.CentroEnPlataforma == centro)
            .Select(a => a.AcreditacionId)
            .Distinct()
            .Take(2)
            .ToArray();

        return coincidencias is [var acreditacionId] && acreditacionId != Guid.Empty
            ? new PropuestaRechazoAcreditacion(acreditacionId, causa, rechazo.MotivoLiteral)
            : null;
    }
}

/// <summary>
/// Candidata procedente de las Acreditaciones visibles para el Gestor CAE según su Ámbito de Cartera.
/// <see cref="MarcarAcreditacionRechazadaCommandHandler"/> vuelve a comprobar esa visibilidad al escribir.
/// </summary>
public sealed record AcreditacionCandidataEGestiona(
    Guid AcreditacionId,
    Guid TenantId,
    Guid ProveedorPlataformaCaeId,
    string TrabajadorEnPlataforma,
    string TipoDocumentoEnPlataforma,
    string CentroEnPlataforma);

public sealed record PropuestaRechazoAcreditacion(Guid AcreditacionId, CausaRechazoAcreditacion Causa, string MotivoLiteral)
{
    public Guid AcreditacionId { get; } = AcreditacionId;
    public CausaRechazoAcreditacion Causa { get; } = Causa;
    public string MotivoLiteral { get; } = MotivoLiteral;
    public Guid? UsuarioConfirmanteId { get; private init; }

    public PropuestaRechazoAcreditacion ConfirmarPor(Guid usuarioId)
    {
        if (usuarioId == Guid.Empty)
            throw new ArgumentException("La confirmación requiere el identificador de la persona que confirma.", nameof(usuarioId));

        return this with { UsuarioConfirmanteId = usuarioId };
    }

    public MarcarAcreditacionRechazadaCommand? CrearComando() =>
        UsuarioConfirmanteId.HasValue ? new MarcarAcreditacionRechazadaCommand(AcreditacionId, Causa, MotivoLiteral) : null;
}
