using CaeManager.Domain.Auditoria;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CaeManager.Infrastructure.Persistence.Configurations;

public class RegistroAuditoriaConfiguration : IEntityTypeConfiguration<RegistroAuditoria>
{
    public void Configure(EntityTypeBuilder<RegistroAuditoria> builder)
    {
        builder.ToTable("RegistrosAuditoria");
        // PK (Id, FechaUtc) y no (Id): la tabla está particionada por mes sobre
        // FechaUtc (P1-M2, ParticionadoMensualEventos) y PostgreSQL exige que
        // toda clave única de una tabla particionada incluya la columna de
        // partición. Declararla aquí mantiene el snapshot fiel al esquema, para
        // que ninguna migración futura intente "devolver" la PK a (Id).
        builder.HasKey(r => new { r.Id, r.FechaUtc });

        builder.Property(r => r.EntidadTipo).IsRequired().HasMaxLength(200);
        builder.Property(r => r.Accion).IsRequired().HasMaxLength(20);
        builder.Property(r => r.DatosAntes).HasColumnType("TEXT");
        builder.Property(r => r.DatosDespues).HasColumnType("TEXT");

        // Se guarda el nombre del enum, no su número, mismo criterio que el
        // resto del modelo: un valor intercalado en el futuro no debe
        // reinterpretar filas existentes — y aquí eso convertiría un acceso
        // normal en uno privilegiado.
        builder.Property(r => r.ViaAcceso).HasConversion<string>().HasMaxLength(30);

        // Mismo criterio de nombre-y-no-número para el eje ortogonal de P41c, y
        // con defecto también en la base: las filas anteriores a esta columna, y
        // cualquier INSERT que no la nombre, quedan en Desconocido — el único
        // valor que no afirma ni persona ni máquina. A diferencia de ViaAcceso,
        // esta columna NO es anulable: "no lo sé" ya tiene su propio valor, así
        // que un NULL solo añadiría un segundo modo de decir lo mismo.
        builder.Property(r => r.TipoActor).IsRequired().HasConversion<string>().HasMaxLength(30)
            .HasDefaultValue(TipoActorAuditoria.Desconocido);

        // Con TenantId primero en los cuatro: el filtro global de EF Core
        // (RegistroAuditoria es EntidadConTenant) añade WHERE TenantId = ...
        // a TODA consulta real contra esta tabla, aunque ningún .Where() lo
        // escriba explícitamente — un índice que no empiece por esa columna
        // no puede servir de prefijo para ese filtro (auditoría Módulo 8).
        builder.HasIndex(r => new { r.TenantId, r.FechaUtc })
            .HasDatabaseName("IX_RegistrosAuditoria_TenantId_FechaUtc");
        builder.HasIndex(r => new { r.TenantId, r.EntidadTipo, r.EntidadId, r.FechaUtc })
            .HasDatabaseName("IX_RegistrosAuditoria_TenantId_EntidadTipo_EntidadId_FechaUtc");
        builder.HasIndex(r => new { r.TenantId, r.UsuarioId, r.FechaUtc })
            .HasDatabaseName("IX_RegistrosAuditoria_TenantId_UsuarioId_FechaUtc");

        // "¿Qué hizo realmente este administrador?" es la pregunta que una
        // impersonación obliga a poder responder, y no se contesta filtrando
        // por UsuarioId: ahí figurará el usuario simulado.
        builder.HasIndex(r => new { r.TenantId, r.ActorRealUsuarioId, r.FechaUtc })
            .HasFilter($"\"{nameof(RegistroAuditoria.ActorRealUsuarioId)}\" IS NOT NULL")
            .HasDatabaseName("IX_RegistrosAuditoria_TenantId_ActorRealUsuarioId_FechaUtc");

        // "¿Qué se tocó bajo esta delegación?" — hoy exigiría cruzar la
        // auditoría con la tabla de asignaciones a mano.
        builder.HasIndex(r => new { r.TenantId, r.ViaAccesoId })
            .HasFilter($"\"{nameof(RegistroAuditoria.ViaAccesoId)}\" IS NOT NULL")
            .HasDatabaseName("IX_RegistrosAuditoria_TenantId_ViaAccesoId");

        // Sin TenantId a propósito: es el contador por persona del límite de intentos de
        // app_inbound_tce_exigir_limite_dni, que suma entre todos los Tenants que esa persona opera. Lo lee
        // una función SECURITY DEFINER, sin el filtro global. Parcial, así que solo indexa esos intentos.
        builder.HasIndex(r => new { r.UsuarioId, r.FechaUtc })
            .HasFilter($"\"{nameof(RegistroAuditoria.Accion)}\" = '{RegistroAuditoria.AccionTrabajadorNoGuardado}'")
            .HasDatabaseName("IX_RegistrosAuditoria_TrabajadorNoGuardado_UsuarioId_FechaUtc");
    }
}
