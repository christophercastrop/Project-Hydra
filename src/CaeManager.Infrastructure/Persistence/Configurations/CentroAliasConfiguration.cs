using CaeManager.Domain.Centros;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CaeManager.Infrastructure.Persistence.Configurations;

public class CentroAliasConfiguration : IEntityTypeConfiguration<CentroAlias>
{
    public void Configure(EntityTypeBuilder<CentroAlias> builder)
    {
        builder.ToTable("CentrosAlias");
        builder.HasKey(a => a.Id);

        builder.Property(a => a.Texto).IsRequired().HasMaxLength(CentroAlias.LongitudMaximaTexto);
        builder.Property(a => a.TextoNormalizado).IsRequired().HasMaxLength(CentroAlias.LongitudMaximaTexto);

        // FK compuesta con TenantId: la base rechaza un alias colgado de un Centro de otro Tenant propietario.
        // Cascade: el alias no significa nada sin su Centro.
        builder.HasOne<Centro>().WithMany()
            .HasForeignKey(a => new { a.TenantId, a.CentroId })
            .HasPrincipalKey(c => new { c.TenantId, c.Id })
            .OnDelete(DeleteBehavior.Cascade);

        // Dentro de un Centro no se repite. Entre Centros sí puede repetirse, a propósito (ver CentroAlias).
        builder.HasIndex(a => new { a.TenantId, a.CentroId, a.TextoNormalizado }).IsUnique();

        // Filtro global de Tenant centralizado en CaeManagerDbContext.OnModelCreating.
    }
}
