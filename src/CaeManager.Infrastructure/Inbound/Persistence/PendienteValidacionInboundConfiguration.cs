using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.PendientesValidacion;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public class PendienteValidacionInboundConfiguration : IEntityTypeConfiguration<PendienteValidacionInbound>
{
    public void Configure(EntityTypeBuilder<PendienteValidacionInbound> builder)
    {
        const string pendiente = nameof(EstadoPendienteValidacionInbound.PendienteDeVeredicto);

        // Respaldo en la base de PendienteValidacionInbound.Indexar/ResolverConVeredicto/Retirar. RLS, privilegios por
        // columna y el disparador viven en la migración AnadeIndicePendientesValidacionInbound.
        builder.ToTable("PendientesValidacionInbound", t =>
        {
            t.HasCheckConstraint(
                "CK_PendientesValidacionInbound_SubidaNoPosterior",
                "\"SubidoEnUtc\" IS NULL OR (isfinite(\"SubidoEnUtc\") AND \"SubidoEnUtc\" <= \"IndexadoEnUtc\")");
            t.HasCheckConstraint(
                "CK_PendientesValidacionInbound_Estado",
                $"\"{nameof(PendienteValidacionInbound.Estado)}\" IN ('{pendiente}', " +
                $"'{nameof(EstadoPendienteValidacionInbound.ConVeredicto)}', '{nameof(EstadoPendienteValidacionInbound.Retirado)}')");
            t.HasCheckConstraint(
                "CK_PendientesValidacionInbound_ResueltoSegunEstado",
                $"(\"{nameof(PendienteValidacionInbound.Estado)}\" = '{pendiente}') = " +
                $"(\"{nameof(PendienteValidacionInbound.ResueltoEnUtc)}\" IS NULL)");
            t.HasCheckConstraint(
                "CK_PendientesValidacionInbound_ResueltoNoAnterior",
                $"\"{nameof(PendienteValidacionInbound.ResueltoEnUtc)}\" IS NULL " +
                $"OR \"{nameof(PendienteValidacionInbound.ResueltoEnUtc)}\" >= \"{nameof(PendienteValidacionInbound.IndexadoEnUtc)}\"");
        });
        builder.HasKey(p => p.Id);

        builder.Property(p => p.Estado).HasConversion<string>().HasMaxLength(30).IsRequired();

        // Idempotencia del escritor (B-12b): una sola entrada pendiente por contrato y Documento de origen (INSERT ... ON
        // CONFLICT DO NOTHING); las resueltas se quedan como historia. Nombre explícito: el que genera EF pasa de 63 caracteres.
        builder.HasIndex(p => new { p.TenantId, p.ContratoAccesoId, p.DocumentoOrigenId })
            .IsUnique()
            .HasFilter($"\"{nameof(PendienteValidacionInbound.Estado)}\" = '{pendiente}'")
            .HasDatabaseName("IX_PendientesValidacionInbound_UnaPendiente");

        // Lectura del selector de reclamación (IN-D7): ¿hay algo subido sin veredicto para este contrato, sujeto y requisito?
        builder.HasIndex(p => new { p.TenantId, p.ContratoAccesoId, p.TrabajadorOrigenId, p.TipoDocumentoId })
            .HasFilter($"\"{nameof(PendienteValidacionInbound.Estado)}\" = '{pendiente}'")
            .HasDatabaseName("IX_PendientesValidacionInbound_Selector");

        // Cola paginada por clave (Documentación pendiente): las pendientes del Tenant por orden de llegada.
        builder.HasIndex(p => new { p.TenantId, p.IndexadoEnUtc, p.Id })
            .HasFilter($"\"{nameof(PendienteValidacionInbound.Estado)}\" = '{pendiente}'")
            .HasDatabaseName("IX_PendientesValidacionInbound_Cola");

        // Sin filtro, para la FK del contrato (Restrict) y para las lecturas por contrato que incluyan la historia resuelta: los
        // tres índices de arriba solo cubren las pendientes.
        builder.HasIndex(p => new { p.TenantId, p.ContratoAccesoId })
            .HasDatabaseName("IX_PendientesValidacionInbound_TenantId_ContratoAccesoId");

        // Compuestas con TenantId: el contrato y el tipo son siempre de este Tenant TCE. DocumentoOrigenId y
        // TrabajadorOrigenId son del Tenant TEC del contrato y no admiten FK.
        builder.HasOne<ContratoAcceso>().WithMany()
            .HasForeignKey(p => new { p.TenantId, p.ContratoAccesoId })
            .HasPrincipalKey(c => new { c.TenantId, c.Id })
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<TipoDocumento>().WithMany()
            .HasForeignKey(p => new { p.TenantId, p.TipoDocumentoId })
            .HasPrincipalKey(t => new { t.TenantId, t.Id })
            .OnDelete(DeleteBehavior.Restrict);

        // Filtro global de tenant centralizado en CaeManagerDbContext.OnModelCreating. Sin soft delete: se resuelve.
    }
}
