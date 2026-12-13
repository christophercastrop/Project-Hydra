using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Cumplimiento;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public sealed class EstadoCumplimientoInboundConfiguration : IEntityTypeConfiguration<EstadoCumplimientoInbound>
{
    public void Configure(EntityTypeBuilder<EstadoCumplimientoInbound> builder)
    {
        builder.ToTable("EstadosCumplimientoInbound");
        builder.HasKey(e => e.Id);
        builder.Property(e => e.Estado).HasMaxLength(30);
        builder.Property(e => e.Causa).HasMaxLength(30);
        builder.Property(e => e.Revision).IsConcurrencyToken();
        builder.HasIndex(e => new { e.TenantId, e.ContratoAccesoId, e.ParticipacionId, e.TrabajadorOrigenId, e.TipoDocumentoId })
            .IsUnique().HasDatabaseName("UX_EstadosCumplimientoInbound_Requisito");
        builder.HasOne<ParticipacionContratoAcceso>().WithMany()
            .HasForeignKey(e => new { e.TenantId, e.ParticipacionId, e.ContratoAccesoId, e.EmpresaContratistaId })
            .HasPrincipalKey(p => new { p.TenantId, p.Id, p.ContratoAccesoId, p.EmpresaContratistaId })
            .OnDelete(DeleteBehavior.Restrict).HasConstraintName("FK_EstadosCumplimientoInbound_Participacion");
        builder.HasIndex(e => new { e.TenantId, e.ParticipacionId, e.ContratoAccesoId, e.EmpresaContratistaId })
            .HasDatabaseName("IX_EstadosCumplimientoInbound_Participacion");
    }
}

public sealed class CambioCumplimientoInboundConfiguration : IEntityTypeConfiguration<CambioCumplimientoInbound>
{
    public void Configure(EntityTypeBuilder<CambioCumplimientoInbound> builder)
    {
        builder.ToTable("CambiosCumplimientoInbound");
        builder.HasKey(c => c.Id);
        builder.Property(c => c.FechadoAlProcesar).HasDefaultValue(false);
        builder.Property(c => c.Estado).HasMaxLength(30);
        builder.Property(c => c.Causa).HasMaxLength(30);
        builder.HasOne<EstadoCumplimientoInbound>().WithMany()
            .HasForeignKey(c => new { c.TenantId, c.EstadoCumplimientoId })
            .HasPrincipalKey(e => new { e.TenantId, e.Id })
            .OnDelete(DeleteBehavior.Restrict).HasConstraintName("FK_CambiosCumplimientoInbound_Estado");
        builder.HasIndex(c => new { c.TenantId, c.EstadoCumplimientoId, c.Revision })
            .IsUnique().HasDatabaseName("UX_CambiosCumplimientoInbound_Revision");
    }
}

public sealed class VigenciaCumplimientoInboundConfiguration : IEntityTypeConfiguration<VigenciaCumplimientoInbound>
{
    public void Configure(EntityTypeBuilder<VigenciaCumplimientoInbound> builder)
    {
        builder.ToTable("VigenciasCumplimientoInbound");
        builder.HasKey(v => v.Id);
        // Permite la retirada de un Tenant de demostración por el superusuario de la ranura anterior.
        builder.HasOne<ContratoAcceso>().WithMany()
            .HasForeignKey(v => new { v.TenantId, v.ContratoAccesoId })
            .HasPrincipalKey(c => new { c.TenantId, c.Id })
            .OnDelete(DeleteBehavior.Cascade).HasConstraintName("FK_VigenciasCumplimientoInbound_Contrato");
        builder.HasIndex(v => new { v.TenantId, v.ContratoAccesoId, v.Revision })
            .IsUnique().HasDatabaseName("UX_VigenciasCumplimientoInbound_Revision");
    }
}
