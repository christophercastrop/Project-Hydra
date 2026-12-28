using CaeManager.Application.Common;
using CaeManager.Domain.Common;

namespace CaeManager.Application.Tests.Plantillas;

/// <summary>Todo PDF tiene una página A4, salvo que se pida que ninguno se pueda abrir.</summary>
public sealed class MedidorPaginasPdfFalso(bool ilegible = false) : IMedidorPaginasPdf
{
    public int VecesLlamado { get; private set; }

    public Task<Result<IReadOnlyList<TamanoPaginaPdf>>> MedirAsync(byte[] contenidoPdf, CancellationToken cancellationToken = default)
    {
        VecesLlamado++;
        return Task.FromResult(ilegible
            ? Result.Fallo<IReadOnlyList<TamanoPaginaPdf>>(
                Error.Crear(ErroresPlantillaPdf.ArchivoNoValido, ErroresPlantillaPdf.MensajeArchivoNoValido))
            : Result.Exito<IReadOnlyList<TamanoPaginaPdf>>([new TamanoPaginaPdf(595, 842)]));
    }
}
