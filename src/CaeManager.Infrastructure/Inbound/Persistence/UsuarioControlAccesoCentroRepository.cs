using CaeManager.Application.Centros;
using CaeManager.Application.Inbound.AccesoFisico.Bitacora;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Domain.Inbound.ControlAcceso;
using CaeManager.Infrastructure.Exportacion;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public class UsuarioControlAccesoCentroRepository(CaeManagerDbContext dbContext) : IUsuarioControlAccesoCentroRepository
{
    /// <summary>Espacio de clave del candado: no lo comparte con ningún otro <c>pg_advisory_xact_lock</c> del repositorio.</summary>
    public const string Espacio = "app.control_acceso_centros:";

    public Task<bool> CentroVigenteAsync(Guid centroId, CancellationToken cancellationToken = default) =>
        dbContext.Centros.AnyAsync(c => c.Id == centroId && !c.EstaEliminado, cancellationToken);

    public Task BloquearVigenciaDeCentrosAsync(IReadOnlyCollection<Guid> centroIds)
    {
        // Una instantánea anterior a la espera ocultaría una baja recién confirmada.
        if (dbContext.Database.CurrentTransaction?.GetDbTransaction().IsolationLevel != System.Data.IsolationLevel.ReadCommitted)
            throw new InvalidOperationException("La asignación de Centros exige una transacción READ COMMITTED.");
        return dbContext.BloquearVigenciaDeCentrosAsync(centroIds, paraEntrada: true);
    }

    public async Task<IReadOnlyDictionary<Guid, string>> CentrosDeBajaConEntradasAbiertasAsync(
        IReadOnlyCollection<Guid> centrosAsignados, CancellationToken cancellationToken = default)
    {
        if (dbContext.TenantPropietarioId is null || centrosAsignados.Count == 0)
            return new Dictionary<Guid, string>();

        // El mismo último movimiento que decide la salida, por Centro y Trabajador de cada Tenant TEC.
        var registros = dbContext.RegistrosAcceso.MovimientosEfectivos();
        var ordenados = registros.MasRecientesPrimero();
        var conEntrada = await registros
            .Where(e => centrosAsignados.Contains(e.CentroId) && e.Tipo == TipoRegistroAcceso.Entrada)
            .Where(e => e.Id == ordenados
                .Where(x => x.CentroId == e.CentroId && x.TenantOrigenId == e.TenantOrigenId && x.TrabajadorOrigenId == e.TrabajadorOrigenId)
                .Select(x => x.Id).First())
            .Select(e => e.CentroId).Distinct().ToListAsync(cancellationToken);

        var bajas = await CentrosDeBajaAsignadosAsync(conEntrada, cancellationToken);
        return bajas.ToDictionary(c => c.Key, c => c.Value.Nombre);
    }

    public async Task<IReadOnlyDictionary<Guid, (string Nombre, Guid ClienteEmpresarialId)>> CentrosDeBajaAsignadosAsync(
        IReadOnlyCollection<Guid> centrosAsignados, CancellationToken cancellationToken = default)
    {
        if (dbContext.TenantPropietarioId is not { } tenantId || centrosAsignados.Count == 0)
            return new Dictionary<Guid, (string, Guid)>();

        // ConsultaDeTenant filtra ambas tablas por Tenant propietario, incluso si la Empresa también causó baja.
        return await ExportacionCompletaTenant.ConsultaDeTenant<Centro>(dbContext, tenantId)
            .Where(c => centrosAsignados.Contains(c.Id) && c.EstaEliminado)
            .ConSuClienteEmpresarial(ExportacionCompletaTenant.ConsultaDeTenant<Empresa>(dbContext, tenantId))
            .ToDictionaryAsync(c => c.CentroId, c => (c.NombreCentro, c.ClienteEmpresarialId), cancellationToken);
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
