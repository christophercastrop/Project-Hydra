using CaeManager.Application.Common.Archivos;
using CaeManager.Domain.Common;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Persistence.Repositories;

/// <summary>
/// Con SQL y no con el contexto: un <c>SaveChanges</c> escribiría además lo que otra operación del mismo circuito hubiera
/// dejado a medias, y la hora sería la del servidor web. El <c>TenantId</c> va explícito además de la RLS.
/// </summary>
public sealed class RegistroArchivosPendientes(CaeManagerDbContext dbContext) : IRegistroArchivosPendientes
{
    public Task ApuntarAsync(Guid tenantId, string clave, CancellationToken cancellationToken) =>
        dbContext.Database.ExecuteSqlAsync($"""
            INSERT INTO "ArchivosPendientesDeReferencia" ("Id", "TenantId", "Clave", "GuardadoEnUtc")
            VALUES ({IdentificadorEntidad.Nuevo()}, {tenantId}, {clave}, clock_timestamp())
            ON CONFLICT ("TenantId", "Clave") DO NOTHING
            """, cancellationToken);
}
