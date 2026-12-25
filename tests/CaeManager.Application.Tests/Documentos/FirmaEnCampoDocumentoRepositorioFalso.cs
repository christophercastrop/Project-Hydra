using CaeManager.Domain.Documentos;

namespace CaeManager.Application.Tests.Documentos;

public class FirmaEnCampoDocumentoRepositorioFalso : IFirmaEnCampoDocumentoRepository
{
    public List<FirmaEnCampoDocumento> Firmas { get; } = [];

    public void Agregar(FirmaEnCampoDocumento firma) => Firmas.Add(firma);

    /// <summary>Qué responde la base sobre la firma tras un guardado fallido; por defecto, que no está. Puede lanzar.</summary>
    public Func<bool> ExisteEnLaBase { get; set; } = () => false;

    public Task<bool> PodriaExistirAsync(Guid id, CancellationToken cancellationToken = default) => Task.FromResult(ExisteEnLaBase());

    public Task<IReadOnlyList<FirmaEnCampoDocumento>> ObtenerPorDocumentoAsync(
        Guid documentoId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<FirmaEnCampoDocumento>>(
            Firmas.Where(f => f.DocumentoId == documentoId).OrderBy(f => f.FirmadoEnUtc).ToList());
}
