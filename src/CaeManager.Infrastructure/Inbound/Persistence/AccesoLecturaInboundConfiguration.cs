using CaeManager.Domain.Inbound.AutorizacionesLectura;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public class AccesoLecturaInboundConfiguration : IEntityTypeConfiguration<AccesoLecturaInbound>
{
    public void Configure(EntityTypeBuilder<AccesoLecturaInbound> builder)
    {
        builder.ToTable("AccesosLecturaInbound", t =>
        {
            t.HasCheckConstraint(
                "CK_AccesosLecturaInbound_DocumentoSegunTipo",
                "(\"Tipo\" IN ('Listado', 'Perfiles', 'Asignaciones', 'IndicePendientes', 'EntregasSinDecidir') AND \"DocumentoId\" IS NULL) OR (\"Tipo\" = 'Apertura' AND \"DocumentoId\" IS NOT NULL)");
            // B-09a2: cada lectura la ampara exactamente una cosa, el consentimiento (desde B-09a2) o la autorización M1 (antes).
            t.HasCheckConstraint(
                "CK_AccesosLecturaInbound_UnAmparo",
                $"num_nonnulls(\"{nameof(AccesoLecturaInbound.AutorizacionId)}\", \"{nameof(AccesoLecturaInbound.ConsentimientoId)}\") = 1");
            // La lectura del sistema va sin usuario, y ninguna otra: una persona no puede figurar como el sistema ni al revés.
            t.HasCheckConstraint(
                "CK_AccesosLecturaInbound_UsuarioSegunTipo",
                "(\"Tipo\" IN ('IndicePendientes', 'EntregasSinDecidir')) = (\"UsuarioId\" IS NULL)");
        });
        builder.HasKey(a => a.Id);

        builder.Property(a => a.Tipo).HasConversion<string>().HasMaxLength(20).IsRequired();

        builder.HasIndex(a => new { a.TenantId, a.AutorizacionId, a.MomentoUtc })
            .HasDatabaseName("IX_AccesosLecturaInbound_Autorizacion");
        builder.HasIndex(a => new { a.TenantId, a.ConsentimientoId, a.MomentoUtc })
            .HasDatabaseName("IX_AccesosLecturaInbound_Consentimiento");

        // Compuestas con TenantId: el acceso y lo que lo ampara son siempre del mismo Tenant. ContratoAccesoId,
        // TenantLectorId y UsuarioId son de otro Tenant y no admiten FK.
        builder.HasOne<AutorizacionLecturaDocumental>().WithMany()
            .HasForeignKey(a => new { a.TenantId, a.AutorizacionId })
            .HasPrincipalKey(a => new { a.TenantId, a.Id })
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<ConsentimientoLecturaDocumental>().WithMany()
            .HasForeignKey(a => new { a.TenantId, a.ConsentimientoId })
            .HasPrincipalKey(c => new { c.TenantId, c.Id })
            .OnDelete(DeleteBehavior.Restrict);

        // Filtro global de tenant centralizado en CaeManagerDbContext.OnModelCreating.
    }
}
