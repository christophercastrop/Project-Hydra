using CaeManager.Domain.Archivos;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CaeManager.Infrastructure.Persistence.Configurations;

public class ArchivoPendienteDeReferenciaConfiguration : IEntityTypeConfiguration<ArchivoPendienteDeReferencia>
{
    public void Configure(EntityTypeBuilder<ArchivoPendienteDeReferencia> builder)
    {
        builder.ToTable("ArchivosPendientesDeReferencia");
        builder.HasKey(p => p.Id);
        builder.Property(p => p.Clave).HasMaxLength(ArchivoPendienteDeReferencia.LongitudMaximaClave).IsRequired();
        // Una fila por archivo. El recuento de archivos sin dueño las recorre por clave.
        builder.HasIndex(p => new { p.TenantId, p.Clave }).IsUnique();
        // Para llegar a las que pasan del plazo.
        builder.HasIndex(p => new { p.TenantId, p.GuardadoEnUtc });
    }
}
