using CaeManager.Domain.Cumplimiento.Subencargados;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Seguridad;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace CaeManager.Infrastructure.Persistence.Repositories;

/// <summary>
/// <c>Subencargados</c> es un catálogo de Plataforma que todo el runtime lee y que solo escribe un Actor de Plataforma
/// TALVEG (lo aplica la RLS). Los avisos y las objeciones son del Tenant actual: filtro global de Tenant y RLS. Ninguna
/// lectura cruza Tenants; para recorrer varios, quien llama abre el ámbito de cada uno.
/// </summary>
public class SubencargadoRepository(CaeManagerDbContext dbContext) : ISubencargadoRepository
{
    public void Agregar(Subencargado subencargado) => dbContext.Subencargados.Add(subencargado);

    public Task<bool> BloquearAsync(Guid subencargadoId, CancellationToken cancellationToken)
    {
        if (dbContext.Database.CurrentTransaction is null)
            throw new InvalidOperationException("El bloqueo del subencargado exige una transacción.");

        // La clave es global por propuesta. El Administrador del Tenant propietario solo puede leer
        // el catálogo por RLS, por lo que un SELECT FOR UPDATE no le serviría.
        return CandadoDeTenantConTope.TomarAsync(dbContext, "app.subencargado:" + subencargadoId, cancellationToken);
    }

    public Task<Subencargado?> ObtenerAsync(Guid subencargadoId, CancellationToken cancellationToken = default) =>
        dbContext.ObtenerActualAsync(dbContext.Subencargados.Where(s => s.Id == subencargadoId), cancellationToken);

    public async Task<IReadOnlyList<Subencargado>> ListarAsync(bool plataforma, CancellationToken cancellationToken) =>
        await dbContext.Subencargados.AsNoTracking()
            .Where(s => plataforma || s.Estado == EstadoSubencargado.Avisado || s.Estado == EstadoSubencargado.Activo)
            .OrderByDescending(s => s.PropuestoEnUtc).ThenBy(s => s.Id)
            .ToListAsync(cancellationToken);

    public async Task<IReadOnlySet<Guid>> ObjetadosAsync(Guid tenantId, CancellationToken cancellationToken) =>
        await dbContext.ObjecionesSubencargado.AsNoTracking()
            .Where(o => o.TenantId == tenantId)
            .Select(o => o.SubencargadoId).ToHashSetAsync(cancellationToken);

    public async Task<IReadOnlyList<Guid>> TenantsPropietariosAsync(CancellationToken cancellationToken = default) =>
        await dbContext.Tenants.AsNoTracking()
            .Where(t => !t.EsPlataforma)
            .OrderBy(t => t.Id)
            .Select(t => t.Id)
            .ToListAsync(cancellationToken);

    public Task<bool> TieneAvisoProbadoAsync(Guid subencargadoId, DateTime? enviadoComoTardeEnUtc, CancellationToken cancellationToken = default) =>
        dbContext.AvisosCambioSubencargado.AsNoTracking().AnyAsync(
            a => a.SubencargadoId == subencargadoId
                 && a.Fase == FaseAvisoCambioSubencargado.Enviado
                 && (enviadoComoTardeEnUtc == null || a.RegistradoEnUtc <= enviadoComoTardeEnUtc),
            cancellationToken);

    public async Task<IReadOnlyList<DestinatarioAvisoSubencargado>> AdministradoresDelTenantActualAsync(
        Guid tenantId, CancellationToken cancellationToken = default) =>
        (await VigilanciaInicioSesionService.AdministradoresAsync(
            dbContext, Roles.Administrador.ToUpperInvariant(), tenantId, usuarioId: null, cancellationToken))
        .Where(a => !string.IsNullOrWhiteSpace(a.Email))
        .Select(a => new DestinatarioAvisoSubencargado(a.Id, a.Email!))
        .ToList();

    public void AgregarAviso(AvisoCambioSubencargado aviso) => dbContext.AvisosCambioSubencargado.Add(aviso);

    public Task<bool> ExisteObjecionAsync(Guid subencargadoId, CancellationToken cancellationToken = default) =>
        dbContext.ObjecionesSubencargado.AsNoTracking().AnyAsync(o => o.SubencargadoId == subencargadoId, cancellationToken);

    public void AgregarObjecion(ObjecionSubencargado objecion) => dbContext.ObjecionesSubencargado.Add(objecion);

    /// <summary>Nombre exacto del índice único de una objeción por Tenant y subencargado en PostgreSQL.</summary>
    internal const string IndiceUnicoObjecion = "IX_ObjecionesSubencargado_TenantId_SubencargadoId";

    public async Task<bool> GuardarObjecionAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
            return true;
        }
        // Solo el índice único de la objeción, no cualquier 23505: otra violación de unicidad sería un error real y
        // tiene que propagarse (mismo criterio que ContactoSeguridadTenantRepository.GuardarPropuestaAsync).
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException
        {
            SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: IndiceUnicoObjecion
        })
        {
            // La base rechazó el lote entero: ni la objeción perdedora ni la auditoría que añadió el interceptor
            // pueden reintentarse en un guardado posterior del circuito.
            ConcurrenciaContexto.DescartarLoteFallido(dbContext);
            return false;
        }
    }

    public Task<bool> ExcluyeConmutadorAsync(
        Guid tenantId, ConmutadorExclusionSubencargado conmutador, CancellationToken cancellationToken = default) =>
        dbContext.ObjecionesSubencargado.AsNoTracking().AnyAsync(
            o => o.TenantId == tenantId
                 && o.Efecto == EfectoObjecionSubencargado.ExcluidoParaElTenant
                 && o.Conmutador == conmutador
                 && dbContext.Subencargados.Any(s => s.Id == o.SubencargadoId && s.Estado == EstadoSubencargado.Activo),
            cancellationToken);

    public bool HayTransaccionAbierta =>
        dbContext.Database.CurrentTransaction is not null || System.Transactions.Transaction.Current is not null;

    public bool HayCambiosPendientes => dbContext.ChangeTracker.HasChanges();
}
