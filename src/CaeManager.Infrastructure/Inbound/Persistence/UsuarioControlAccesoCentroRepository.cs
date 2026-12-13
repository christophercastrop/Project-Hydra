using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Domain.Inbound.ControlAcceso;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public class UsuarioControlAccesoCentroRepository(CaeManagerDbContext dbContext) : IUsuarioControlAccesoCentroRepository
{
    /// <summary>Espacio de clave del candado: no lo comparte con ningún otro <c>pg_advisory_xact_lock</c> del repositorio.</summary>
    public const string Espacio = "app.control_acceso_centros:";

    public Task<bool> CentroVigenteAsync(Guid centroId, CancellationToken cancellationToken = default) =>
        dbContext.Centros.AnyAsync(c => c.Id == centroId && !c.EstaEliminado, cancellationToken);

    public async Task<IReadOnlyDictionary<Guid, string>> CentrosDeBajaConEntradasAbiertasAsync(
        IReadOnlyCollection<Guid> centrosAsignados, CancellationToken cancellationToken = default)
    {
        var nombres = new Dictionary<Guid, string>();
        if (dbContext.TenantPropietarioId is not { } tenantId || centrosAsignados.Count == 0)
            return nombres;

        // El mismo último movimiento que decide la salida, por Centro y Trabajador de cada Tenant TEC.
        var registros = dbContext.RegistrosAcceso;
        var conEntrada = await registros
            .Where(e => centrosAsignados.Contains(e.CentroId) && e.Tipo == TipoRegistroAcceso.Entrada)
            .Where(e => e.Id == registros
                .Where(x => x.CentroId == e.CentroId && x.TenantOrigenId == e.TenantOrigenId && x.TrabajadorOrigenId == e.TrabajadorOrigenId)
                .OrderByDescending(x => x.OcurridoEnUtc)
                .ThenByDescending(x => x.HoraCorregida)
                .ThenByDescending(x => x.RegistradoEnUtc)
                .ThenByDescending(x => x.Id)
                .Select(x => x.Id).First())
            .Select(e => e.CentroId).Distinct().ToListAsync(cancellationToken);

        // El filtro ordinario oculta las bajas. La lectura de restauración conserva el Tenant propietario y RLS.
        var centros = new CentroRepository(dbContext);
        foreach (var id in conEntrada)
        {
            if (await centros.ObtenerIncluidoEliminadoActualizadoAsync(id, tenantId, cancellationToken) is { EstaEliminado: true } centro)
                nombres.Add(id, centro.Nombre);
        }
        return nombres;
    }

    public async Task<IReadOnlyList<UsuarioControlAccesoCentro>> ObtenerDeUsuarioAsync(
        Guid usuarioId, CancellationToken cancellationToken = default) =>
        await dbContext.UsuariosControlAccesoCentro.Where(a => a.UsuarioId == usuarioId).ToListAsync(cancellationToken);

    public Task BloquearDeUsuarioAsync(Guid tenantId, Guid usuarioId, CancellationToken cancellationToken = default)
    {
        // Fuera de una transacción el candado se soltaría al terminar la sentencia y no ordenaría nada.
        if (dbContext.Database.CurrentTransaction is null)
            throw new InvalidOperationException("El candado de Centros de Control de acceso exige una transacción en curso.");

        var clave = $"{Espacio}{tenantId}:{usuarioId}";
        return dbContext.Database.ExecuteSqlAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({clave}, 0))", cancellationToken);
    }

    public void Agregar(UsuarioControlAccesoCentro asignacion) => dbContext.UsuariosControlAccesoCentro.Add(asignacion);

    public void Retirar(UsuarioControlAccesoCentro asignacion) => dbContext.UsuariosControlAccesoCentro.Remove(asignacion);
}
