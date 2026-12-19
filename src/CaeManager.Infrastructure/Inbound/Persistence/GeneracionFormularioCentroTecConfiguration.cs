using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.FormulariosCentro;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public sealed class GeneracionFormularioCentroTecConfiguration : IEntityTypeConfiguration<GeneracionFormularioCentroTec>
{
    public void Configure(EntityTypeBuilder<GeneracionFormularioCentroTec> builder)
    {
        builder.ToTable("GeneracionesFormularioCentroTec", t =>
        {
            t.HasCheckConstraint("CK_GeneracionFormularioTec_Origen", """
                "TenantId" <> "TenantTceId" AND "NumeroVersion" > 0
                AND "Idioma" COLLATE "C" ~ '^[a-z]{2,3}(-[a-z]{2,8})*$'
                AND "HuellaSha256" COLLATE "C" ~ '^[0-9a-f]{64}$'
                AND starts_with("ArchivoUrl", replace("TenantId"::text, '-', '') || '/')
                AND length("ArchivoUrl") > 33 AND strpos(substr("ArchivoUrl", 34), '/') = 0
                AND strpos("ArchivoUrl", '..') = 0 AND strpos("ArchivoUrl", chr(92)) = 0
                AND cardinality("Asignaciones") <= 200 AND coalesce(array_ndims("Asignaciones"), 1) = 1
                AND array_position("Asignaciones", NULL) IS NULL
                """.ReplaceLineEndings("\n"));
        });
        builder.HasKey(g => g.Id);
        builder.Property(g => g.Idioma).HasMaxLength(16);
        builder.Property(g => g.ArchivoUrl).HasMaxLength(500);
        builder.Property(g => g.HuellaSha256).HasMaxLength(64);
        builder.HasOne<Empresa>().WithMany().HasForeignKey(g => new { g.TenantId, g.EmpresaId })
            .HasPrincipalKey(e => new { e.TenantId, e.Id }).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(g => new { g.TenantId, g.ArchivoUrl }).IsUnique();
        builder.HasIndex(g => new { g.TenantId, g.ContratoAccesoId, g.RequisitoId, g.GeneradoEnUtc });
    }
}
