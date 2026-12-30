using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public class EvidenciaInboundConfiguration : IEntityTypeConfiguration<EvidenciaInbound>
{
    public void Configure(EntityTypeBuilder<EvidenciaInbound> builder)
    {
        builder.ToTable("EvidenciasInbound", t =>
        {
            t.HasCheckConstraint("CK_EvidenciasInbound_Revision",
                """("CriteriosIncumplidos" IS NULL AND "IdentidadConfirmada" IS NULL) OR ("CriteriosIncumplidos" IS NOT NULL AND "IdentidadConfirmada" IS NOT NULL AND "CriteriosIncumplidos" BETWEEN 0 AND 255 AND (NOT "IdentidadConfirmada" OR ("CriteriosIncumplidos" & 1) <> 0))""");
            // Una evidencia de aptitud lleva siempre la conclusión, y archivo y huella juntos o ninguno de los dos: las
            // anteriores al 2026-12-19, y las que escriba la versión anterior durante un relevo, no tienen copia. La copia de
            // las nuevas la exige EvidenciaInbound.Registrar. Solo un certificado devuelto (rechazado) va sin conclusión, y
            // entonces lleva causa y motivo, y no archivo. Cualquier otra lleva archivo y huella y ninguna conclusión.
            t.HasCheckConstraint(
                "CK_EvidenciasInbound_ArchivoSegunConclusion",
                "(\"SoloConclusionAptitud\" AND (\"ArchivoUrl\" IS NULL) = (\"HuellaSha256\" IS NULL) " +
                "AND (\"ConclusionAptitud\" IS NOT NULL OR (\"Estado\" = 'Rechazada' AND \"ArchivoUrl\" IS NULL " +
                "AND \"CausaRechazo\" IS NOT NULL AND \"MotivoRechazo\" IS NOT NULL))) " +
                "OR (NOT \"SoloConclusionAptitud\" AND \"ArchivoUrl\" IS NOT NULL AND \"HuellaSha256\" IS NOT NULL AND \"ConclusionAptitud\" IS NULL)");
            // La evidencia médica es de un Trabajador con su documento de identidad, y su conclusión, si la tiene, es una de las
            // tres del certificado de aptitud: con nulo este IN no rechaza, y cuándo puede faltar lo dice el de arriba. Repite EvidenciaInbound.Registrar y el enum ConclusionAptitud.
            t.HasCheckConstraint(
                "CK_EvidenciasInbound_SujetoYConclusionDeLaMedica",
                "NOT \"SoloConclusionAptitud\" OR (\"TrabajadorOrigenId\" IS NOT NULL AND \"SujetoDocumentoIdentidad\" IS NOT NULL " +
                "AND \"ConclusionAptitud\" IN ('Apto', 'AptoConRestricciones', 'NoApto'))");
            t.HasCheckConstraint(
                "CK_EvidenciasInbound_VencimientoNoAnteriorAEmision",
                "\"FechaVencimiento\" IS NULL OR \"FechaVencimiento\" >= \"FechaEmision\"");
            t.HasCheckConstraint(
                "CK_EvidenciasInbound_OrigenEnOtroTenant",
                "\"TenantOrigenId\" <> \"TenantId\"");
            // Solo una conclusión transcrita corrige a otra, y nunca a sí misma. Qué evidencia puede corregirse lo comprueba el
            // disparador TR_EvidenciasInbound_Correccion.
            t.HasCheckConstraint(
                "CK_EvidenciasInbound_CorreccionDeOtraConclusion",
                "\"CorrigeEvidenciaId\" IS NULL OR (\"SoloConclusionAptitud\" AND \"ConclusionAptitud\" IS NOT NULL " +
                "AND \"CorrigeEvidenciaId\" <> \"Id\")");
        });
        builder.Property(e => e.CriteriosIncumplidos).HasConversion<int>();
        builder.Property(e => e.IdentidadConfirmada);
        builder.HasKey(e => e.Id);

        builder.Property(e => e.SujetoNombre).IsRequired().HasMaxLength(EvidenciaInbound.LongitudMaximaSujetoNombre);
        builder.Property(e => e.SujetoDocumentoIdentidad).HasMaxLength(EvidenciaInbound.LongitudMaximaDocumentoIdentidad);
        builder.Property(e => e.ArchivoUrl).HasMaxLength(EvidenciaInbound.LongitudMaximaArchivoUrl);
        builder.Property(e => e.HuellaSha256).HasMaxLength(EvidenciaInbound.LongitudHuellaSha256).IsFixedLength();
        builder.Property(e => e.MotivoRechazo).HasMaxLength(EvidenciaInbound.LongitudMaximaMotivoRechazo);
        builder.Property(e => e.ConclusionAptitud).HasConversion<string>().HasMaxLength(30);
        // Los enums de Inbound conservan los nombres históricos de los valores almacenados como texto.
        builder.Property(e => e.Estado).HasConversion<string>().HasMaxLength(30).IsRequired();
        builder.Property(e => e.CausaRechazo).HasConversion<string>().HasMaxLength(30);

        // Un registro ordinario; solo para recuperar uno sin fecha, una revalidación por corte; y una corrección por cada
        // evidencia corregida. Los nulos cuentan como iguales: dos registros ordinarios del mismo original siguen chocando.
        // La versión anterior omite esta columna durante el relevo.
        builder.Property(e => e.EsRevalidacionPorCorte).HasDefaultValue(false);
        // El disparador copia el enlace fijado al sustituir el original, para el contrato y el tipo adjudicado.
        builder.Property(e => e.EvidenciaAnteriorId).ValueGeneratedOnAddOrUpdate();
        // Nombre explícito: el que genera EF tiene 64 caracteres y PostgreSQL trunca los identificadores a 63.
        builder.HasIndex(e => new { e.TenantId, e.ContratoAccesoId, e.DocumentoOrigenId, e.EsRevalidacionPorCorte, e.CorrigeEvidenciaId })
            .IsUnique().AreNullsDistinct(false)
            .HasDatabaseName("IX_EvidenciasInbound_TenantId_Contrato_DocumentoOrigen");
        builder.HasIndex(e => new { e.TenantId, e.DocumentoOrigenId });
        // El bloqueo de edición parte del Tenant propietario del original, no del que conserva la copia.
        builder.HasIndex(e => new { e.TenantOrigenId, e.DocumentoOrigenId });

        builder.HasOne<ContratoAcceso>().WithMany()
            .HasForeignKey(e => new { e.TenantId, e.ContratoAccesoId })
            .HasPrincipalKey(c => new { c.TenantId, c.Id })
            .OnDelete(DeleteBehavior.Restrict);

        // Cada evidencia la corrige una sola, así que las cadenas de correcciones no se bifurcan.
        builder.HasIndex(e => new { e.TenantId, e.CorrigeEvidenciaId }).IsUnique()
            .HasDatabaseName("UX_EvidenciasInbound_CorrigeEvidencia");
        builder.HasOne<EvidenciaInbound>().WithMany()
            .HasForeignKey(e => new { e.TenantId, e.CorrigeEvidenciaId })
            .HasPrincipalKey(e => new { e.TenantId, e.Id })
            .HasConstraintName("FK_EvidenciasInbound_CorrigeEvidencia")
            .OnDelete(DeleteBehavior.Restrict);

        // El tipo es del catálogo del Tenant del Cliente empresarial, elegido por el validador: FK compuesta con
        // TenantId, como Documento hacia TipoDocumento. La correspondencia con el tipo del original es manual en M1.
        builder.HasOne<TipoDocumento>().WithMany()
            .HasForeignKey(e => new { e.TenantId, e.TipoDocumentoId })
            .HasPrincipalKey(t => new { t.TenantId, t.Id })
            .OnDelete(DeleteBehavior.Restrict);

        // Filtro global (soft delete + tenant) centralizado en CaeManagerDbContext.OnModelCreating.
    }
}
