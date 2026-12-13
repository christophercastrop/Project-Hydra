using CaeManager.Domain.Inbound.ContratosAcceso;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CaeManager.Infrastructure.Inbound.Persistence;

/// <summary>
/// Traza y contador del cotejo de CIF (B-07). Las funciones de cotejo y vínculo insertan las filas y la purga
/// diaria borra las vencidas. La migración de creación fija la RLS <c>aislamiento_tenant</c> y solo concede
/// SELECT al runtime.
/// </summary>
public class ConsultaCifInboundConfiguration : IEntityTypeConfiguration<ConsultaCifInbound>
{
    public void Configure(EntityTypeBuilder<ConsultaCifInbound> builder)
    {
        builder.ToTable("ConsultasCifInbound", t =>
        {
            t.HasCheckConstraint("CK_ConsultasCifInbound_PapelValido", "\"Papel\" IN ('Consultante', 'Consultado')");
            // La fila del Tenant TCE es suya y lleva su Usuario; la del Tenant TEC nunca lleva Usuario (ninguna persona del
            // Tenant TCE se identifica ante el Tenant TEC) y solo existe si hubo coincidencia.
            t.HasCheckConstraint(
                "CK_ConsultasCifInbound_FormaPorPapel",
                "(\"Papel\" = 'Consultante' AND \"TenantConsultanteId\" = \"TenantId\" AND \"UsuarioConsultanteId\" IS NOT NULL)"
                + " OR (\"Papel\" = 'Consultado' AND \"TenantConsultanteId\" <> \"TenantId\" AND \"UsuarioConsultanteId\" IS NULL AND \"Encontrado\")");
            // Lista explícita y no rangos, que en una expresión regular dependen de la intercalación de la base.
            t.HasCheckConstraint(
                "CK_ConsultasCifInbound_CifNormalizado", "\"Cif\" ~ '^[0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ]{1,20}$'");
        });
        builder.HasKey(c => c.Id);

        builder.Property(c => c.Cif).IsRequired().HasMaxLength(ConsultaCifInbound.LongitudMaximaCif);
        builder.Property(c => c.Papel).HasConversion<string>().HasMaxLength(20).IsRequired();

        // El límite de frecuencia cuenta las filas Consultante en una ventana: por Usuario, sumadas entre todos los Tenants
        // TCE que opera (sin TenantId, decisión de Chris del 2026-12-02), y por Tenant TCE.
        builder.HasIndex(c => new { c.Papel, c.UsuarioConsultanteId, c.OcurridoEnUtc })
            .HasDatabaseName("IX_ConsultasCifInbound_Papel_UsuarioConsultanteId_OcurridoEnUtc");
        builder.HasIndex(c => new { c.TenantId, c.Papel, c.OcurridoEnUtc })
            .HasDatabaseName("IX_ConsultasCifInbound_TenantId_Papel_OcurridoEnUtc");

        // Sin FK: TenantConsultanteId es un Tenant ajeno en la fila del Tenant TEC y UsuarioConsultanteId vive en Identity.
        // Filtro global de tenant centralizado en CaeManagerDbContext.OnModelCreating.
    }
}
