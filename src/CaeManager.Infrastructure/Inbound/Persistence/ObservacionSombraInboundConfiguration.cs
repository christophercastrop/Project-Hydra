using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public sealed class ObservacionSombraInboundConfiguration : IEntityTypeConfiguration<ObservacionSombraInbound>
{
    public void Configure(EntityTypeBuilder<ObservacionSombraInbound> builder)
    {
        builder.ToTable("ObservacionesSombraInbound", t =>
        {
            t.HasCheckConstraint("CK_ObservacionesSombra_Original", """
                "TenantOrigenId" <> "TenantId" AND "TenantOrigenId" <> '00000000-0000-0000-0000-000000000000'
                AND "DocumentoOrigenId" <> '00000000-0000-0000-0000-000000000000'
                AND "HuellaOriginalSha256" COLLATE "C" ~ '^[0-9a-f]{64}$'
                """.ReplaceLineEndings("\n"));
            t.HasCheckConstraint("CK_ObservacionesSombra_Metodo", """
                "VersionReglas" COLLATE "C" ~ '^[!-~]+$'
                AND (("Modelo" IS NULL AND "VersionPrompt" IS NULL AND "Motivo" <> 'PropuestaModelo')
                    OR ("Modelo" IS NOT NULL AND "VersionPrompt" IS NOT NULL AND "Motivo" = 'PropuestaModelo'
                        AND "Modelo" COLLATE "C" ~ '^[!-~]+$' AND "VersionPrompt" COLLATE "C" ~ '^[!-~]+$'))
                """.ReplaceLineEndings("\n"));
            t.HasCheckConstraint("CK_ObservacionesSombra_Propuesta", """
                ("Motivo" = 'PropuestaModelo' AND "Propuesta" IN ('Abstenerse','Validar','Rechazar','Incompleto'))
                OR ("Motivo" = 'Coincidencia' AND "Propuesta" = 'Validar')
                OR ("Propuesta" = 'Abstenerse' AND "Motivo" IN
                    ('SinLectura','OtroOriginal','AnalisisPosterior','PerfilNoCompatible','FirmaInsuficiente',
                     'DatosSinConfirmar','FechaNoCoincidente','FueraDeVigencia','PeriodoNoCoincidente','CriteriosPendientes'))
                """.ReplaceLineEndings("\n"));
        });
        builder.HasKey(o => o.Id);
        builder.Property(o => o.HuellaOriginalSha256).HasMaxLength(EvidenciaInbound.LongitudHuellaSha256).IsRequired();
        builder.Property(o => o.VersionReglas).HasMaxLength(ObservacionSombraInbound.LongitudVersion).IsRequired();
        builder.Property(o => o.Modelo).HasMaxLength(ObservacionSombraInbound.LongitudVersion);
        builder.Property(o => o.VersionPrompt).HasMaxLength(ObservacionSombraInbound.LongitudVersion);
        builder.Property(o => o.Propuesta).HasConversion<string>().HasMaxLength(20).IsRequired();
        builder.Property(o => o.Motivo).HasConversion<string>().HasMaxLength(40).IsRequired();
        builder.Property(o => o.PropuestaEnUtc).HasDefaultValueSql("clock_timestamp()");

        // Una exposición posterior, una propuesta distinta u otro motivo no son reintentos idénticos.
        builder.HasIndex(o => new
        {
            o.TenantId,
            o.ContratoAccesoId,
            o.TenantOrigenId,
            o.DocumentoOrigenId,
            o.TipoDocumentoId,
            o.HuellaOriginalSha256,
            o.FechaEmision,
            o.FechaVencimiento,
            o.VersionReglas,
            o.Modelo,
            o.VersionPrompt,
            o.OcultaAlGestorCae,
            o.Propuesta,
            o.Motivo
        }).IsUnique().AreNullsDistinct(false).HasDatabaseName("UX_ObservacionesSombra_Variante");
        builder.HasIndex(o => new { o.TenantId, o.TipoDocumentoId, o.PropuestaEnUtc })
            .HasDatabaseName("IX_ObservacionesSombra_TipoFecha");

        builder.HasOne<ContratoAcceso>().WithMany()
            .HasForeignKey(o => new { o.TenantId, o.ContratoAccesoId })
            .HasPrincipalKey(c => new { c.TenantId, c.Id })
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<TipoDocumento>().WithMany()
            .HasForeignKey(o => new { o.TenantId, o.TipoDocumentoId })
            .HasPrincipalKey(t => new { t.TenantId, t.Id })
            .OnDelete(DeleteBehavior.Restrict);
    }
}
