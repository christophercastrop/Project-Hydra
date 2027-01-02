using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public class ConsentimientoLecturaDocumentalConfiguration : IEntityTypeConfiguration<ConsentimientoLecturaDocumental>
{
    public void Configure(EntityTypeBuilder<ConsentimientoLecturaDocumental> builder)
    {
        // Respaldo en la base de las invariantes de ConsentimientoLecturaDocumental.Otorgar/Revocar. RLS, privilegios y el
        // disparador de inmutabilidad viven en la migración AnadeConsentimientoLecturaDocumental.
        builder.ToTable("ConsentimientosLecturaDocumental", t =>
        {
            t.HasCheckConstraint(
                "CK_ConsentimientosLectura_VersionTextoNoVacia",
                $"btrim(\"{nameof(ConsentimientoLecturaDocumental.VersionTexto)}\") <> ''");
            t.HasCheckConstraint(
                "CK_ConsentimientosLectura_RevocacionEntera",
                $"(\"{nameof(ConsentimientoLecturaDocumental.RevocadoEnUtc)}\" IS NULL) = " +
                $"(\"{nameof(ConsentimientoLecturaDocumental.RevocadoPorUsuarioId)}\" IS NULL)");
            t.HasCheckConstraint(
                "CK_ConsentimientosLectura_RevocacionNoAnterior",
                $"\"{nameof(ConsentimientoLecturaDocumental.RevocadoEnUtc)}\" IS NULL " +
                $"OR \"{nameof(ConsentimientoLecturaDocumental.RevocadoEnUtc)}\" >= \"{nameof(ConsentimientoLecturaDocumental.OtorgadoEnUtc)}\"");
        });
        builder.HasKey(c => c.Id);
        // Principal de la FK compuesta de AccesosLecturaInbound (B-09a2): la traza y el consentimiento que la ampara son
        // siempre del mismo Tenant TEC.
        builder.HasAlternateKey(c => new { c.TenantId, c.Id });
        builder.Property(c => c.EmpresaPropiaElegidaId).HasColumnName("EmpresaId");
        builder.HasOne<Empresa>().WithMany().HasForeignKey(c => new { c.TenantId, c.EmpresaPropiaElegidaId })
            .HasPrincipalKey(e => new { e.TenantId, e.Id }).OnDelete(DeleteBehavior.Restrict)
            .HasConstraintName("FK_Consentimientos_EmpresaPropia");
        builder.HasIndex(c => new { c.TenantId, c.EmpresaPropiaElegidaId }).HasDatabaseName("IX_Consentimientos_EmpresaPropia");
        builder.Property(c => c.VersionTexto).HasMaxLength(ConsentimientoLecturaDocumental.LongitudMaximaVersionTexto);

        // Un solo consentimiento sin revocar por Tenant TEC: cierra la carrera entre dos altas simultáneas. Revocar libera el
        // hueco y el consentimiento siguiente es otra fila.
        builder.HasIndex(c => c.TenantId)
            .IsUnique()
            .HasFilter($"\"{nameof(ConsentimientoLecturaDocumental.RevocadoEnUtc)}\" IS NULL")
            .HasDatabaseName("IX_ConsentimientosLectura_UnoSinRevocarPorTenant");

        // Filtro global de tenant centralizado en CaeManagerDbContext.OnModelCreating. Sin soft delete: se revoca.
    }
}
