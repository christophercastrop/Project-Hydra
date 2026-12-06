using CaeManager.Domain.Common;

namespace CaeManager.Application.Common.Archivos;

/// <summary>Abre un PDF en un proceso local con límites de memoria y tiempo para contar sus páginas.</summary>
public interface IAperturaAcotadaPdf
{
    /// <summary>
    /// Devuelve las páginas, <c>null</c> si el PDF no se pudo abrir dentro de los límites, o un error si falló la instancia.
    /// Puede lanzar <see cref="PresupuestoMemoriaAgotadoException"/>. Si el proceso aún puede conservar la entrada,
    /// la implementación se queda con la reserva de la lectura aunque el llamador la deseche.
    /// </summary>
    Task<Result<int?>> ContarPaginasAsync(LecturaAlmacenadaParaAnalisis lectura, CancellationToken cancellationToken);
}
