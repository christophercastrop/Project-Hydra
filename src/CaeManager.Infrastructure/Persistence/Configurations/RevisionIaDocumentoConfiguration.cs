using CaeManager.Domain.Documentos;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CaeManager.Infrastructure.Persistence.Configurations;

public class RevisionIaDocumentoConfiguration : IEntityTypeConfiguration<RevisionIaDocumento>
{
    public void Configure(EntityTypeBuilder<RevisionIaDocumento> builder)
    {
        builder.ToTable("RevisionesIaDocumento");
        builder.HasKey(r => r.Id);

        builder.Property(r => r.TipoDetectado).HasMaxLength(RevisionIaDocumento.LongitudMaximaTipoDetectado);
        // Se protege el intervalo entre la lectura del comando y su guardado. La aceptación
        // individual recibe el Id, no la versión que se mostró al abrir la pestaña.
        builder.Property(r => r.FechaEmisionDetectada).IsConcurrencyToken();
        builder.Property(r => r.Motivo).IsRequired().HasMaxLength(RevisionIaDocumento.LongitudMaximaMotivo)
            .IsConcurrencyToken();
        builder.Property(r => r.Resuelta).IsConcurrencyToken();

        builder.HasIndex(r => new { r.DocumentoId, r.Resuelta });
        builder.HasIndex(r => r.AuditoriaExtraccionIaId).IsUnique();
    }
}
