using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.Requisitos;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public sealed class RevalidacionRequisitoInboundConfiguration : IEntityTypeConfiguration<RevalidacionRequisitoInbound>
{
    public void Configure(EntityTypeBuilder<RevalidacionRequisitoInbound> builder)
    {
        builder.ToTable("RevalidacionesRequisitoInbound", t =>
        {
            t.HasCheckConstraint("CK_Revalidacion_Original", """
                "TenantOrigenId" <> "TenantId" AND "HuellaSha256" ~ '^[0-9a-f]{64}$'
                AND ("FechaVencimiento" IS NULL OR "FechaVencimiento" >= "FechaEmision")
                AND "RevisionId" <> '00000000-0000-0000-0000-000000000000'::uuid
                AND "VersionEvidencia" <> '00000000-0000-0000-0000-000000000000'::uuid
                """.ReplaceLineEndings("\n"));
        });
        builder.HasKey(s => s.Id);
        builder.Property(s => s.HuellaSha256).HasMaxLength(EvidenciaInbound.LongitudHuellaSha256);
        builder.HasOne<ParticipacionContratoAcceso>().WithMany()
            .HasForeignKey(s => new { s.TenantId, s.ContratoAccesoId, s.ParticipacionId })
            .HasPrincipalKey(p => new { p.TenantId, p.ContratoAccesoId, p.Id }).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<RequisitoPlantilla>().WithMany()
            .HasForeignKey(s => new { s.TenantId, s.RequisitoId })
            .HasPrincipalKey(r => new { r.TenantId, r.Id }).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<EvidenciaInbound>().WithMany()
            .HasForeignKey(s => new { s.TenantId, s.ContratoAccesoId, s.DocumentoOrigenId, s.EvidenciaId })
            .HasPrincipalKey(e => new { e.TenantId, e.ContratoAccesoId, e.DocumentoOrigenId, e.Id }).OnDelete(DeleteBehavior.Restrict);
        // X-2 comprueba primero si hay revisiones de este Tenant TEC en algún Tenant TCE.
        builder.HasIndex(s => s.TenantOrigenId).HasDatabaseName("IX_Revalidacion_TenantOrigen");
        builder.HasIndex(s => new { s.TenantId, s.RequisitoId, s.RevisionId, s.ParticipacionId, s.EvidenciaId })
            .IsUnique().HasDatabaseName("IX_Revalidacion_Cobertura");
        builder.HasMany(s => s.Decisiones).WithOne()
            .HasForeignKey(d => new { d.TenantId, d.RevalidacionId })
            .HasPrincipalKey(s => new { s.TenantId, s.Id }).OnDelete(DeleteBehavior.Restrict);
        builder.Navigation(s => s.Decisiones).UsePropertyAccessMode(PropertyAccessMode.Field);
    }
}

public sealed class DecisionRevalidacionInboundConfiguration : IEntityTypeConfiguration<DecisionRevalidacionInbound>
{
    public void Configure(EntityTypeBuilder<DecisionRevalidacionInbound> builder)
    {
        builder.ToTable("DecisionesRevalidacionInbound", t =>
        {
            t.HasCheckConstraint("CK_DecisionRevalidacion_Nivel", "\"HuellaNivelSha256\" ~ '^[0-9a-f]{64}$'");
            t.HasCheckConstraint("CK_DecisionRevalidacion_Rechazo", """
                ("Tipo" = 'Validado' AND "CausaRechazo" IS NULL AND "MotivoRechazo" IS NULL)
                OR ("Tipo" = 'Rechazado' AND "CausaRechazo" IS NOT NULL AND "CausaRechazo" IN
                    ('Ilegible','DocumentoEquivocado','DatosErroneos','CaducadoAlPresentar','FaltaFirmaOSello','FormatoNoAdmitido','Otro','Incompleto')
                    AND "MotivoRechazo" IS NOT NULL AND "MotivoRechazo" ~ '[^[:space:]\u0085\u00a0\u1680\u2000-\u200a\u2028\u2029\u202f\u205f\u3000]')
                """.ReplaceLineEndings("\n"));
            t.HasCheckConstraint("CK_DecisionRevalidacion_Ventana", """
                "EfectivoDesdeUtc" = "RegistradoEnUtc" + interval '10 seconds' AND (
                    ("Estado" = 'EnVentana' AND "CerradaEnUtc" IS NULL AND "CerradaPorUsuarioId" IS NULL)
                    OR ("CerradaEnUtc" IS NOT NULL AND "CerradaPorUsuarioId" IS NOT NULL AND (
                        ("Estado" = 'Deshecho' AND "CerradaPorUsuarioId" = "RegistradoPorUsuarioId"
                            AND "CerradaEnUtc" BETWEEN "RegistradoEnUtc" AND "EfectivoDesdeUtc")
                        OR ("Estado" IN ('Materializado', 'Descartado') AND "CerradaEnUtc" > "EfectivoDesdeUtc"))))
                """.ReplaceLineEndings("\n"));
        });
        builder.HasKey(d => d.Id);
        // El disparador abre la ventana con el reloj de PostgreSQL después de esperar los bloqueos.
        builder.Property(d => d.RegistradoEnUtc).ValueGeneratedOnAdd().Metadata
            .SetBeforeSaveBehavior(Microsoft.EntityFrameworkCore.Metadata.PropertySaveBehavior.Ignore);
        builder.Property(d => d.EfectivoDesdeUtc).ValueGeneratedOnAdd().Metadata
            .SetBeforeSaveBehavior(Microsoft.EntityFrameworkCore.Metadata.PropertySaveBehavior.Ignore);
        builder.Property(d => d.Tipo).HasConversion<string>().HasMaxLength(20);
        builder.Property(d => d.HuellaNivelSha256).HasMaxLength(EvidenciaInbound.LongitudHuellaSha256).IsRequired();
        builder.Property(d => d.Estado).HasConversion<string>().HasMaxLength(20).IsConcurrencyToken();
        builder.Property(d => d.CausaRechazo).HasConversion<string>().HasMaxLength(40);
        builder.Property(d => d.MotivoRechazo).HasMaxLength(VeredictoInbound.LongitudMaximaMotivoRechazo);
        builder.HasIndex(d => new { d.TenantId, d.RevalidacionId }).IsUnique()
            .HasFilter("\"Estado\" IN ('EnVentana', 'Materializado')").HasDatabaseName("IX_DecisionRevalidacion_Unica");
        builder.HasIndex(d => new { d.TenantId, d.EfectivoDesdeUtc })
            .HasFilter("\"Estado\" = 'EnVentana'").HasDatabaseName("IX_DecisionRevalidacion_Pendiente");
    }
}
