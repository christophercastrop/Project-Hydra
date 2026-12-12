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

        // Una versión por Trabajador y día de inicio (P-6): dos cambios el mismo día sustituyen la de mañana, no la duplican.
        // El valor por defecto (hoy en Europe/Madrid) solo lo usa un alta que no lo informa, la de la ranura anterior del relevo.
        builder.Property(p => p.VigenteDesde).HasDefaultValueSql("(now() AT TIME ZONE 'Europe/Madrid')::date");
        builder.HasIndex(p => new { p.TenantId, p.TrabajadorId, p.VigenteDesde }).IsUnique();
        builder.HasOne<Trabajador>().WithMany()
            .HasForeignKey(p => new { p.TenantId, p.TrabajadorId })
            .HasPrincipalKey(t => new { t.TenantId, t.Id })
            .OnDelete(DeleteBehavior.Restrict);
    }
}
