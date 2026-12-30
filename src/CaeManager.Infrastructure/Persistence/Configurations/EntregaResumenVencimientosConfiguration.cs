using CaeManager.Domain.Alertas;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CaeManager.Infrastructure.Persistence.Configurations;

public sealed class EntregaResumenVencimientosConfiguration : IEntityTypeConfiguration<EntregaResumenVencimientos>
{
    internal const string Indice = "UX_EntregasResumen_Tenant_Dia_Destinatario";

    public void Configure(EntityTypeBuilder<EntregaResumenVencimientos> builder)
    {
        builder.ToTable("EntregasResumenVencimientos");
        builder.HasKey(e => e.Id);
        builder.Property(e => e.HuellaDestinatario).IsRequired().HasMaxLength(64);
        builder.Property(e => e.Reintentable).IsConcurrencyToken();
        builder.HasIndex(e => new { e.TenantId, e.DiaNegocio, e.HuellaDestinatario })
            .IsUnique().HasDatabaseName(Indice);
    }
}
