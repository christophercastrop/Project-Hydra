using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Requisitos;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CaeManager.Infrastructure.Inbound.Persistence;

/// <summary>
/// «No aplica» de un requisito en un contrato de acceso (B-16), del Tenant TCE. Además de estas FK compuestas, la migración
/// <c>AnadeEsquemaRequisitosOla1</c> añade en SQL la FK (<c>TenantId</c>, <c>RequisitoId</c>, <c>NivelOrigenRequisito</c>)
/// hacia el requisito con <c>ON UPDATE CASCADE</c>: EF no la modela porque haría de solo lectura el nivel del requisito, y es
/// la que mantiene la copia del nivel que lee el CHECK de N1. También en SQL va la FK hacia el documento de respaldo
/// (<c>AnadeContratoGeneralYLimites</c>): cuelga de una columna generada, nula cuando no hay respaldo.
/// </summary>
public class ExcepcionRequisitoConfiguration : IEntityTypeConfiguration<ExcepcionRequisito>
{
    public void Configure(EntityTypeBuilder<ExcepcionRequisito> builder)
    {
        var desde = nameof(ExcepcionRequisito.VigenteDesde);
        var hasta = nameof(ExcepcionRequisito.VigenteHasta);
        builder.ToTable("ExcepcionesRequisito", t =>
        {
            t.HasCheckConstraint(
                "CK_ExcepcionesRequisito_NuncaN1",
                $"\"{nameof(ExcepcionRequisito.NivelOrigenRequisito)}\" IN ('{nameof(NivelExigencia.N2)}', '{nameof(NivelExigencia.N3)}')");
            // El cargo y el documento de respaldo solo faltan juntos, en lo decidido al dar de alta el contrato.
            t.HasCheckConstraint(
                "CK_ExcepcionesRequisito_CargoConRespaldo",
                $"\"{nameof(ExcepcionRequisito.DocumentoRespaldoId)}\" <> '{Guid.Empty}' " +
                $"OR \"{nameof(ExcepcionRequisito.AutorizadoPorCargo)}\" = '{ExcepcionRequisito.CargoSinIndicar}'");
            t.HasCheckConstraint("CK_ExcepcionesRequisito_Vigencia", $"\"{hasta}\" IS NULL OR \"{hasta}\" >= \"{desde}\"");
            t.HasCheckConstraint(
                "CK_ExcepcionesRequisito_TextosObligatorios",
                $"btrim(\"{nameof(ExcepcionRequisito.Motivo)}\") <> '' AND btrim(\"{nameof(ExcepcionRequisito.AutorizadoPorNombre)}\") <> '' " +
                $"AND btrim(\"{nameof(ExcepcionRequisito.AutorizadoPorCargo)}\") <> ''");
        });
        builder.HasKey(e => e.Id);
        builder.Property(e => e.NivelOrigenRequisito).HasConversion<string>().HasMaxLength(10);
        builder.Property(e => e.Motivo).HasMaxLength(ExcepcionRequisito.LongitudMaximaMotivo).IsRequired();
        builder.Property(e => e.AutorizadoPorNombre).HasMaxLength(ExcepcionRequisito.LongitudMaximaAutorizador).IsRequired();
        // Por el campo: las dos columnas siguen sin admitir nulo, y la propiedad traduce los valores que dicen «sin respaldo».
        builder.Property(e => e.AutorizadoPorCargo).HasField("_autorizadoPorCargo").UsePropertyAccessMode(PropertyAccessMode.Field)
            .HasMaxLength(ExcepcionRequisito.LongitudMaximaAutorizador).IsRequired();
        builder.Property(e => e.DocumentoRespaldoId).HasField("_documentoRespaldoId").UsePropertyAccessMode(PropertyAccessMode.Field)
            .IsRequired();

        builder.HasIndex(e => new { e.TenantId, e.ContratoAccesoId, e.RequisitoId });
        builder.HasIndex(e => new { e.TenantId, e.RequisitoId });
        builder.HasIndex(e => new { e.TenantId, e.DocumentoRespaldoId });

        builder.HasOne<ContratoAcceso>().WithMany()
            .HasForeignKey(e => new { e.TenantId, e.ContratoAccesoId })
            .HasPrincipalKey(c => new { c.TenantId, c.Id })
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<RequisitoPlantilla>().WithMany()
            .HasForeignKey(e => new { e.TenantId, e.RequisitoId })
            .HasPrincipalKey(r => new { r.TenantId, r.Id })
            .OnDelete(DeleteBehavior.Restrict);

        // Filtro global (soft delete + tenant) centralizado en CaeManagerDbContext.OnModelCreating.
    }
}

/// <summary>Equivalencias entre documentos (IN-07), del Tenant TCE: un tipo de documento que cubre un requisito.</summary>
public class EquivalenciaDocumentalConfiguration : IEntityTypeConfiguration<EquivalenciaDocumental>
{
    public void Configure(EntityTypeBuilder<EquivalenciaDocumental> builder)
    {
        builder.ToTable("EquivalenciasDocumentales");
        builder.HasKey(e => e.Id);

        // Una equivalencia activa por tipo y requisito; la retirada no cuenta y deja volver a crearla.
        builder.HasIndex(e => new { e.TenantId, e.TipoDocumentoId, e.RequisitoId }).IsUnique()
            .HasFilter($"\"{nameof(EquivalenciaDocumental.Activa)}\"");
        builder.HasIndex(e => new { e.TenantId, e.RequisitoId });

        builder.HasOne<TipoDocumento>().WithMany()
            .HasForeignKey(e => new { e.TenantId, e.TipoDocumentoId })
            .HasPrincipalKey(t => new { t.TenantId, t.Id })
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<RequisitoPlantilla>().WithMany()
            .HasForeignKey(e => new { e.TenantId, e.RequisitoId })
            .HasPrincipalKey(r => new { r.TenantId, r.Id })
            .OnDelete(DeleteBehavior.Restrict);
    }
}
