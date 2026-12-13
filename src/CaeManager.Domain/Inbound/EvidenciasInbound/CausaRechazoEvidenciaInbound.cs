namespace CaeManager.Domain.Inbound.EvidenciasInbound;

/// <summary>
/// Causa del rechazo en el veredicto previo y en la evidencia firme. Se persiste por nombre.
/// B-22a solo lee Incompleto. B-22b podrá admitirlo en el veredicto previo y su materialización cuando todas las
/// instancias sepan leerlo. Desde la primera escritura, cualquier reversión debe conservar lectores compatibles.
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
