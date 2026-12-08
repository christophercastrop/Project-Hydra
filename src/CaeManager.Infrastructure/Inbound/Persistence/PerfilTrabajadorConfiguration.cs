using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.PerfilesTrabajador;
using CaeManager.Domain.Trabajadores;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public class PerfilTrabajadorConfiguration : IEntityTypeConfiguration<PerfilTrabajador>
{
    public void Configure(EntityTypeBuilder<PerfilTrabajador> builder)
    {
        builder.ToTable("PerfilesTrabajador", t => t.HasCheckConstraint(
            "CK_PerfilesTrabajador_CodigoConvenio", $"\"CodigoConvenio\" ~ '{PerfilTrabajador.PatronCodigoConvenio}'"));
        builder.HasKey(p => p.Id);

        builder.Property(p => p.CodigoConvenio).IsRequired().HasMaxLength(PerfilTrabajador.LongitudCodigoConvenio);
        builder.Property(p => p.CodigoPuesto).IsRequired().HasMaxLength(ReglasCatalogoBase.LongitudMaximaCodigo);

        builder.Property(p => p.CodigosActividades)
            .HasField("_codigosActividades").HasColumnType("text[]").IsRequired();
        builder.Property(p => p.CodigosRiesgos)
            .HasField("_codigosRiesgos").HasColumnType("text[]").IsRequired();

        builder.HasIndex(p => new { p.TenantId, p.TrabajadorId }).IsUnique();
        builder.HasOne<Trabajador>().WithOne()
            .HasForeignKey<PerfilTrabajador>(p => new { p.TenantId, p.TrabajadorId })
            .HasPrincipalKey<Trabajador>(t => new { t.TenantId, t.Id })
            .OnDelete(DeleteBehavior.Restrict);
    }
}
