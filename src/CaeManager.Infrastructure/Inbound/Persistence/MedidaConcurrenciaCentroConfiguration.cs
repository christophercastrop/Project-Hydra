using CaeManager.Domain.Inbound.CoordinacionPreventiva;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public sealed class MedidaConcurrenciaCentroConfiguration : IEntityTypeConfiguration<MedidaConcurrenciaCentro>
{
    public void Configure(EntityTypeBuilder<MedidaConcurrenciaCentro> builder)
    {
        builder.ToTable("MedidasConcurrenciaCentro", t => t.HasCheckConstraint("CK_MedidaConcurrenciaCentro_Datos", """
            "PrimerTrabajoId" < "SegundoTrabajoId" AND "DesdeUtc" < "HastaUtc"
            AND isfinite("AcordadaEnUtc") AND "AcordadaEnUtc" < "HastaUtc"
            AND length(btrim("Medida")) > 0 AND "Medida" !~ '[[:cntrl:]]'
            """.ReplaceLineEndings("\n")));
        builder.HasKey(m => m.Id);
        builder.Property(m => m.Medida).HasMaxLength(MedidaConcurrenciaCentro.LongitudMaxima);
        builder.HasOne<MatrizConcurrenciaCentro>().WithMany().HasForeignKey(m => new { m.TenantId, m.MatrizId, m.CentroId })
            .HasPrincipalKey(m => new { m.TenantId, m.Id, m.CentroId }).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<ZonaTrabajoCentro>().WithMany().HasForeignKey(m => new { m.TenantId, m.ZonaId, m.CentroId })
            .HasPrincipalKey(z => new { z.TenantId, z.Id, z.CentroId }).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<TrabajoProgramadoCentro>().WithMany().HasForeignKey(m => new { m.TenantId, m.PrimerTrabajoId, m.CentroId })
            .HasPrincipalKey(t => new { t.TenantId, t.Id, t.CentroId }).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<TrabajoProgramadoCentro>().WithMany().HasForeignKey(m => new { m.TenantId, m.SegundoTrabajoId, m.CentroId })
            .HasPrincipalKey(t => new { t.TenantId, t.Id, t.CentroId }).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(m => new
        {
            m.TenantId,
            m.MatrizId,
            m.PrimerTrabajoId,
            m.SegundoTrabajoId,
            m.PrimeraVersion,
            m.SegundaVersion
        }).IsUnique().HasDatabaseName("UX_MedidaConcurrenciaCentro_Cruce");
    }
}
