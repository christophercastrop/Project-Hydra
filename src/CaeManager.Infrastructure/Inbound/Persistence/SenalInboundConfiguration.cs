using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Senales;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public class SenalInboundConfiguration : IEntityTypeConfiguration<SenalInbound>
{
    public void Configure(EntityTypeBuilder<SenalInbound> builder)
    {
        // Respaldo en la base de SenalInbound. RLS, privilegios (el runtime no inserta ni borra), el disparador y la función
        // app_inbound_senalar viven en la migración AnadeSenalesInbound. RecuperaSenalesInbound añade
        // app_inbound_recuperar_senal. AnadeLecturaPerfilesDelContratoInbound añade el tipo PerfilTrabajadorCambiado (IN-43b).
        builder.ToTable("SenalesInbound", t =>
        {
            t.HasCheckConstraint(
                "CK_SenalesInbound_Tipo",
                $"\"{nameof(SenalInbound.Tipo)}\" IN ('{nameof(TipoSenalInbound.DocumentoSubido)}', " +
                $"'{nameof(TipoSenalInbound.PerfilTrabajadorCambiado)}')");
            t.HasCheckConstraint(
                "CK_SenalesInbound_OrigenEnOtroTenant",
                $"\"{nameof(SenalInbound.TenantOrigenId)}\" <> \"{nameof(SenalInbound.TenantId)}\"");
            t.HasCheckConstraint(
                "CK_SenalesInbound_ProcesadaNoAnterior",
                $"\"{nameof(SenalInbound.ProcesadaEnUtc)}\" IS NULL " +
                $"OR \"{nameof(SenalInbound.ProcesadaEnUtc)}\" >= \"{nameof(SenalInbound.CreadaEnUtc)}\"");
        });
        builder.HasKey(s => s.Id);

        builder.Property(s => s.Tipo).HasConversion<string>().HasMaxLength(30).IsRequired();

        // app_inbound_senalar y app_inbound_recuperar_senal comparten el límite de una señal sin procesar por
        // contrato, tipo y objeto (ON CONFLICT DO NOTHING). La recuperación también respeta una señal ya procesada.
        builder.HasIndex(s => new { s.TenantId, s.ContratoAccesoId, s.Tipo, s.ObjetoId })
            .IsUnique()
            .HasFilter($"\"{nameof(SenalInbound.ProcesadaEnUtc)}\" IS NULL")
            .HasDatabaseName("IX_SenalesInbound_UnaSinProcesar");

        // La lectura del procesador (B-12b): las de su Tenant sin procesar, por orden de llegada.
        builder.HasIndex(s => new { s.TenantId, s.CreadaEnUtc })
            .HasFilter($"\"{nameof(SenalInbound.ProcesadaEnUtc)}\" IS NULL")
            .HasDatabaseName("IX_SenalesInbound_SinProcesar");

        // Compuesta con TenantId: el contrato es siempre del Tenant TCE que recibe la señal. TenantOrigenId y ObjetoId son
        // del Tenant TEC y no admiten FK.
        builder.HasOne<ContratoAcceso>().WithMany()
            .HasForeignKey(s => new { s.TenantId, s.ContratoAccesoId })
            .HasPrincipalKey(c => new { c.TenantId, c.Id })
            .OnDelete(DeleteBehavior.Restrict);

        // Filtro global de tenant centralizado en CaeManagerDbContext.OnModelCreating. Sin soft delete: se procesa.
    }
}
