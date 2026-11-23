using CaeManager.Domain.Centros;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Domain.Inbound.ContratosAcceso;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public class RegistroAccesoConfiguration : IEntityTypeConfiguration<RegistroAcceso>
{
    public void Configure(EntityTypeBuilder<RegistroAcceso> builder)
    {
        builder.ToTable("RegistrosAcceso", t =>
        {
            // Como CK_CredencialesAcceso_OrigenEnOtroTenant: el Trabajador es de otro Tenant.
            t.HasCheckConstraint("CK_RegistrosAcceso_OrigenEnOtroTenant", "\"TenantOrigenId\" <> \"TenantId\"");
            // Repiten los enum TipoRegistroAcceso, MedioRegistroAcceso y VeredictoRegistroAcceso para una escritura que se salte el dominio.
            t.HasCheckConstraint("CK_RegistrosAcceso_TipoValido", "\"Tipo\" IN ('Entrada', 'Salida', 'SalidaAutomatica')");
            t.HasCheckConstraint("CK_RegistrosAcceso_MedioValido", "\"Medio\" IN ('PorteriaWeb', 'SinConexion', 'LectorTercero', 'Manual')");
            t.HasCheckConstraint(
                "CK_RegistrosAcceso_VeredictoValido", "\"VeredictoAlRegistrar\" IN ('Autorizado', 'AutorizadoEnTolerancia', 'NoAutorizado')");
            // Exactamente uno de los dos registra. La salida automática (AF-10), que no tiene ninguno, queda fuera hasta que
            // AF-10 fije su Medio y su actor y cambie esta restricción en su migración.
            t.HasCheckConstraint(
                "CK_RegistrosAcceso_QuienRegistraUnoSolo", "num_nonnulls(\"RegistradoPorUsuarioId\", \"PuntoDeAccesoId\") = 1");
            t.HasCheckConstraint(
                "CK_RegistrosAcceso_SinConexionConFechaDeDatos", "\"Medio\" <> 'SinConexion' OR \"FechaDatosInstantaneaUtc\" IS NOT NULL");
        });
        builder.HasKey(r => r.Id);

        builder.Property(r => r.SujetoNombre).IsRequired().HasMaxLength(RegistroAcceso.LongitudMaximaSujetoNombre);
        builder.Property(r => r.Tipo).HasConversion<string>().HasMaxLength(20).IsRequired();
        builder.Property(r => r.Medio).HasConversion<string>().HasMaxLength(20).IsRequired();
        builder.Property(r => r.VeredictoAlRegistrar).HasConversion<string>().HasMaxLength(30).IsRequired();

        // La bitácora se lee por Centro y rango de horas (AF-08, AF-10).
        builder.HasIndex(r => new { r.TenantId, r.CentroId, r.OcurridoEnUtc })
            .HasDatabaseName("IX_RegistrosAcceso_TenantId_CentroId_OcurridoEnUtc");
        // La barrera real contra un evento repetido (reintento de la portería o lote sin conexión reenviado): el comando de
        // AF-06b captura el 23505 y devuelve la fila ya escrita.
        builder.HasIndex(r => new { r.TenantId, r.ClaveIdempotencia }).IsUnique()
            .HasDatabaseName("IX_RegistrosAcceso_TenantId_ClaveIdempotencia");

        // Compuestas con TenantId: un Centro, contrato, Empresa o credencial de otro Tenant es irrepresentable en la base.
        builder.HasOne<Centro>().WithMany()
            .HasForeignKey(r => new { r.TenantId, r.CentroId })
            .HasPrincipalKey(c => new { c.TenantId, c.Id })
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<ContratoAcceso>().WithMany()
            .HasForeignKey(r => new { r.TenantId, r.ContratoAccesoId })
            .HasPrincipalKey(c => new { c.TenantId, c.Id })
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Empresa>().WithMany()
            .HasForeignKey(r => new { r.TenantId, r.EmpresaContratistaId })
            .HasPrincipalKey(e => new { e.TenantId, e.Id })
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<CredencialAcceso>().WithMany()
            .HasForeignKey(r => new { r.TenantId, r.CredencialId })
            .HasPrincipalKey(c => new { c.TenantId, c.Id })
            .OnDelete(DeleteBehavior.Restrict);

        // Sin FK: TenantOrigenId y TrabajadorOrigenId son ids de procedencia del otro Tenant, RegistradoPorUsuarioId vive en
        // Identity (como en UsuarioControlAccesoCentro) y PuntoDeAccesoId espera a AF-13a (shortcut en la entidad).
        // Filtro global de tenant centralizado en CaeManagerDbContext.OnModelCreating.
    }
}
