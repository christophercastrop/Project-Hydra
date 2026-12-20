using CaeManager.Domain.Centros;
using CaeManager.Domain.Inbound.CoordinacionPreventiva;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public sealed class ReglaDocumentalPermisoCentroConfiguration : IEntityTypeConfiguration<ReglaDocumentalPermisoCentro>
{
    public void Configure(EntityTypeBuilder<ReglaDocumentalPermisoCentro> builder)
    {
        builder.ToTable("ReglasDocumentalesPermisoCentro", t =>
            t.HasCheckConstraint("CK_ReglaDocumentalPermisoCentro_Datos", """
                (("Revision" = 1 AND "AnteriorId" IS NULL AND cardinality("Formacion") + cardinality("EntregaEpi") > 0)
                    OR ("Revision" > 1 AND "AnteriorId" IS NOT NULL AND "AnteriorId" <> "Id"))
                AND "Tipo" IN ('EnCaliente', 'EnAltura', 'EspacioConfinado', 'Electrico')
                AND cardinality("Formacion") <= 100 AND cardinality("EntregaEpi") <= 100
                AND coalesce(array_ndims("Formacion"), 1) = 1 AND coalesce(array_lower("Formacion", 1), 1) = 1
                AND coalesce(array_ndims("EntregaEpi"), 1) = 1 AND coalesce(array_lower("EntregaEpi", 1), 1) = 1
                AND array_position("Formacion", NULL) IS NULL AND array_position("EntregaEpi", NULL) IS NULL
                AND NOT ("Formacion" && "EntregaEpi")
                """.ReplaceLineEndings("\n")));
        builder.HasKey(m => m.Id);
        builder.Property(m => m.Tipo).HasConversion<string>().HasMaxLength(32);
        builder.HasOne<Centro>().WithMany().HasForeignKey(m => new { m.TenantId, m.CentroId })
            .HasPrincipalKey(c => new { c.TenantId, c.Id }).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(m => new { m.TenantId, m.CentroId, m.ActividadId, m.Tipo, m.Revision }).IsUnique()
            .HasDatabaseName("UX_ReglaDocumentalPermisoCentro_Revision");
    }
}
