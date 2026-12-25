using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Trabajadores;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CaeManager.Infrastructure.Inbound.Persistence;

/// <summary>
/// La inserta <c>app_inbound_tce_alta_trabajador</c>. La RLS, los privilegios (solo SELECT para el runtime) y el disparador
/// que impide cambiarla los pone la migración que crea la tabla.
/// </summary>
public class AltaTrabajadorPorTceConfiguration : IEntityTypeConfiguration<AltaTrabajadorPorTce>
{
    public void Configure(EntityTypeBuilder<AltaTrabajadorPorTce> builder)
    {
        builder.ToTable("AltasTrabajadorPorTce", t => t.HasCheckConstraint(
            "CK_AltasTrabajadorPorTce_TceAjeno",
            $"\"{nameof(AltaTrabajadorPorTce.TenantTceId)}\" <> \"{nameof(AltaTrabajadorPorTce.TenantId)}\""));
        builder.HasKey(a => a.Id);

        // Un Trabajador se da de alta una vez.
        builder.HasIndex(a => new { a.TenantId, a.TrabajadorId }).IsUnique()
            .HasDatabaseName("IX_AltasTrabajadorPorTce_Trabajador");
        builder.HasIndex(a => new { a.TenantId, a.ContratoAccesoId })
            .HasDatabaseName("IX_AltasTrabajadorPorTce_Contrato");

        builder.HasOne<Trabajador>().WithMany()
            .HasForeignKey(a => new { a.TenantId, a.TrabajadorId })
            .HasPrincipalKey(t => new { t.TenantId, t.Id })
            .OnDelete(DeleteBehavior.Restrict);

        // Filtro global de tenant centralizado en CaeManagerDbContext.OnModelCreating.
    }
}
