using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.PerfilesTrabajador;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public sealed class CorreccionPerfilTrabajadorConfiguration : IEntityTypeConfiguration<CorreccionPerfilTrabajador>
{
    public void Configure(EntityTypeBuilder<CorreccionPerfilTrabajador> builder)
    {
        builder.ToTable("CorreccionesPerfilTrabajador", t =>
        {
            t.HasCheckConstraint("CK_CorreccionesPerfilTrabajador_TecAjeno", "\"TenantOrigenId\" <> \"TenantId\"");
            t.HasCheckConstraint("CK_CorreccionesPerfilTrabajador_Revision", "\"Revision\" > 0");
        });
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Retirada).HasDefaultValue(false);
        builder.Property(c => c.ActividadIds).HasField("_actividadIds").HasColumnType("uuid[]").IsRequired();
        builder.Property(c => c.RiesgoIds).HasField("_riesgoIds").HasColumnType("uuid[]").IsRequired();
        builder.HasIndex(c => new { c.TenantId, c.ContratoAccesoId, c.TenantOrigenId, c.TrabajadorOrigenId, c.Revision })
            .IsUnique().HasDatabaseName("UX_CorreccionesPerfilTrabajador_Revision");

        // La retirada del Tenant TCE también funciona desde la versión que solo conoce el contrato.
        builder.HasOne<ContratoAcceso>().WithMany()
            .HasForeignKey(c => new { c.TenantId, c.ContratoAccesoId })
            .HasPrincipalKey(c => new { c.TenantId, c.Id })
            .OnDelete(DeleteBehavior.Cascade).HasConstraintName("FK_CorreccionesPerfilTrabajador_Contrato");
        builder.HasOne<PuestoCatalogo>().WithMany().HasForeignKey(c => c.PuestoId).OnDelete(DeleteBehavior.Restrict);

        // Sin FK entre Tenants. El disparador comprueba el origen contra la asignación confirmada en ese contrato.
    }
}
