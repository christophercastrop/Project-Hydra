using CaeManager.Application.Documentos.Commands.MarcarAcreditacionRechazada;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Integraciones;

namespace CaeManager.Application.Comunicaciones.Deteccion;

public sealed class AvisoPlataformaCae
{
    public Guid MensajeId { get; }
    public Guid ProveedorPlataformaCaeId { get; }
    public RechazoEGestiona? Rechazo { get; }

    private AvisoPlataformaCae(Guid mensajeId, Guid proveedorPlataformaCaeId, RechazoEGestiona? rechazo)
    {
        MensajeId = mensajeId;
        ProveedorPlataformaCaeId = proveedorPlataformaCaeId;
        Rechazo = rechazo;
    }

    public static AvisoPlataformaCae? Analizar(
        ClasificacionRuidoMensaje? clasificacion, ProveedorPlataformaCae? proveedor, string? asunto, string? cuerpoTexto)
    {
        if (clasificacion is not { EsNotificacionAutomatica: true, ProveedorPlataformaCaeId: { } proveedorId } ||
            proveedorId == Guid.Empty)
            return null;

        var rechazo = proveedor is { Codigo: "egestiona" } && proveedor.Id == proveedorId
            ? ParserRechazoEGestiona.Analizar(asunto, cuerpoTexto)
            : null;
        return new AvisoPlataformaCae(clasificacion.MensajeId, proveedorId, rechazo);
    }

    /// <summary>Recibe las Acreditaciones visibles para el Gestor CAE con sus referencias verificadas en la plataforma.</summary>
    public PropuestaRechazoAcreditacion? ProponerRechazo(IEnumerable<AcreditacionCandidataEGestiona> acreditacionesVisibles)
    {
        if (Rechazo is not
            { TipoEntidad: TipoEntidadRechazoEGestiona.Trabajador, CentroPlataformaLiteral: { } centro, Causa: { } causa } rechazo)
            return null;

        var coincidencias = acreditacionesVisibles
            .Where(a => a.ProveedorPlataformaCaeId == ProveedorPlataformaCaeId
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

public sealed record AcreditacionCandidataEGestiona(
    Guid AcreditacionId,
    Guid ProveedorPlataformaCaeId,
    string TrabajadorEnPlataforma,
    string TipoDocumentoEnPlataforma,
    string CentroEnPlataforma);

public sealed record PropuestaRechazoAcreditacion(Guid AcreditacionId, CausaRechazoAcreditacion Causa, string MotivoLiteral)
{
    public MarcarAcreditacionRechazadaCommand? CrearComando(bool confirmadaPorPersona) =>
        confirmadaPorPersona ? new MarcarAcreditacionRechazadaCommand(AcreditacionId, Causa, MotivoLiteral) : null;
}
