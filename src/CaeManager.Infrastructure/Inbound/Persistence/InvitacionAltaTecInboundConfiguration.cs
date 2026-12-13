using CaeManager.Domain.Inbound.ContratosAcceso;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public sealed class InvitacionAltaTecInboundConfiguration : IEntityTypeConfiguration<InvitacionAltaTecInbound>
{
    public void Configure(EntityTypeBuilder<InvitacionAltaTecInbound> builder)
    {
        builder.ToTable("InvitacionesAltaTecInbound", t => t.HasCheckConstraint(
            "CK_InvitacionesAltaTecInbound_Estado", """
            ("Estado" = 'Pendiente' AND "Intentos" = 0 AND "UltimoIntentoEnUtc" IS NULL AND "EnviadaEnUtc" IS NULL)
            OR ("Intentos" > 0 AND "UltimoIntentoEnUtc" IS NOT NULL AND "UltimoIntentoEnUtc" >= "SolicitadaEnUtc"
                AND (("Estado" IN ('ResultadoIncierto', 'Fallida') AND "EnviadaEnUtc" IS NULL)
                    OR ("Estado" = 'Enviada' AND "EnviadaEnUtc" IS NOT NULL AND "EnviadaEnUtc" >= "UltimoIntentoEnUtc")))
            """.ReplaceLineEndings("\n")));
        builder.HasKey(i => i.Id);
        builder.Property(i => i.Estado).HasConversion<string>();
        builder.HasOne<ContratoAcceso>().WithMany()
            .HasForeignKey(i => new { i.TenantId, i.ContratoAccesoId })
            .HasPrincipalKey(c => new { c.TenantId, c.Id })
            .OnDelete(DeleteBehavior.Cascade).HasConstraintName("FK_InvitacionesAltaTecInbound_Contrato");
        builder.HasIndex(i => new { i.TenantId, i.ContratoAccesoId })
            .IsUnique().HasDatabaseName("UX_InvitacionesAltaTecInbound_Contrato");
    }
}
