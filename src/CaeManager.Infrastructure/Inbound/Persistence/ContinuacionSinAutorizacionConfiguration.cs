using CaeManager.Domain.Inbound.ConsentimientoLectura;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public class ContinuacionSinAutorizacionConfiguration : IEntityTypeConfiguration<ContinuacionSinAutorizacion>
{
    public void Configure(EntityTypeBuilder<ContinuacionSinAutorizacion> builder)
    {
        // Respaldo en la base de ContinuacionSinAutorizacion.Registrar. La RLS y los privilegios (runtime: solo SELECT e
        // INSERT) viven en la migración AnadeContinuacionSinAutorizacion.
        builder.ToTable("ContinuacionesSinAutorizacion", t => t.HasCheckConstraint(
            "CK_ContinuacionesSinAutorizacion_VersionTextoNoVacia",
            $"btrim(\"{nameof(ContinuacionSinAutorizacion.VersionTexto)}\") <> ''"));
        builder.HasKey(c => c.Id);
        builder.Property(c => c.VersionTexto).HasMaxLength(ConsentimientoLecturaDocumental.LongitudMaximaVersionTexto);

        // Una decisión inicial por organización y versión del texto, la haya tomado el Administrador que la haya tomado.
        builder.HasIndex(c => new { c.TenantId, c.VersionTexto })
            .IsUnique()
            .HasDatabaseName("IX_ContinuacionesSinAutorizacion_UnaPorTenantYVersion");

        // Filtro global de tenant centralizado en CaeManagerDbContext.OnModelCreating. Sin soft delete: no se borra.
    }
}
