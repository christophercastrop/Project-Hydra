using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.Puestos;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CaeManager.Infrastructure.Inbound.Persistence;

/// <summary>
/// Puestos propios de un Cliente empresarial. Las FK compuestas mantienen puesto, Cliente empresarial y documentos en el
/// mismo Tenant.
/// </summary>
public class PuestoClienteEmpresarialConfiguration : IEntityTypeConfiguration<PuestoClienteEmpresarial>
{
    public void Configure(EntityTypeBuilder<PuestoClienteEmpresarial> builder)
    {
        var nombre = nameof(PuestoClienteEmpresarial.Nombre);
        var cno = nameof(PuestoClienteEmpresarial.CodigoCno);
        builder.ToTable("PuestosClienteEmpresarial", t =>
        {
            t.HasCheckConstraint("CK_PuestosClienteEmpresarial_Nombre", $"btrim(\"{nombre}\") <> ''");
            t.HasCheckConstraint(
                "CK_PuestosClienteEmpresarial_CodigoCno", $"\"{cno}\" IS NULL OR \"{cno}\" ~ '{PuestoClienteEmpresarial.PatronCno}'");
        });
        builder.HasKey(p => p.Id);
        builder.Property(p => p.Nombre).HasMaxLength(PuestoClienteEmpresarial.LongitudMaximaNombre);
        builder.Property(p => p.CodigoCno).HasMaxLength(PuestoClienteEmpresarial.LongitudCno);

        builder.HasMany(p => p.Documentos)
            .WithOne()
            .HasForeignKey(d => new { d.TenantId, d.PuestoId })
            .HasPrincipalKey(p => new { p.TenantId, p.Id })
            .OnDelete(DeleteBehavior.Cascade);
        builder.Navigation(p => p.Documentos).UsePropertyAccessMode(PropertyAccessMode.Field);

        // Respalda a ExisteConNombreAsync si dos altas se cruzan.
        builder.HasIndex(p => new { p.TenantId, p.ClienteEmpresarialId, p.Nombre }).IsUnique()
            .HasFilter($"NOT \"{nameof(PuestoClienteEmpresarial.EstaEliminado)}\"");

        builder.HasOne<Empresa>().WithMany()
            .HasForeignKey(p => new { p.TenantId, p.ClienteEmpresarialId })
            .HasPrincipalKey(e => new { e.TenantId, e.Id })
            .OnDelete(DeleteBehavior.Restrict);

        // Filtro global (soft delete + tenant) centralizado en CaeManagerDbContext.OnModelCreating.
    }
}

public class DocumentoPuestoClienteEmpresarialConfiguration : IEntityTypeConfiguration<DocumentoPuestoClienteEmpresarial>
{
    public void Configure(EntityTypeBuilder<DocumentoPuestoClienteEmpresarial> builder)
    {
        builder.ToTable("DocumentosPuestoClienteEmpresarial");
        builder.HasKey(d => d.Id);
        // El Id lo pone el dominio: un documento añadido a un puesto ya rastreado es un alta, no una modificación.
        builder.Property(d => d.Id).ValueGeneratedNever();
        builder.HasIndex(d => new { d.TenantId, d.PuestoId, d.TipoDocumentoId }).IsUnique();
        builder.HasOne<TipoDocumento>().WithMany()
            .HasForeignKey(d => new { d.TenantId, d.TipoDocumentoId })
            .HasPrincipalKey(t => new { t.TenantId, t.Id })
            .OnDelete(DeleteBehavior.Restrict);
    }
}

/// <summary>Habilitación de un puesto, del catálogo común o propio, para un Cliente empresarial.</summary>
public class HabilitacionPuestoClienteEmpresarialConfiguration : IEntityTypeConfiguration<HabilitacionPuestoClienteEmpresarial>
{
    public void Configure(EntityTypeBuilder<HabilitacionPuestoClienteEmpresarial> builder)
    {
        var catalogo = nameof(HabilitacionPuestoClienteEmpresarial.PuestoCatalogoId);
        var propio = nameof(HabilitacionPuestoClienteEmpresarial.PuestoPropioId);
        builder.ToTable("HabilitacionesPuestoClienteEmpresarial", t => t.HasCheckConstraint(
            "CK_HabilitacionesPuestoClienteEmpresarial_UnPuesto", $"(\"{catalogo}\" IS NULL) <> (\"{propio}\" IS NULL)"));
        builder.HasKey(h => h.Id);

        // Nombres propios: los que genera EF pasan de 63 caracteres, el máximo de PostgreSQL.
        builder.HasIndex(h => new { h.TenantId, h.ClienteEmpresarialId, h.PuestoCatalogoId }).IsUnique()
            .HasDatabaseName("UX_HabilitacionesPuestoClienteEmpresarial_Catalogo")
            .HasFilter($"\"{catalogo}\" IS NOT NULL");
        builder.HasIndex(h => new { h.TenantId, h.ClienteEmpresarialId, h.PuestoPropioId }).IsUnique()
            .HasDatabaseName("UX_HabilitacionesPuestoClienteEmpresarial_Propio")
            .HasFilter($"\"{propio}\" IS NOT NULL");
        builder.HasIndex(h => h.PuestoCatalogoId).HasDatabaseName("IX_HabilitacionesPuestoClienteEmpresarial_PuestoCatalogoId");

        builder.HasOne<Empresa>().WithMany()
            .HasForeignKey(h => new { h.TenantId, h.ClienteEmpresarialId })
            .HasPrincipalKey(e => new { e.TenantId, e.Id })
            .HasConstraintName("FK_HabilitacionesPuestoClienteEmpresarial_ClienteEmpresarial")
            .OnDelete(DeleteBehavior.Restrict);
        // El catálogo común es global (sin Tenant): FK simple. El propio, del mismo Tenant y del mismo Cliente empresarial.
        builder.HasOne<PuestoCatalogo>().WithMany().HasForeignKey(h => h.PuestoCatalogoId)
            .HasConstraintName("FK_HabilitacionesPuestoClienteEmpresarial_PuestoCatalogo")
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<PuestoClienteEmpresarial>().WithMany()
            .HasForeignKey(h => new { h.TenantId, h.ClienteEmpresarialId, h.PuestoPropioId })
            .HasPrincipalKey(p => new { p.TenantId, p.ClienteEmpresarialId, p.Id })
            .HasConstraintName("FK_HabilitacionesPuestoClienteEmpresarial_PuestoPropio")
            .OnDelete(DeleteBehavior.Restrict);
    }
}
