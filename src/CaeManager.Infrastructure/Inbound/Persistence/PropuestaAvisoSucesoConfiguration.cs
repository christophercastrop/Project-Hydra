using CaeManager.Domain.Inbound.CoordinacionPreventiva;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public sealed class PropuestaAvisoSucesoConfiguration : IEntityTypeConfiguration<PropuestaAvisoSuceso>
{
    public void Configure(EntityTypeBuilder<PropuestaAvisoSuceso> builder)
    {
        builder.ToTable("PropuestasAvisoSuceso", t => t.HasCheckConstraint("CK_PropuestaAvisoSuceso_Datos",
            "\"Motivo\" IN ('Accidente', 'Paralizacion') AND isfinite(\"PreparadaEnUtc\")"));
        builder.HasKey(p => p.Id);
        builder.Property(p => p.Motivo).HasConversion<string>().HasMaxLength(20);
        builder.HasOne<SucesoPreventivoCentro>().WithMany().HasForeignKey(p => new { p.TenantId, p.SucesoId })
            .HasPrincipalKey(s => new { s.TenantId, s.Id }).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(p => new { p.TenantId, p.SucesoId, p.Motivo }).IsUnique().HasDatabaseName("UX_PropuestaAvisoSuceso_Hecho");
        builder.HasIndex(p => new { p.TenantId, p.EventoId }).IsUnique().HasDatabaseName("UX_PropuestaAvisoSuceso_Evento");
    }
}
