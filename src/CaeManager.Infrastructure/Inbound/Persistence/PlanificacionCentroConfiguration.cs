using CaeManager.Domain.Centros;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.CoordinacionPreventiva;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public sealed class ZonaTrabajoCentroConfiguration : IEntityTypeConfiguration<ZonaTrabajoCentro>
{
    public void Configure(EntityTypeBuilder<ZonaTrabajoCentro> builder)
    {
        builder.ToTable("ZonasTrabajoCentro", t => t.HasCheckConstraint("CK_ZonaTrabajoCentro_Nombre",
            "\"Nombre\" = btrim(\"Nombre\") AND length(\"Nombre\") > 0 AND \"Nombre\" !~ '[[:cntrl:]]'"));
        builder.HasKey(z => z.Id);
        builder.Property(z => z.Nombre).HasMaxLength(ZonaTrabajoCentro.LongitudMaxima);
        builder.Property(z => z.Version).IsConcurrencyToken();
        builder.HasOne<Centro>().WithMany().HasForeignKey(z => new { z.TenantId, z.CentroId })
            .HasPrincipalKey(c => new { c.TenantId, c.Id }).OnDelete(DeleteBehavior.Restrict);
    }
}

public sealed class TrabajoProgramadoCentroConfiguration : IEntityTypeConfiguration<TrabajoProgramadoCentro>
{
    public void Configure(EntityTypeBuilder<TrabajoProgramadoCentro> builder)
    {
        builder.ToTable("TrabajosProgramadosCentro", t => t.HasCheckConstraint("CK_TrabajoProgramadoCentro_Franja",
            "\"DesdeUtc\" < \"HastaUtc\" AND \"ModificadoEnUtc\" <= \"DesdeUtc\" AND isfinite(\"HastaUtc\") AND isfinite(\"DesdeUtc\")"));
        builder.HasKey(p => p.Id);
        builder.Property(p => p.Version).IsConcurrencyToken();
        builder.HasOne<ZonaTrabajoCentro>().WithMany().HasForeignKey(p => new { p.TenantId, p.ZonaId, p.CentroId })
            .HasPrincipalKey(z => new { z.TenantId, z.Id, z.CentroId }).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<ParticipacionContratoAcceso>().WithMany()
            .HasForeignKey(p => new { p.TenantId, p.ParticipacionContratoAccesoId, p.ContratoAccesoId, p.EmpresaContratistaId })
            .HasPrincipalKey(p => new { p.TenantId, p.Id, p.ContratoAccesoId, p.EmpresaContratistaId })
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<ActividadContrato>().WithMany()
            .HasForeignKey(p => new { p.TenantId, p.ActividadContratoId })
            .HasPrincipalKey(a => new { a.TenantId, a.Id }).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(p => new { p.TenantId, p.CentroId, p.DesdeUtc, p.HastaUtc }).HasFilter("\"CanceladoEnUtc\" IS NULL");
        builder.HasIndex(p => new { p.TenantId, p.ZonaId, p.ParticipacionContratoAccesoId, p.ActividadContratoId, p.DesdeUtc, p.HastaUtc })
            .IsUnique().HasFilter("\"CanceladoEnUtc\" IS NULL").HasDatabaseName("UX_TrabajoProgramadoCentro_Franja");
    }
}
