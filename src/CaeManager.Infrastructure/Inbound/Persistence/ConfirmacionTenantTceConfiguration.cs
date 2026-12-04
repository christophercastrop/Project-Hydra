using CaeManager.Domain.Inbound.ConsentimientoLectura;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public class ConfirmacionTenantTceConfiguration : IEntityTypeConfiguration<ConfirmacionTenantTce>
{
    public void Configure(EntityTypeBuilder<ConfirmacionTenantTce> builder)
    {
        // Respaldo en la base de las invariantes de ConfirmacionTenantTce; TceAjeno solo se comprueba aquí.
        builder.ToTable("ConfirmacionesTenantTce", t =>
        {
            t.HasCheckConstraint(
                "CK_ConfirmacionesTenantTce_TceAjeno",
                $"\"{nameof(ConfirmacionTenantTce.TenantTceId)}\" <> \"{nameof(ConfirmacionTenantTce.TenantId)}\"");
            t.HasCheckConstraint(
                "CK_ConfirmacionesTenantTce_Estado",
                $"\"{nameof(ConfirmacionTenantTce.Estado)}\" IN ('{nameof(EstadoConfirmacionTenantTce.Confirmado)}', " +
                $"'{nameof(EstadoConfirmacionTenantTce.Rechazado)}')");
            t.HasCheckConstraint(
                "CK_ConfirmacionesTenantTce_SustitucionEntera",
                $"(\"{nameof(ConfirmacionTenantTce.SustituidaEnUtc)}\" IS NULL) = " +
                $"(\"{nameof(ConfirmacionTenantTce.SustituidaPorUsuarioId)}\" IS NULL)");
            t.HasCheckConstraint(
                "CK_ConfirmacionesTenantTce_SustitucionNoAnterior",
                $"\"{nameof(ConfirmacionTenantTce.SustituidaEnUtc)}\" IS NULL " +
                $"OR \"{nameof(ConfirmacionTenantTce.SustituidaEnUtc)}\" >= \"{nameof(ConfirmacionTenantTce.DecididaEnUtc)}\"");
        });
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Estado).HasConversion<string>().HasMaxLength(20);

        // Una sola decisión vigente por par (Tenant TEC, Tenant TCE); sirve también a la función del Tenant TCE. Sin soft
        // delete: se sustituye. Filtro global de tenant en CaeManagerDbContext.OnModelCreating.
        builder.HasIndex(c => new { c.TenantId, c.TenantTceId })
            .IsUnique()
            .HasFilter($"\"{nameof(ConfirmacionTenantTce.SustituidaEnUtc)}\" IS NULL")
            .HasDatabaseName("IX_ConfirmacionesTenantTce_UnaVigentePorPar");
    }
}
