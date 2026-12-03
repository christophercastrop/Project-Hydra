using CaeManager.Domain.BandejaSalida;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CaeManager.Infrastructure.Persistence.Configurations;

// Bandeja de salida transaccional (IN-41). Las dos tablas heredan de EntidadConTenant: el filtro global de Tenant, el sellado
// de TenantId y la cobertura de RLS por reflexión las alcanzan sin listarlas. Nombres de índice explícitos para no pasar de
// 63 caracteres.
public class EventoBandejaSalidaConfiguration : IEntityTypeConfiguration<EventoBandejaSalida>
{
    public void Configure(EntityTypeBuilder<EventoBandejaSalida> builder)
    {
        builder.ToTable("EventosBandejaSalida", t =>
        {
            t.HasCheckConstraint("CK_EventosBandejaSalida_ClaveNoVacia", "btrim(\"ClaveIdempotencia\") <> ''");
            t.HasCheckConstraint("CK_EventosBandejaSalida_TipoNoVacio", "btrim(\"Tipo\") <> ''");
            t.HasCheckConstraint("CK_EventosBandejaSalida_VersionEsquema", "\"VersionEsquema\" > 0");
            t.HasCheckConstraint("CK_EventosBandejaSalida_Estado", "\"Estado\" IN (0, 1, 2)");
            t.HasCheckConstraint("CK_EventosBandejaSalida_Intentos", "\"Intentos\" >= 0");
            t.HasCheckConstraint("CK_EventosBandejaSalida_PayloadObjeto", "jsonb_typeof(\"Payload\") = 'object'");
            t.HasCheckConstraint("CK_EventosBandejaSalida_DespachadoCoherente", "(\"Estado\" = 1) = (\"DespachadoEnUtc\" IS NOT NULL)");
        });
        builder.HasKey(e => e.Id);

        // Principal de la FK compuesta de las marcas de procesado: una marca solo puede apuntar a un evento de su mismo Tenant
        // propietario (PostgreSQL comprueba las FK sin RLS; ver ClavesForaneasCompuestasConTenantTests).
        builder.HasAlternateKey(e => new { e.TenantId, e.Id }).HasName("AK_EventosBandejaSalida_TenantId_Id");
        builder.Property(e => e.Tipo).IsRequired().HasMaxLength(EventoBandejaSalida.LongitudMaximaTipo);
        builder.Property(e => e.Payload).IsRequired().HasColumnType("jsonb");
        builder.Property(e => e.ClaveIdempotencia).IsRequired().HasMaxLength(EventoBandejaSalida.LongitudMaximaClaveIdempotencia);
        builder.Property(e => e.Estado).HasConversion<short>();
        builder.Property(e => e.UltimoError).HasMaxLength(EventoBandejaSalida.LongitudMaximaUltimoError);

        // Un mismo hecho no se registra dos veces.
        builder.HasIndex(e => new { e.TenantId, e.Tipo, e.ClaveIdempotencia })
            .IsUnique()
            .HasDatabaseName("UX_EventosBandejaSalida_Clave");

        // El despacho: por Tenant, solo los pendientes, por disponibilidad y ocurrencia (sin orden garantizado).
        builder.HasIndex(e => new { e.TenantId, e.SiguienteIntentoEnUtc, e.OcurridoEnUtc, e.Id })
            .HasFilter("\"Estado\" = 0")
            .HasDatabaseName("IX_EventosBandejaSalida_Pendientes");
    }
}

public class ProcesamientoEventoBandejaSalidaConfiguration : IEntityTypeConfiguration<ProcesamientoEventoBandejaSalida>
{
    public void Configure(EntityTypeBuilder<ProcesamientoEventoBandejaSalida> builder)
    {
        builder.ToTable("ProcesamientosEventoBandejaSalida", t =>
            t.HasCheckConstraint("CK_ProcesamientosEventoBandejaSalida_Suscriptor", "btrim(\"Suscriptor\") <> ''"));
        builder.HasKey(p => p.Id);

        builder.Property(p => p.Suscriptor).IsRequired().HasMaxLength(ProcesamientoEventoBandejaSalida.LongitudMaximaSuscriptor);

        builder.HasOne<EventoBandejaSalida>()
            .WithMany()
            .HasForeignKey(p => new { p.TenantId, p.EventoId })
            .HasPrincipalKey(e => new { e.TenantId, e.Id })
            .OnDelete(DeleteBehavior.Cascade)
            .HasConstraintName("FK_ProcesamientosEventoBandejaSalida_Evento");

        // La idempotencia del efecto: un suscriptor procesa cada evento una sola vez.
        // Empieza por TenantId: sirve también de índice de la FK compuesta.
        builder.HasIndex(p => new { p.TenantId, p.EventoId, p.Suscriptor })
            .IsUnique()
            .HasDatabaseName("UX_ProcesamientosEventoBandejaSalida_EventoSuscriptor");
    }
}
