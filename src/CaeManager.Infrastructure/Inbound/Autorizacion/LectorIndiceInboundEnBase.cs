using CaeManager.Application.Inbound.ContratosAcceso.PendientesValidacion;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Inbound.Autorizacion;

/// <summary>Solo Sistema. La propia sentencia confirma en el Tenant propietario la traza de cada lectura concedida.</summary>
internal sealed class LectorIndiceInboundEnBase(CaeManagerDbContext dbContext)
{
    internal async Task<IReadOnlyList<SubidaParaIndiceInbound>?> LeerAsync(Guid contratoId, CancellationToken ct)
    {
        ExigirFueraDeTransaccion();
        // Una sola invocación por contrato. Incluso sin contexto debe responder la función
        // con el error de autorización, nunca una lista vacía por el filtro de Tenants.
        var filas = await dbContext.Tenants.Where(t => t.Id == dbContext.TenantPropietarioId)
            .Select(t => (Guid?)t.Id).DefaultIfEmpty()
            .SelectMany(_ => Documentos(contratoId)).ToListAsync(ct);
        // Sin lectura vigente no hay filas. Una lectura concedida sin documentos trae una fila vacía.
        if (filas.Count == 0)
            return null;
        if (filas is [{ DocumentoId: null, TrabajadorId: null, TipoDocumentoNombre: null, SubidoUtc: null }])
            return [];

        return filas.Select(f => new SubidaParaIndiceInbound(f.DocumentoId!.Value, f.TrabajadorId,
            f.TipoDocumentoNombre ?? throw new InvalidOperationException("Falta el tipo de la subida Inbound."),
            f.SubidoUtc!.Value)).ToList();
    }

    private void ExigirFueraDeTransaccion()
    {
        if (dbContext.Database.CurrentTransaction is not null || System.Transactions.Transaction.Current is not null)
            throw new InvalidOperationException("La traza del índice Inbound debe confirmarse antes de conciliar.");
    }

    private static IQueryable<Fila> Documentos(Guid contratoId) =>
        throw new InvalidOperationException("La lectura del índice solo se ejecuta en PostgreSQL.");

    internal static void Mapear(ModelBuilder builder)
    {
        builder.Entity<Fila>().HasNoKey().ToTable((string?)null);
        builder.HasDbFunction(() => Documentos(default)).HasSchema("public").HasName("app_inbound_documentos_para_indice");
    }

    private sealed class Fila
    {
        public Guid? DocumentoId { get; init; }
        public Guid? TrabajadorId { get; init; }
        public string? TipoDocumentoNombre { get; init; }
        public DateTime? SubidoUtc { get; init; }
    }
}
