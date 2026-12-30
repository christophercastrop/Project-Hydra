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
            t.HasCheckConstraint("CK_VeredictosInbound_Revision",
                """("CriteriosIncumplidos" IS NULL AND "IdentidadConfirmada" IS NULL) OR ("CriteriosIncumplidos" IS NOT NULL AND "IdentidadConfirmada" IS NOT NULL AND "CriteriosIncumplidos" BETWEEN 0 AND 255 AND ("Via" <> 'Lote' OR "CriteriosIncumplidos" = 0) AND "IdentidadConfirmada" = ("Tipo" = 'Validado' AND ("CriteriosIncumplidos" & 1) <> 0))""");
            t.HasCheckConstraint("CK_VeredictosInbound_Tipo", "\"Tipo\" IN ('Validado', 'Rechazado')");
            t.HasCheckConstraint("CK_VeredictosInbound_Via", "\"Via\" IN ('Manual', 'Lote')");
            t.HasCheckConstraint("CK_VeredictosInbound_OrigenEnOtroTenant", "\"TenantOrigenId\" <> \"TenantId\"");
            t.HasCheckConstraint("CK_VeredictosInbound_HuellaOriginal", "\"HuellaOriginalSha256\" IS NULL OR \"HuellaOriginalSha256\" ~ '^[0-9a-f]{64}$'");
            t.HasCheckConstraint("CK_VeredictosInbound_SelloAutor", "\"SelloAutorSha256\" IS NULL OR \"SelloAutorSha256\" ~ '^[0-9a-f]{64}$'");
            t.HasCheckConstraint("CK_VeredictosInbound_Estado", "\"Estado\" IN ('EnVentana', 'Deshecho', 'Materializado', 'Descartado')");
            // Con IS NOT NULL explícito: una causa NULL dejaría el IN en UNKNOWN, que un CHECK acepta. El motivo exige algún carácter
            // que no sea espacio en blanco (también tabuladores, saltos y los espacios Unicode que string.IsNullOrWhiteSpace
            // descarta y que [:space:] no cubre con todos los ctype), no solo un btrim de espacios.
            // El dominio impide Incompleto en lote. Este CHECK admite la causa sin comprobar la vía.
            t.HasCheckConstraint(
                "CK_VeredictosInbound_Rechazo",
                "(\"Tipo\" = 'Validado' AND \"CausaRechazo\" IS NULL AND \"MotivoRechazo\" IS NULL) " +
                "OR (\"Tipo\" = 'Rechazado' AND \"CausaRechazo\" IS NOT NULL AND \"CausaRechazo\" IN ('Ilegible', 'DocumentoEquivocado', 'DatosErroneos', " +
                "'CaducadoAlPresentar', 'FaltaFirmaOSello', 'FormatoNoAdmitido', 'Otro', 'Incompleto') " +
                "AND \"MotivoRechazo\" IS NOT NULL AND \"MotivoRechazo\" ~ '[^[:space:]\\u0085\\u00a0\\u1680\\u2000-\\u200a\\u2028\\u2029\\u202f\\u205f\\u3000]')");
            t.HasCheckConstraint(
                "CK_VeredictosInbound_VencimientoNoAnteriorAEmision",
                "\"FechaVencimientoVista\" IS NULL OR \"FechaVencimientoVista\" >= \"FechaEmisionVista\"");
            t.HasCheckConstraint("CK_VeredictosInbound_Ventana", "\"EfectivoDesdeUtc\" = \"RegistradoEnUtc\" + interval '10 seconds'");
            t.HasCheckConstraint(
                "CK_VeredictosInbound_EstadoCoherente",
                "(\"Estado\" = 'EnVentana' AND \"DeshechoEnUtc\" IS NULL AND \"MaterializadoEnUtc\" IS NULL AND \"EvidenciaId\" IS NULL " +
                "AND \"DescartadoEnUtc\" IS NULL) " +
                "OR (\"Estado\" = 'Deshecho' AND \"DeshechoEnUtc\" IS NOT NULL AND \"DeshechoEnUtc\" >= \"RegistradoEnUtc\" AND \"DeshechoEnUtc\" <= \"EfectivoDesdeUtc\" " +
                "AND \"MaterializadoEnUtc\" IS NULL AND \"EvidenciaId\" IS NULL AND \"DescartadoEnUtc\" IS NULL) " +
                "OR (\"Estado\" = 'Materializado' AND \"MaterializadoEnUtc\" IS NOT NULL AND \"MaterializadoEnUtc\" > \"EfectivoDesdeUtc\" " +
                "AND \"EvidenciaId\" IS NOT NULL AND \"DeshechoEnUtc\" IS NULL AND \"DescartadoEnUtc\" IS NULL) " +
                "OR (\"Estado\" = 'Descartado' AND \"DescartadoEnUtc\" IS NOT NULL AND \"DescartadoEnUtc\" > \"EfectivoDesdeUtc\" " +
                "AND \"DeshechoEnUtc\" IS NULL AND \"MaterializadoEnUtc\" IS NULL AND \"EvidenciaId\" IS NULL)");
        });
        builder.Property(e => e.CriteriosIncumplidos).HasConversion<int>();
        builder.Property(e => e.IdentidadConfirmada);
        builder.Property(v => v.GeneracionIdentidadVista).HasDefaultValue(0L);
        builder.HasKey(v => v.Id);

        builder.Property(v => v.Tipo).HasConversion<string>().HasMaxLength(20).IsRequired();
        builder.Property(v => v.Via).HasConversion<string>().HasMaxLength(20).IsRequired();
        builder.Property(v => v.Estado).HasConversion<string>().HasMaxLength(20).IsRequired();
        builder.Property(v => v.CausaRechazo).HasConversion<string>().HasMaxLength(30);
        builder.Property(v => v.MotivoRechazo).HasMaxLength(VeredictoInbound.LongitudMaximaMotivoRechazo);
        builder.Property(v => v.HuellaOriginalSha256).HasMaxLength(EvidenciaInbound.LongitudHuellaSha256).IsFixedLength();
        builder.Property(v => v.SelloAutorSha256).HasMaxLength(EvidenciaInbound.LongitudHuellaSha256).IsFixedLength();
        // Quien descarta porque el original falta desde hace tiempo comprobó esta marca: si otro contexto la borró o la
        // cambió entre tanto, su UPDATE no toca la fila.
        builder.Property(v => v.OriginalFaltaDesdeUtc).IsConcurrencyToken();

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

        // La evidencia de la materialización es la del mismo par (contrato, Documento original): la FK lleva el par, y con
        // MATCH SIMPLE un EvidenciaId nulo (en ventana o deshecho) no se comprueba.
        builder.HasOne<EvidenciaInbound>().WithMany()
            .HasForeignKey(v => new { v.TenantId, v.ContratoAccesoId, v.DocumentoOrigenId, v.EvidenciaId })
            .HasPrincipalKey(e => new { e.TenantId, e.ContratoAccesoId, e.DocumentoOrigenId, e.Id })
            .HasConstraintName("FK_VeredictosInbound_EvidenciasInbound_DelMismoPar")
            .OnDelete(DeleteBehavior.Restrict);

        // Sin índice único por evidencia: EvidenciasInbound ya admite una sola evidencia por par, y revalidarla (B-23) es otro
        // veredicto del mismo par que se materializa sobre la misma evidencia.

        // Filtro global de Tenant centralizado en CaeManagerDbContext.OnModelCreating.
    }
}
