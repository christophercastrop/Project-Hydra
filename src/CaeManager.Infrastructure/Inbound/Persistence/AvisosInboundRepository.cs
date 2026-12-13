using System.Linq.Expressions;
using CaeManager.Domain.Inbound.Configuracion;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public sealed class AvisosInboundRepository(CaeManagerDbContext dbContext) : IAvisosInboundRepository
{
    internal static async Task<bool> CaducidadesActivasAsync(CaeManagerDbContext db, Guid tenantId, CancellationToken ct) =>
        (await db.ConfiguracionesInboundTenant.AsNoTracking().SingleOrDefaultAsync(c => c.TenantId == tenantId, ct))
            ?.ModoDe(CadenaInbound.DocumentoCaducado) == ModoCadena.Activa;

    public void Agregar(ReglaAvisoTenantInbound regla) => dbContext.ReglasAvisoInbound.Add(regla);
    public void Agregar(GrupoDestinoAvisoInbound grupo) => dbContext.GruposDestinoAvisoInbound.Add(grupo);
    public void Agregar(AvisoProgramadoInbound aviso) => dbContext.AvisosProgramados.Add(aviso);

    public async Task<ReglaAvisoTenantInbound?> ObtenerReglaAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var regla = (await dbContext.ListarActualesAsync(dbContext.ReglasAvisoInbound, r => r.Id == id && !r.Retirada,
            cancellationToken)).SingleOrDefault();
        if (regla is not null)
            await dbContext.RecargarColeccionAsync(regla, r => r.Centros, cancellationToken);
        return regla;
    }

    public async Task<GrupoDestinoAvisoInbound?> ObtenerGrupoInternoAsync(CancellationToken cancellationToken = default) =>
        (await dbContext.ListarActualesAsync(dbContext.GruposDestinoAvisoInbound,
            g => g.Destino == GrupoDestinoAvisoInbound.GestoresInternos, cancellationToken)).SingleOrDefault();

    public Task<AvisoProgramadoInbound?> ObtenerAvisoAsync(Guid grupoDestinoId, Guid reglaId, Guid? hechoId,
        DateOnly diaPrevisto, CancellationToken cancellationToken = default) =>
        CargarAsync(a => a.GrupoDestinoId == grupoDestinoId && a.ReglaId == reglaId
            && a.HechoId == hechoId && a.DiaPrevisto == diaPrevisto
            && a.MotivoDescarte != MotivoDescarteAvisoInbound.RevisionCambiada, cancellationToken);

    public Task<AvisoProgramadoInbound?> ObtenerAvisoAsync(Guid id, CancellationToken cancellationToken = default) =>
        CargarAsync(a => a.Id == id, cancellationToken);

    private async Task<AvisoProgramadoInbound?> CargarAsync(
        Expression<Func<AvisoProgramadoInbound, bool>> filtro, CancellationToken cancellationToken)
    {
        var aviso = (await dbContext.ListarActualesAsync(dbContext.AvisosProgramados, filtro, cancellationToken)).SingleOrDefault();
        if (aviso is not null)
            await dbContext.RecargarColeccionAsync(aviso, a => a.Entregas, cancellationToken);
        return aviso;
    }

    public async Task<IReadOnlyList<Guid>> ListarPendientesAsync(DateOnly hoy, DateTime ahoraUtc, int limite,
        CancellationToken cancellationToken = default)
    {
        if (limite is < 1 or > 100)
            throw new ArgumentOutOfRangeException(nameof(limite));
        if (ahoraUtc.Kind != DateTimeKind.Utc)
            throw new ArgumentException("La consulta requiere una fecha UTC.", nameof(ahoraUtc));
        var corte = ahoraUtc - AvisoProgramadoInbound.LimiteReserva;
        return await dbContext.AvisosProgramados
            .Where(a => a.DiaPrevisto <= hoy && a.RevisionProgramada != null
                && ((a.Estado == EstadoEntregaAvisoInbound.Pendiente && !a.Entregas.Any())
                    || (a.Entregas.Any(e => e.Estado == EstadoEntregaAvisoInbound.Pendiente)
                        && (a.Estado == EstadoEntregaAvisoInbound.Pendiente
                            || (a.Estado == EstadoEntregaAvisoInbound.EnCurso && a.ReservadoEnUtc <= corte)))))
            .OrderBy(a => a.DiaPrevisto).ThenBy(a => a.Id)
            .Select(a => a.Id).Take(limite).ToListAsync(cancellationToken);
    }

    // Cada alta se guarda en la transacción de la pasada. Nunca se mezclan cambios ajenos al alta
    // con el lote que puede perder la carrera y tener que descartar también su auditoría.
    public Task<GrupoDestinoAvisoInbound> ObtenerOCrearGrupoInternoAsync(CancellationToken cancellationToken = default) =>
        ObtenerOCrearAsync(new GrupoDestinoAvisoInbound(), "UX_GruposDestinoAvisoInbound_Destino",
            () => ObtenerGrupoInternoAsync(cancellationToken), cancellationToken);

    internal async Task<GrupoDestinoAvisoInbound> IniciarPasadaAsync(DateOnly hoy, CancellationToken ct)
    {
        var nuevo = new GrupoDestinoAvisoInbound();
        nuevo.IniciarPasada(hoy);
        var grupo = await ObtenerOCrearAsync(nuevo, "UX_GruposDestinoAvisoInbound_Destino",
            () => ObtenerGrupoInternoAsync(ct), ct);
        if (grupo.PrimeraPasadaIntentada is null)
        {
            grupo.IniciarPasada(hoy);
            await dbContext.SaveChangesAsync(ct);
        }
        return grupo;
    }

    internal async Task CompletarSerieAsync(DateOnly hoy, Func<bool> habilitado, CancellationToken ct)
    {
        var guardadas = await dbContext.ReglasAvisoInbound.Where(r => r.DeSerie).Select(r => r.Nombre).ToListAsync(ct);
        foreach (var regla in ReglaAvisoTenantInbound.DeSerieIniciales(hoy))
        {
            if (!habilitado())
                return;
            if (!guardadas.Contains(regla.Nombre))
                await ObtenerOCrearAsync(regla, "UX_ReglasAvisoInbound_Serie",
                    () => dbContext.ReglasAvisoInbound.AsNoTracking().SingleOrDefaultAsync(
                        r => r.DeSerie && r.Nombre == regla.Nombre, ct), ct);
        }
    }

    public Task<AvisoProgramadoInbound> ObtenerOCrearAvisoAsync(AvisoProgramadoInbound aviso,
        CancellationToken cancellationToken = default) =>
        ObtenerOCrearAsync(aviso, "UX_AvisosProgramados_Ocurrencia",
            () => ObtenerAvisoAsync(aviso.GrupoDestinoId, aviso.ReglaId, aviso.HechoId, aviso.DiaPrevisto, cancellationToken),
            cancellationToken);

    private async Task<T> ObtenerOCrearAsync<T>(T entidad, string indice, Func<Task<T?>> leer,
        CancellationToken cancellationToken) where T : class
    {
        if (await leer() is { } existente)
            return existente;
        if (dbContext.ChangeTracker.HasChanges())
            throw new InvalidOperationException("Hay otros cambios pendientes antes del alta.");
        dbContext.Add(entidad);
        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
            return entidad;
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException
            { SqlState: PostgresErrorCodes.UniqueViolation } error && error.ConstraintName == indice)
        {
            ConcurrenciaContexto.DescartarLoteFallido(dbContext);
            if (await leer() is { } ganador)
                return ganador;
            throw;
        }
    }
}
