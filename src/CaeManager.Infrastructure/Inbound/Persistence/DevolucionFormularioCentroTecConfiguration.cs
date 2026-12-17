using CaeManager.Domain.Inbound.FormulariosCentro;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public sealed class DevolucionFormularioCentroTecConfiguration : IEntityTypeConfiguration<DevolucionFormularioCentroTec>
{
    public void Configure(EntityTypeBuilder<DevolucionFormularioCentroTec> builder)
    {
        builder.ToTable("DevolucionesFormularioCentroTec", t =>
            t.HasCheckConstraint("CK_DevolucionFormularioTec_Original", """
                (("NumeroVersion" = 1 AND "AnteriorId" IS NULL)
                 OR ("NumeroVersion" > 1 AND "AnteriorId" IS NOT NULL AND "AnteriorId" <> "Id"))
                AND "HuellaSha256" COLLATE "C" ~ '^[0-9a-f]{64}$'
                AND starts_with("ArchivoUrl", replace("TenantId"::text, '-', '') || '/')
                AND length("ArchivoUrl") > 33 AND strpos(substr("ArchivoUrl", 34), '/') = 0
                AND strpos("ArchivoUrl", '..') = 0 AND strpos("ArchivoUrl", chr(92)) = 0
                """.ReplaceLineEndings("\n")));
        builder.HasKey(d => d.Id);
        builder.Property(d => d.EdicionAnterior).ValueGeneratedOnAdd();
        builder.Property(d => d.ArchivoUrl).HasMaxLength(500);
        builder.Property(d => d.HuellaSha256).HasMaxLength(64);
        builder.HasOne<GeneracionFormularioCentroTec>().WithMany().HasForeignKey(d => new { d.TenantId, d.GeneracionId })
            .HasPrincipalKey(g => new { g.TenantId, g.Id }).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(d => new { d.TenantId, d.ArchivoUrl }).IsUnique();
        builder.HasIndex(d => new { d.TenantId, d.GeneracionId, d.NumeroVersion })
            .HasDatabaseName("UX_DevolucionFormularioTec_Version").IsUnique();
    }
}
