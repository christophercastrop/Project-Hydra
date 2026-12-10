using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CaeManager.Infrastructure.Inbound.Persistence;

/// <summary>
/// Esquema del veredicto previo a la copia (B-22). Los CHECK repiten <see cref="VeredictoInbound"/> para una escritura que
/// se salte el dominio; las transiciones y la ventana con el reloj de la base las repite el disparador
/// <c>TR_VeredictosInbound_SoloAvanza</c> de la migración <c>AnadeVeredictosInbound</c>, que también fija RLS y privilegios.
/// </summary>
public class VeredictoInboundConfiguration : IEntityTypeConfiguration<VeredictoInbound>
{
    public void Configure(EntityTypeBuilder<VeredictoInbound> builder)
    {
        builder.ToTable("VeredictosInbound", t =>
        {
            t.HasCheckConstraint("CK_VeredictosInbound_Tipo", "\"Tipo\" IN ('Validado', 'Rechazado')");
            t.HasCheckConstraint("CK_VeredictosInbound_Via", "\"Via\" IN ('Manual', 'Lote', 'Sistema', 'Convalidado')");
            t.HasCheckConstraint("CK_VeredictosInbound_Estado", "\"Estado\" IN ('EnVentana', 'Deshecho', 'Materializado')");
            // Las causas de CausaRechazoEvidenciaInbound y «Incompleto», que «Marcar incompleto» registra como causa propia de un
            // rechazo (DECISION_LOG 2026-12-10, B-22); el valor del enum llega con la PR de Application.
            t.HasCheckConstraint(
                "CK_VeredictosInbound_Rechazo",
                "(\"Tipo\" = 'Validado' AND \"CausaRechazo\" IS NULL AND \"MotivoRechazo\" IS NULL) " +
                "OR (\"Tipo\" = 'Rechazado' AND \"CausaRechazo\" IN ('Ilegible', 'DocumentoEquivocado', 'DatosErroneos', " +
                "'CaducadoAlPresentar', 'FaltaFirmaOSello', 'FormatoNoAdmitido', 'Otro', 'Incompleto') " +
                "AND \"MotivoRechazo\" IS NOT NULL AND btrim(\"MotivoRechazo\") <> '')");
            t.HasCheckConstraint(
                "CK_VeredictosInbound_VencimientoNoAnteriorAEmision",
                "\"FechaVencimientoVista\" IS NULL OR \"FechaVencimientoVista\" >= \"FechaEmisionVista\"");
            t.HasCheckConstraint("CK_VeredictosInbound_Ventana", "\"EfectivoDesdeUtc\" = \"RegistradoEnUtc\" + interval '10 seconds'");
            t.HasCheckConstraint(
                "CK_VeredictosInbound_EstadoCoherente",
                "(\"Estado\" = 'EnVentana' AND \"DeshechoEnUtc\" IS NULL AND \"MaterializadoEnUtc\" IS NULL AND \"EvidenciaId\" IS NULL) " +
                "OR (\"Estado\" = 'Deshecho' AND \"DeshechoEnUtc\" IS NOT NULL AND \"DeshechoEnUtc\" < \"EfectivoDesdeUtc\" " +
                "AND \"MaterializadoEnUtc\" IS NULL AND \"EvidenciaId\" IS NULL) " +
                "OR (\"Estado\" = 'Materializado' AND \"MaterializadoEnUtc\" IS NOT NULL AND \"MaterializadoEnUtc\" >= \"EfectivoDesdeUtc\" " +
                "AND \"EvidenciaId\" IS NOT NULL AND \"DeshechoEnUtc\" IS NULL)");
        });
        builder.HasKey(v => v.Id);

        builder.Property(v => v.Tipo).HasConversion<string>().HasMaxLength(20).IsRequired();
        builder.Property(v => v.Via).HasConversion<string>().HasMaxLength(20).IsRequired();
        builder.Property(v => v.Estado).HasConversion<string>().HasMaxLength(20).IsRequired();
        builder.Property(v => v.CausaRechazo).HasConversion<string>().HasMaxLength(30);
        builder.Property(v => v.MotivoRechazo).HasMaxLength(VeredictoInbound.LongitudMaximaMotivoRechazo);

        // Un solo veredicto en ventana por Documento original y contrato: un segundo, mientras el primero se puede deshacer,
        // daría dos evidencias candidatas para el mismo par.
        builder.HasIndex(v => new { v.TenantId, v.ContratoAccesoId, v.DocumentoOrigenId })
            .IsUnique()
            .HasFilter("\"Estado\" = 'EnVentana'")
            .HasDatabaseName("IX_VeredictosInbound_UnoEnVentana");

        // Los que ya pueden materializarse, por orden de vencimiento.
        builder.HasIndex(v => new { v.TenantId, v.EfectivoDesdeUtc })
            .HasFilter("\"Estado\" = 'EnVentana'")
            .HasDatabaseName("IX_VeredictosInbound_EnVentanaPorVencimiento");

        builder.HasOne<ContratoAcceso>().WithMany()
            .HasForeignKey(v => new { v.TenantId, v.ContratoAccesoId })
            .HasPrincipalKey(c => new { c.TenantId, c.Id })
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne<TipoDocumento>().WithMany()
            .HasForeignKey(v => new { v.TenantId, v.TipoDocumentoId })
            .HasPrincipalKey(t => new { t.TenantId, t.Id })
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne<EvidenciaInbound>().WithMany()
            .HasForeignKey(v => new { v.TenantId, v.EvidenciaId })
            .HasPrincipalKey(e => new { e.TenantId, e.Id })
            .OnDelete(DeleteBehavior.Restrict);

        // Filtro global de Tenant centralizado en CaeManagerDbContext.OnModelCreating.
    }
}
