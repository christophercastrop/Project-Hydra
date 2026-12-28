using CaeManager.Domain.Common;

namespace CaeManager.Application.DocumentosIa.Common;

/// <summary>
/// Convierte páginas de un PDF en PNG: para el OCR de las escaneadas (<see cref="DocumentAIRouterService"/>), para el fondo del
/// editor de plantillas y para las vistas previas de Dividir y de la subida múltiple. El PDF es ajeno y la conversión es
/// nativa, así que ocurre en un proceso aparte con un tope de memoria y de tiempo, nunca en el que sirve la aplicación.
///
/// <para>
/// Se pide una lista de páginas y se devuelven <b>las primeras de esa lista, al menos una</b>: cuántas caben en una vuelta lo
/// decide el tamaño de las imágenes, para que la memoria no crezca con el número de páginas del documento. Quien necesita más
/// vuelve a pedir desde la primera que falta, y suelta las que ya usó.
/// </para>
/// </summary>
public interface IRasterizadorPaginasPdfService
{
    /// <param name="indicesPagina">Índices desde 0. No puede ir vacía.</param>
    /// <param name="anchoPixeles">Ancho de la imagen, para una vista previa; <c>null</c>, la página a 150 ppp.</param>
    /// <returns>
    /// Un resultado por página, en el orden pedido. Una página puede fallar sola (es demasiado grande) sin afectar a las
    /// demás. Si el PDF agotó el proceso, un único fallo <see cref="CaeManager.Application.Common.ErroresLecturaPdf.LimiteSuperado"/>:
    /// pedir otra página del mismo PDF volvería a agotarlo.
    /// </returns>
    /// <exception cref="CaeManager.Application.Common.PresupuestoMemoriaAgotadoException">Sin turno a tiempo: transitorio.</exception>
    /// <exception cref="CaeManager.Application.HerramientasPdf.EntradaPdfRetenidaException">No consta que el proceso terminara.</exception>
    Task<IReadOnlyList<Result<byte[]>>> RasterizarAsync(byte[] contenidoPdf, IReadOnlyList<int> indicesPagina, int? anchoPixeles,
        CancellationToken cancellationToken = default);
}
