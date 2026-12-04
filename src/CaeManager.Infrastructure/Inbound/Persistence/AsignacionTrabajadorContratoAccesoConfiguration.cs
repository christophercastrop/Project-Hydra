using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Trabajadores;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public class AsignacionTrabajadorContratoAccesoConfiguration : IEntityTypeConfiguration<AsignacionTrabajadorContratoAcceso>
{
    public void Configure(EntityTypeBuilder<AsignacionTrabajadorContratoAcceso> builder)
    {
        // Respaldo en la base de las invariantes de AsignacionTrabajadorContratoAcceso.Asignar/Retirar. Que el Tenant TCE no sea
        // el propio Tenant solo se comprueba aquí: el dominio no conoce el TenantId hasta que el interceptor lo sella. RLS,
        // privilegios y el disparador de inmutabilidad viven en la migración AnadeAsignacionYCorteLecturaInbound.
        builder.ToTable("AsignacionesTrabajadorContratoAcceso", t =>
        {
            t.HasCheckConstraint(
                "CK_AsignacionesTrabajadorContrato_TceAjeno",
                $"\"{nameof(AsignacionTrabajadorContratoAcceso.TenantTceId)}\" <> \"{nameof(AsignacionTrabajadorContratoAcceso.TenantId)}\"");
            t.HasCheckConstraint(
                "CK_AsignacionesTrabajadorContrato_RetiradaEntera",
                $"(\"{nameof(AsignacionTrabajadorContratoAcceso.RetiradaEnUtc)}\" IS NULL) = " +
                $"(\"{nameof(AsignacionTrabajadorContratoAcceso.RetiradaPorUsuarioId)}\" IS NULL)");
            t.HasCheckConstraint(
                "CK_AsignacionesTrabajadorContrato_RetiradaNoAnterior",
                $"\"{nameof(AsignacionTrabajadorContratoAcceso.RetiradaEnUtc)}\" IS NULL " +
                $"OR \"{nameof(AsignacionTrabajadorContratoAcceso.RetiradaEnUtc)}\" >= \"{nameof(AsignacionTrabajadorContratoAcceso.AsignadaEnUtc)}\"");
        });
        builder.HasKey(a => a.Id);

        // Una sola asignación vigente por contrato y Trabajador. Retirar libera el hueco y la asignación siguiente es otra
        // fila. El índice sirve también a las funciones de lectura, que buscan por Tenant TEC y contrato.
        builder.HasIndex(a => new { a.TenantId, a.ContratoAccesoId, a.TrabajadorId })
            .IsUnique()
            .HasFilter($"\"{nameof(AsignacionTrabajadorContratoAcceso.RetiradaEnUtc)}\" IS NULL")
            .HasDatabaseName("IX_AsignacionesTrabajadorContrato_UnaVigente");
        builder.HasIndex(a => new { a.TenantId, a.TrabajadorId })
            .HasDatabaseName("IX_AsignacionesTrabajadorContrato_Trabajador");

        // Compuesta con TenantId: el Trabajador es siempre del Tenant TEC que asigna. TenantTceId, ContratoAccesoId y CentroId
        // son del Tenant TCE y no admiten FK.
        builder.HasOne<Trabajador>().WithMany()
            .HasForeignKey(a => new { a.TenantId, a.TrabajadorId })
            .HasPrincipalKey(t => new { t.TenantId, t.Id })
            .OnDelete(DeleteBehavior.Restrict);

        // Filtro global de tenant centralizado en CaeManagerDbContext.OnModelCreating. Sin soft delete: se retira.
    }
}
