namespace CaeManager.Domain.Centros;

public interface ICentroAliasRepository
{
    Task<IReadOnlyList<CentroAlias>> ListarPorCentroAsync(Guid centroId, CancellationToken cancellationToken = default);

    void Agregar(CentroAlias alias);

    void Quitar(CentroAlias alias);
}
