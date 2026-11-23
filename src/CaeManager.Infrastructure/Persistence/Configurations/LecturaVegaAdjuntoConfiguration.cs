using CaeManager.Domain.Comunicaciones;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CaeManager.Infrastructure.Persistence.Configurations;

public class LecturaVegaAdjuntoConfiguration : IEntityTypeConfiguration<LecturaVegaAdjunto>
{
    public void Configure(EntityTypeBuilder<LecturaVegaAdjunto> builder)
    {
        builder.ToTable("LecturasVegaAdjunto");
        builder.HasKey(l => l.Id);

        builder.Property(l => l.TipoDetectado).HasMaxLength(LecturaVegaAdjunto.LongitudMaximaTipoDetectado);
        builder.Property(l => l.Modelo).HasMaxLength(LecturaVegaAdjunto.LongitudMaximaModelo);
        builder.Property(l => l.MotivoFallo).HasMaxLength(LecturaVegaAdjunto.LongitudMaximaMotivoFallo);
        builder.Ignore(l => l.TieneDuenoUnico);

        // Una lectura por adjunto: es lo que hace idempotente la lectura en segundo plano aunque dos réplicas coincidan.
        builder.HasIndex(l => new { l.TenantId, l.AdjuntoMensajeId })
            .IsUnique()
            .HasDatabaseName("IX_LecturasVegaAdjunto_TenantId_AdjuntoMensajeId");

        // Sin relación en el modelo a propósito, como RespuestaSugerida: la FK compuesta con el Tenant hacia
        // AdjuntosMensaje la crea en SQL la migración AnadeLecturasVegaAdjunto.
        // Filtro global de tenant centralizado en CaeManagerDbContext.OnModelCreating.
    }
}
