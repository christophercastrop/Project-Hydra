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
        // Se protege el intervalo entre la lectura del comando y su guardado,
        // incluso si la pantalla no envía la versión mostrada. Riesgo aceptado
        // (decisión de 2026-12-18): durante el relevo azul-verde la ranura anterior
        // no conoce estos tokens ni las alertas nuevas y puede aceptar en bloque.
        builder.Property(r => r.FechaEmisionDetectada).IsConcurrencyToken();
        builder.Property(r => r.Motivo).IsRequired().HasMaxLength(RevisionIaDocumento.LongitudMaximaMotivo)
            .IsConcurrencyToken();
        builder.Property(r => r.Resuelta).IsConcurrencyToken();

        builder.HasIndex(r => new { r.DocumentoId, r.Resuelta });
        builder.HasIndex(r => r.AuditoriaExtraccionIaId).IsUnique();
    }
}
