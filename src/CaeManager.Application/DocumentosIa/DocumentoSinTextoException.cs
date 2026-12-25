namespace CaeManager.Application.DocumentosIa;

/// <summary>
/// La lectura con IA recorrió el archivo y no encontró texto. Es un resultado del archivo, no del proveedor: repetirla
/// vuelve a pagar el OCR de todas sus páginas para acabar igual, así que <see cref="SeguimientoReintentosAnalisisIa"/>
/// la trata como fallo definitivo.
/// </summary>
public sealed class DocumentoSinTextoException(string mensaje) : Exception(mensaje);
