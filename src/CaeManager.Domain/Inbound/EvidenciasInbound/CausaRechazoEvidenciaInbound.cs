namespace CaeManager.Domain.Inbound.EvidenciasInbound;

/// <summary>
/// Causa del rechazo en el veredicto previo y en la evidencia firme. Se persiste por nombre.
/// Incompleto se reserva al veredicto previo individual y su materialización. Desde la primera escritura,
/// cualquier reversión debe conservar lectores compatibles (B-22a).
/// </summary>
public enum CausaRechazoEvidenciaInbound
{
    Ilegible = 0,
    DocumentoEquivocado = 1,
    DatosErroneos = 2,
    CaducadoAlPresentar = 3,
    FaltaFirmaOSello = 4,
    FormatoNoAdmitido = 5,
    Otro = 6,
    Incompleto = 7
}
