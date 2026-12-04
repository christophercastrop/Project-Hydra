using CaeManager.Domain.Inbound.ConsentimientoLectura;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public class RevocacionLecturaTenantTceConfiguration : IEntityTypeConfiguration<RevocacionLecturaTenantTce>
{
    public void Configure(EntityTypeBuilder<RevocacionLecturaTenantTce> builder)
    {
        // Respaldo en la base de las invariantes de RevocacionLecturaTenantTce.Revocar/Restablecer. Que el Tenant TCE no sea
        // el propio Tenant solo se comprueba aquí: el dominio no conoce el TenantId hasta que el interceptor lo sella.
        builder.ToTable("RevocacionesLecturaTenantTce", t =>
        {
            t.HasCheckConstraint(
                "CK_RevocacionesLecturaTce_TceAjeno",
                $"\"{nameof(RevocacionLecturaTenantTce.TenantTceId)}\" <> \"{nameof(RevocacionLecturaTenantTce.TenantId)}\"");
            t.HasCheckConstraint(
                "CK_RevocacionesLecturaTce_RestablecimientoEntero",
                $"(\"{nameof(RevocacionLecturaTenantTce.RestablecidaEnUtc)}\" IS NULL) = " +
                $"(\"{nameof(RevocacionLecturaTenantTce.RestablecidaPorUsuarioId)}\" IS NULL)");
            t.HasCheckConstraint(
                "CK_RevocacionesLecturaTce_RestablecimientoNoAnterior",
                $"\"{nameof(RevocacionLecturaTenantTce.RestablecidaEnUtc)}\" IS NULL " +
                $"OR \"{nameof(RevocacionLecturaTenantTce.RestablecidaEnUtc)}\" >= \"{nameof(RevocacionLecturaTenantTce.RevocadaEnUtc)}\"");
        });
        builder.HasKey(r => r.Id);

        // Una sola revocación vigente por par (Tenant TEC, Tenant TCE). Restablecer libera el hueco y la revocación
        // siguiente es otra fila. El índice sirve también a la función del Tenant TCE, que busca por los dos.
        builder.HasIndex(r => new { r.TenantId, r.TenantTceId })
            .IsUnique()
            .HasFilter($"\"{nameof(RevocacionLecturaTenantTce.RestablecidaEnUtc)}\" IS NULL")
            .HasDatabaseName("IX_RevocacionesLecturaTce_UnaVigentePorPar");

        // Filtro global de tenant centralizado en CaeManagerDbContext.OnModelCreating. Sin soft delete: se restablece.
    }
}
