using CaeManager.Domain.Inbound.CoordinacionPreventiva;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public sealed class SucesoPreventivoCentroConfiguration : IEntityTypeConfiguration<SucesoPreventivoCentro>
{
    public void Configure(EntityTypeBuilder<SucesoPreventivoCentro> builder)
    {
        builder.ToTable("SucesosPreventivosCentro", t => t.HasCheckConstraint("CK_SucesoPreventivoCentro_Estado", """
            "Tipo" IN ('Accidente', 'Incidente', 'Paralizacion')
            AND ("Tipo" <> 'Paralizacion' OR "ParalizadaEnUtc" IS NOT NULL)
            AND isfinite("OcurridoEnUtc") AND isfinite("RegistradoEnUtc") AND "OcurridoEnUtc" <= "RegistradoEnUtc"
            AND ("ParalizadaPorUsuarioId" IS NULL) = ("ParalizadaEnUtc" IS NULL)
            AND ("CerradoPorUsuarioId" IS NULL) = ("CerradoEnUtc" IS NULL)
            AND ("ParalizadaEnUtc" IS NULL OR (isfinite("ParalizadaEnUtc") AND "ParalizadaEnUtc" >= "RegistradoEnUtc"))
            AND ("CerradoEnUtc" IS NULL OR (isfinite("CerradoEnUtc") AND "CerradoEnUtc" >= coalesce("ParalizadaEnUtc", "RegistradoEnUtc")))
            AND length(btrim("Descripcion")) > 0 AND "Descripcion" !~ '[[:cntrl:]]'
            AND array_position("EmpresasPresentesCentro", NULL) IS NULL
            """.ReplaceLineEndings("\n")));
        builder.HasKey(s => s.Id);
        builder.Property(s => s.Tipo).HasConversion<string>().HasMaxLength(20);
        builder.Property(s => s.Descripcion).HasMaxLength(1000);
        builder.Property(s => s.Version).IsConcurrencyToken();
        builder.HasOne<ZonaTrabajoCentro>().WithMany().HasForeignKey(s => new { s.TenantId, s.ZonaId, s.CentroId })
            .HasPrincipalKey(z => new { z.TenantId, z.Id, z.CentroId }).OnDelete(DeleteBehavior.Restrict);
        builder.HasMany(s => s.Medidas).WithOne().HasForeignKey(m => new { m.TenantId, m.SucesoId })
            .HasPrincipalKey(s => new { s.TenantId, s.Id }).OnDelete(DeleteBehavior.Restrict);
        builder.Navigation(s => s.Medidas).UsePropertyAccessMode(PropertyAccessMode.Field);
        builder.HasIndex(s => new { s.TenantId, s.CentroId, s.OcurridoEnUtc, s.Id });
        builder.HasIndex(s => new { s.TenantId, s.ZonaId })
            .HasFilter("\"ParalizadaEnUtc\" IS NOT NULL AND \"CerradoEnUtc\" IS NULL");
    }
}

public sealed class MedidaCorrectoraCentroConfiguration : IEntityTypeConfiguration<MedidaCorrectoraCentro>
{
    public void Configure(EntityTypeBuilder<MedidaCorrectoraCentro> builder)
    {
        builder.ToTable("MedidasCorrectorasCentro", t => t.HasCheckConstraint("CK_MedidaCorrectoraCentro_Estado", """
            isfinite("CreadaEnUtc") AND length(btrim("Medida")) > 0 AND "Medida" !~ '[[:cntrl:]]'
            AND ("ResueltaPorUsuarioId" IS NULL) = ("ResueltaEnUtc" IS NULL)
            AND ("Evidencia" IS NULL) = ("ResueltaEnUtc" IS NULL)
            AND ("ResueltaEnUtc" IS NULL OR (isfinite("ResueltaEnUtc") AND "ResueltaEnUtc" >= "CreadaEnUtc"
                AND length(btrim("Evidencia")) > 0 AND "Evidencia" !~ '[[:cntrl:]]'))
            """.ReplaceLineEndings("\n")));
        builder.HasKey(m => m.Id);
        builder.Property(m => m.Medida).HasMaxLength(1000);
        builder.Property(m => m.Evidencia).HasMaxLength(1000);
    }
}
