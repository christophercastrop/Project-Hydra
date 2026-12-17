using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Domain.Inbound.ContratosAcceso;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public sealed class SolicitudExcepcionAccesoConfiguration : IEntityTypeConfiguration<SolicitudExcepcionAcceso>
{
    public void Configure(EntityTypeBuilder<SolicitudExcepcionAcceso> builder)
    {
        builder.ToTable("SolicitudesExcepcionAcceso", t => t.HasCheckConstraint("CK_ExcepcionAcceso_Datos", """
            "TenantOrigenId" <> "TenantId" AND "AsignacionId" <> '00000000-0000-0000-0000-000000000000'::uuid
            AND isfinite("SolicitadaEnUtc") AND isfinite("HastaUtc")
            AND "SolicitadaEnUtc" <= "DesdeUtc" AND "DesdeUtc" < "HastaUtc"
            AND "Motivo" ~ '[^[:space:]]' AND "Motivo" !~ '[[:cntrl:]]'
            AND ("Autorizada" IS NULL) = ("DecididaPorUsuarioId" IS NULL)
            AND ("Autorizada" IS NULL) = ("DecididaEnUtc" IS NULL)
            AND ("Autorizada" IS NULL) = ("MotivoDecision" IS NULL)
            AND ("DecididaEnUtc" IS NULL OR ("DecididaEnUtc" >= "SolicitadaEnUtc" AND "DecididaEnUtc" < "HastaUtc"
                AND "MotivoDecision" ~ '[^[:space:]]' AND "MotivoDecision" !~ '[[:cntrl:]]'))
            AND ("RetiradaEnUtc" IS NULL) = ("RetiradaPorUsuarioId" IS NULL)
            AND ("RetiradaEnUtc" IS NULL) = ("MotivoRetirada" IS NULL)
            AND ("RetiradaEnUtc" IS NULL OR ("Autorizada" IS NOT FALSE AND "RetiradaEnUtc" < "HastaUtc"
                AND "RetiradaEnUtc" >= coalesce("DecididaEnUtc", "SolicitadaEnUtc")
                AND "MotivoRetirada" ~ '[^[:space:]]' AND "MotivoRetirada" !~ '[[:cntrl:]]'))
            """.ReplaceLineEndings("\n")));
        builder.HasKey(s => s.Id);
        builder.Property(s => s.Motivo).HasMaxLength(SolicitudExcepcionAcceso.LongitudMotivo);
        builder.Property(s => s.MotivoDecision).HasMaxLength(SolicitudExcepcionAcceso.LongitudMotivo);
        builder.Property(s => s.MotivoRetirada).HasMaxLength(SolicitudExcepcionAcceso.LongitudMotivo);
        builder.Property(s => s.DecididaEnUtc).IsConcurrencyToken();
        builder.Property(s => s.RetiradaEnUtc).IsConcurrencyToken();
        builder.HasOne<ParticipacionContratoAcceso>().WithMany()
            .HasForeignKey(s => new { s.TenantId, s.ContratoAccesoId, s.ParticipacionId })
            .HasPrincipalKey(p => new { p.TenantId, p.ContratoAccesoId, p.Id }).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(s => new { s.TenantId, s.CentroId, s.HastaUtc });
        builder.HasIndex(s => new { s.TenantId, s.ContratoAccesoId, s.AsignacionId, s.DesdeUtc, s.HastaUtc })
            .IsUnique().HasFilter("\"RetiradaEnUtc\" IS NULL AND \"Autorizada\" IS NOT FALSE")
            .HasDatabaseName("UX_ExcepcionAcceso_Franja");
    }
}
