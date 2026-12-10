using CaeManager.Domain.Centros;
using CaeManager.Domain.Inbound.InformacionCentro;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public class DocumentoInformacionCentroConfiguration : IEntityTypeConfiguration<DocumentoInformacionCentro>
{
    public void Configure(EntityTypeBuilder<DocumentoInformacionCentro> builder)
    {
        builder.ToTable("DocumentosInformacionCentro", t =>
        {
            t.HasCheckConstraint("CK_DocumentosInformacionCentro_Tipo",
                "\"Tipo\" IN ('InformacionRiesgos', 'MedidasEmergencia', 'InstruccionesTitular')");
            t.HasCheckConstraint("CK_DocumentosInformacionCentro_Modalidad", "\"Modalidad\" IN ('Firmado', 'Leido')");
        });
        builder.HasKey(d => d.Id);
        builder.HasAlternateKey(d => new { d.TenantId, d.Id });

        builder.Property(d => d.Nombre).IsRequired().HasMaxLength(DocumentoInformacionCentro.LongitudMaximaNombre);
        builder.Property(d => d.Tipo).HasConversion<string>().HasMaxLength(30);
        builder.Property(d => d.Modalidad).HasConversion<string>().HasMaxLength(30);

        builder.HasMany(d => d.Versiones).WithOne()
            .HasForeignKey(v => new { v.TenantId, v.DocumentoId })
            .HasPrincipalKey(d => new { d.TenantId, d.Id })
            .OnDelete(DeleteBehavior.Restrict);
        builder.Navigation(d => d.Versiones).HasField("_versiones").UsePropertyAccessMode(PropertyAccessMode.Field);

        builder.HasIndex(d => new { d.TenantId, d.CentroId });
        builder.HasOne<Centro>().WithMany()
            .HasForeignKey(d => new { d.TenantId, d.CentroId })
            .HasPrincipalKey(c => new { c.TenantId, c.Id })
            .OnDelete(DeleteBehavior.Restrict);
    }
}

public class VersionInformacionCentroConfiguration : IEntityTypeConfiguration<VersionInformacionCentro>
{
    public void Configure(EntityTypeBuilder<VersionInformacionCentro> builder)
    {
        builder.ToTable("VersionesInformacionCentro", t =>
        {
            t.HasCheckConstraint("CK_VersionesInformacionCentro_Estado", "\"Estado\" IN ('Publicada', 'Sustituida')");
            t.HasCheckConstraint("CK_VersionesInformacionCentro_Numero", "\"Numero\" >= 1");
            t.HasCheckConstraint("CK_VersionesInformacionCentro_Huella", "\"HuellaSha256\" ~ '^[0-9a-f]{64}$'");
            // La referencia es de la carpeta del Tenant TCE con la misma regla que ClavesDeAlmacen.EsDeLaCarpetaDelTenant
            // ({tenantId:N}/archivo: un solo nivel, sin «..»): la base no guarda una clave fuera de esa carpeta que la lectura
            // del Tenant TEC (app_inbound_tec_archivo_informacion_centro) pudiera entregar después con su amparo.
            t.HasCheckConstraint("CK_VersionesInformacionCentro_ArchivoDelTenant",
                "starts_with(\"ArchivoUrl\", replace(\"TenantId\"::text, '-', '') || '/') AND length(\"ArchivoUrl\") > 33 "
                + "AND strpos(substr(\"ArchivoUrl\", 34), '/') = 0 AND strpos(\"ArchivoUrl\", '..') = 0");
            t.HasCheckConstraint("CK_VersionesInformacionCentro_SustituidaSegunEstado",
                "(\"Estado\" = 'Sustituida') = (\"SustituidaEnUtc\" IS NOT NULL)");
        });
        builder.HasKey(v => v.Id);
        // Hijo por navegación y principal de la FK compuesta del acuse: el Id lo pone el dominio (ver MensajeConfiguration).
        builder.Property(v => v.Id).ValueGeneratedNever();
        builder.HasAlternateKey(v => new { v.TenantId, v.Id });

        builder.Property(v => v.Estado).HasConversion<string>().HasMaxLength(20);
        builder.Property(v => v.ArchivoUrl).IsRequired().HasMaxLength(VersionInformacionCentro.LongitudMaximaArchivoUrl);
        builder.Property(v => v.NombreArchivo).IsRequired().HasMaxLength(VersionInformacionCentro.LongitudMaximaNombreArchivo);
        builder.Property(v => v.HuellaSha256).IsRequired().HasMaxLength(VersionInformacionCentro.LongitudHuellaSha256);
        builder.Property(v => v.Cambio).HasMaxLength(VersionInformacionCentro.LongitudMaximaCambio);

        builder.HasIndex(v => new { v.TenantId, v.DocumentoId, v.Numero }).IsUnique();
        builder.HasIndex(v => new { v.TenantId, v.DocumentoId })
            .IsUnique()
            .HasFilter("\"Estado\" = 'Publicada'")
            .HasDatabaseName("IX_VersionesInformacionCentro_UnaPublicadaPorDocumento");
    }
}

public class AcuseInformacionCentroConfiguration : IEntityTypeConfiguration<AcuseInformacionCentro>
{
    public void Configure(EntityTypeBuilder<AcuseInformacionCentro> builder)
    {
        builder.ToTable("AcusesInformacionCentro", t =>
        {
            t.HasCheckConstraint("CK_AcusesInformacionCentro_Modalidad", "\"Modalidad\" IN ('Firmado', 'Leido')");
            t.HasCheckConstraint("CK_AcusesInformacionCentro_FirmanteSegunModalidad",
                "(\"Modalidad\" = 'Firmado' AND \"FirmanteNombre\" IS NOT NULL AND \"FirmanteCargo\" IS NOT NULL) "
                + "OR (\"Modalidad\" = 'Leido' AND \"FirmanteNombre\" IS NULL AND \"FirmanteCargo\" IS NULL)");
            t.HasCheckConstraint("CK_AcusesInformacionCentro_OtroTenant", "\"TenantContratistaId\" <> \"TenantId\"");
            t.HasCheckConstraint("CK_AcusesInformacionCentro_Huella", "\"HuellaSha256\" ~ '^[0-9a-f]{64}$'");
        });
        builder.HasKey(a => a.Id);

        builder.Property(a => a.Modalidad).HasConversion<string>().HasMaxLength(30);
        builder.Property(a => a.FirmanteNombre).HasMaxLength(AcuseInformacionCentro.LongitudMaximaFirmante);
        builder.Property(a => a.FirmanteCargo).HasMaxLength(AcuseInformacionCentro.LongitudMaximaFirmante);
        builder.Property(a => a.HuellaSha256).IsRequired().HasMaxLength(VersionInformacionCentro.LongitudHuellaSha256);

        // Un acuse por versión y Tenant TEC: la función definer lo inserta con ON CONFLICT DO NOTHING sobre este índice.
        builder.HasIndex(a => new { a.TenantId, a.VersionId, a.TenantContratistaId }).IsUnique();
        builder.HasOne<VersionInformacionCentro>().WithMany()
            .HasForeignKey(a => new { a.TenantId, a.VersionId })
            .HasPrincipalKey(v => new { v.TenantId, v.Id })
            .OnDelete(DeleteBehavior.Restrict);
    }
}
