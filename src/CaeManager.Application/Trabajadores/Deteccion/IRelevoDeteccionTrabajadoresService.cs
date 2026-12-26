using CaeManager.Domain.Documentos;

namespace CaeManager.Application.Trabajadores.Deteccion;

/// <summary>
/// Pasa la detección de altas y bajas de personal del Documento que se renueva al que lo sustituye. Las propuestas sin
/// resolver son del listado anterior y dejan de ofrecerse con él; las que sigan haciendo falta salen de analizar el nuevo.
/// </summary>
public interface IRelevoDeteccionTrabajadoresService
{
    /// <summary>
    /// Encola el análisis del nuevo si su Tipo lo tiene activo y, si el anterior tenía propuestas sin resolver, avisa a quien
    /// renueva y a los Gestores CAE de referencia de los Clientes empresariales de la Empresa. Todo va en el
    /// guardado de quien llama, y hay que llamarlo antes de guardar: con el anterior ya sustituido, sus propuestas no se ven.
    /// No hace nada con un Documento que no sea de una Empresa.
    /// </summary>
    Task AgregarAsync(Documento anterior, Documento nuevo, TipoDocumento tipo, CancellationToken cancellationToken = default);
}
