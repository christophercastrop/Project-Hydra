using CaeManager.Domain.Centros;
using CaeManager.Domain.Inbound.FormulariosCentro;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Plantillas;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public sealed class PublicacionFormularioCentroConfiguration : IEntityTypeConfiguration<PublicacionFormularioCentro>
{
    public void Configure(EntityTypeBuilder<PublicacionFormularioCentro> builder)
    {
        builder.ToTable("PublicacionesFormularioCentro", t =>
        {
            t.HasCheckConstraint("CK_PublicacionFormulario_Version", """
                "Idioma" COLLATE "C" ~ '^[a-z]{2,3}(-[a-z]{2,8})*$'
                AND "HuellaSha256" COLLATE "C" ~ '^[0-9a-f]{64}$'
                AND "PublicadaPorUsuarioId" <> '00000000-0000-0000-0000-000000000000'
                """.ReplaceLineEndings("\n"));
            t.HasCheckConstraint("CK_PublicacionFormulario_Retirada", """
                ("RetiradaEnUtc" IS NULL AND "RetiradaPorUsuarioId" IS NULL)
                OR ("RetiradaEnUtc" IS NOT NULL AND "RetiradaPorUsuarioId" IS NOT NULL
                    AND "RetiradaPorUsuarioId" <> '00000000-0000-0000-0000-000000000000'
                    AND "RetiradaEnUtc" >= "PublicadaEnUtc")
                """.ReplaceLineEndings("\n"));
            t.HasCheckConstraint("CK_PublicacionFormulario_Tabla", """
                array_position("CamposAbiertos", NULL) IS NULL AND array_position("Columnas", NULL) IS NULL
                AND ((cardinality("Columnas") = 0 AND "FilasPorPagina" IS NULL AND "Paso" IS NULL)
                    OR (cardinality("Columnas") > 0 AND "FilasPorPagina" IS NOT NULL AND "Paso" IS NOT NULL
                        AND "FilasPorPagina" BETWEEN 1 AND 200 AND "Paso" > 0 AND "Paso" < 'Infinity'::double precision))
                """.ReplaceLineEndings("\n"));
        });
        builder.HasKey(p => p.Id);
        builder.Property(p => p.Idioma).HasMaxLength(16);
        builder.Property(p => p.HuellaSha256).HasMaxLength(64);
        builder.Property(p => p.RetiradaEnUtc).IsConcurrencyToken();
        builder.HasIndex(p => new { p.TenantId, p.CentroId, p.RequisitoId, p.Idioma })
            .HasDatabaseName("UX_PublicacionFormulario_Activa").IsUnique().HasFilter("\"RetiradaEnUtc\" IS NULL");
        builder.HasOne<Centro>().WithMany().HasForeignKey(p => new { p.TenantId, p.CentroId })
            .HasPrincipalKey(c => new { c.TenantId, c.Id }).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<RequisitoPlantilla>().WithMany().HasForeignKey(p => new { p.TenantId, p.RequisitoId })
            .HasPrincipalKey(r => new { r.TenantId, r.Id }).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<PlantillaDocumentoVersion>().WithMany().HasForeignKey(p => new { p.TenantId, p.PlantillaDocumentoVersionId })
            .HasPrincipalKey(v => new { v.TenantId, v.Id }).OnDelete(DeleteBehavior.Restrict);
    }
}
