using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.ContratosAcceso;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CaeManager.Infrastructure.Inbound.Persistence;

/// <summary>
/// Actividades del catálogo base de un contrato de acceso (Q-5), del Tenant TCE. El contrato, del mismo Tenant: FK compuesta.
/// La Actividad, del catálogo global sin Tenant: FK simple, como en <see cref="PlantillaRequisitosConfiguration"/>.
/// </summary>
public class ActividadContratoConfiguration : IEntityTypeConfiguration<ActividadContrato>
{
    public void Configure(EntityTypeBuilder<ActividadContrato> builder)
    {
        builder.ToTable("ActividadesContrato");
        builder.HasKey(a => a.Id);

        // La misma Actividad, una vez por contrato.
        builder.HasIndex(a => new { a.TenantId, a.ContratoAccesoId, a.ActividadId }).IsUnique();

        builder.HasOne<ContratoAcceso>().WithMany()
            .HasForeignKey(a => new { a.TenantId, a.ContratoAccesoId })
            .HasPrincipalKey(c => new { c.TenantId, c.Id })
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<ActividadCatalogo>().WithMany().HasForeignKey(a => a.ActividadId).OnDelete(DeleteBehavior.Restrict);

        // Filtro global (soft delete + tenant) centralizado en CaeManagerDbContext.OnModelCreating.
    }
}

/// <summary>
/// Riesgos del catálogo base de un contrato de acceso (CA-4), del Tenant TCE. El CHECK repite que quién y cuándo validó van
/// si y solo si está validado.
/// </summary>
public class RiesgoContratoConfiguration : IEntityTypeConfiguration<RiesgoContrato>
{
    public void Configure(EntityTypeBuilder<RiesgoContrato> builder)
    {
        var validado = nameof(RiesgoContrato.Validado);
        builder.ToTable("RiesgosContrato", t => t.HasCheckConstraint(
            "CK_RiesgosContrato_ValidacionCompleta",
            $"\"{validado}\" = (\"{nameof(RiesgoContrato.ValidadoPorUsuarioId)}\" IS NOT NULL) " +
            $"AND \"{validado}\" = (\"{nameof(RiesgoContrato.ValidadoEnUtc)}\" IS NOT NULL)"));
        builder.HasKey(r => r.Id);

        // El mismo riesgo, una vez por contrato.
        builder.HasIndex(r => new { r.TenantId, r.ContratoAccesoId, r.RiesgoId }).IsUnique();

        builder.HasOne<ContratoAcceso>().WithMany()
            .HasForeignKey(r => new { r.TenantId, r.ContratoAccesoId })
            .HasPrincipalKey(c => new { c.TenantId, c.Id })
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<RiesgoCatalogo>().WithMany().HasForeignKey(r => r.RiesgoId).OnDelete(DeleteBehavior.Restrict);

        // Filtro global (soft delete + tenant) centralizado en CaeManagerDbContext.OnModelCreating.
    }
}
