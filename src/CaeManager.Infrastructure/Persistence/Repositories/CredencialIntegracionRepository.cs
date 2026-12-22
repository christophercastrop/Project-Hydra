using CaeManager.Domain.Integraciones;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Persistence.Repositories;

public class CredencialIntegracionRepository(CaeManagerDbContext dbContext) : ICredencialIntegracionRepository
{
    public Task<CredencialIntegracion?> ObtenerPorConexionAsync(Guid conexionIntegracionId, CancellationToken cancellationToken = default) =>
        dbContext.ObtenerActualAsync(
            dbContext.CredencialesIntegracion.Where(c => c.ConexionIntegracionId == conexionIntegracionId), cancellationToken);

    public void Agregar(CredencialIntegracion credencial) => dbContext.CredencialesIntegracion.Add(credencial);

    /// <summary>
    /// Se guarda en un contexto aparte porque <c>SaveChanges</c> confirma todo lo pendiente del suyo. Ese contexto parte de los
    /// valores leídos, <c>Version</c> incluida: conserva los interceptores (RLS, sellado, auditoría) y el conflicto con otra
    /// renovación simultánea.
    /// </summary>
    public async Task GuardarRenovacionAsync(CredencialIntegracion renovada)
    {
        var cargada = dbContext.Entry(renovada);
        var leida = (CredencialIntegracion)cargada.OriginalValues.ToObject();
        cargada.State = EntityState.Detached;

        await using var aparte = dbContext.CrearContextoAparte();
        aparte.Attach(leida);
        leida.ActualizarRefreshToken(renovada.RefreshToken);
        leida.ActualizarAccessTokenCacheado(renovada.AccessToken!, renovada.AccessTokenExpiraUtc!.Value);
        await aparte.SaveChangesAsync(CancellationToken.None);
    }
}
