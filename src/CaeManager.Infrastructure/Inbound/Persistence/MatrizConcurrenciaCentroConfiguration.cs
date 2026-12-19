using CaeManager.Domain.Centros;
using CaeManager.Domain.Inbound.CoordinacionPreventiva;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public sealed class MatrizConcurrenciaCentroConfiguration : IEntityTypeConfiguration<MatrizConcurrenciaCentro>
{
    public void Configure(EntityTypeBuilder<MatrizConcurrenciaCentro> builder)
    {
        builder.ToTable("MatricesConcurrenciaCentro", t =>
            t.HasCheckConstraint("CK_MatrizConcurrenciaCentro_Pares", """
                (("Revision" = 1 AND "AnteriorId" IS NULL AND cardinality("ActividadesPorPares") > 0)
                    OR ("Revision" > 1 AND "AnteriorId" IS NOT NULL AND "AnteriorId" <> "Id"))
                AND cardinality("ActividadesPorPares") <= 1000 AND cardinality("ActividadesPorPares") % 2 = 0
                AND coalesce(array_ndims("ActividadesPorPares"), 1) = 1 AND coalesce(array_lower("ActividadesPorPares", 1), 1) = 1
                AND array_position("ActividadesPorPares", NULL) IS NULL
                """.ReplaceLineEndings("\n")));
        builder.HasKey(m => m.Id);
        builder.HasOne<Centro>().WithMany().HasForeignKey(m => new { m.TenantId, m.CentroId })
            .HasPrincipalKey(c => new { c.TenantId, c.Id }).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(m => new { m.TenantId, m.CentroId, m.Revision }).IsUnique()
            .HasDatabaseName("UX_MatrizConcurrenciaCentro_Revision");
    }
}
