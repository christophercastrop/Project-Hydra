using CaeManager.Domain.Centros;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.RelacionesEmpresariales;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CaeManager.Infrastructure.Persistence.Configurations;

public class CentroConfiguration : IEntityTypeConfiguration<Centro>
{
    public void Configure(EntityTypeBuilder<Centro> builder)
    {
        builder.ToTable("Centros");
        builder.HasKey(c => c.Id);
        builder.Property(c => c.ViaAlta).Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Throw);

        builder.Property(c => c.Nombre)
            .IsRequired()
            .HasMaxLength(Centro.LongitudMaximaNombre);

        builder.Property(c => c.CodigoCentro).HasMaxLength(Centro.LongitudMaximaCodigo);
        builder.Property(c => c.Direccion).HasMaxLength(Centro.LongitudMaximaDireccion);
        builder.Property(c => c.Contacto).HasMaxLength(Centro.LongitudMaximaContacto);

        builder.Property(c => c.HorarioAcceso).HasMaxLength(500);
        builder.Property(c => c.ControlAccesosNombre).HasMaxLength(200);
        builder.Property(c => c.ControlAccesosTelefono).HasMaxLength(50);
        builder.Property(c => c.TecnicoPrevencionNombre).HasMaxLength(200);
        builder.Property(c => c.TecnicoPrevencionTelefono).HasMaxLength(50);
        builder.Property(c => c.TecnicoPrevencionCorreo).HasMaxLength(254);
        builder.Property(c => c.Notas).HasMaxLength(Centro.LongitudMaximaNotas);

        // P1-X2: GestionCae se guarda como entero (convención); la migración que
        // la añade rellena 0 (ConGestionCae), así que los Centros que ya
        // existían siguen exigiendo gestión CAE sin backfill.
        builder.Ignore(c => c.RequiereGestionCae);

        // Sin navigation property hacia Cliente/Empresa a propósito: cada agregado
        // se consulta por su propio repositorio/query (ver Project-Hydra-Negocio/tecnico/ARCHITECTURE.md). La FK
        // sí se declara (P0-1 de Project-Hydra-Negocio/MATURITY_REVIEW.md): protege la
        // integridad referencial en la base de datos aunque el código nunca
        // navegue la relación.
        builder.HasIndex(c => c.ClienteId);
        builder.HasIndex(c => c.EmpresaId);

        // F3b — ClienteId repunta contra Empresas: desde la congelación de
        // Cliente, "Cliente" es una Empresa contraparte (Empresa.CrearComoCliente).
        builder.HasOne<Empresa>().WithMany()
            .HasForeignKey(c => new { c.TenantId, c.ClienteId })
            .HasPrincipalKey(cl => new { cl.TenantId, cl.Id })
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne<Empresa>().WithMany()
            .HasForeignKey(c => new { c.TenantId, c.EmpresaId })
            .HasPrincipalKey(e => new { e.TenantId, e.Id })
            .OnDelete(DeleteBehavior.Restrict);

        // Papel por Centro (DECISION_LOG, 2026-11-08): ancla opcional hacia la Relación Empresarial por la que
        // la Empresa del Centro entra como subcontrata. FK compuesta con TenantId, como las demás: la base
        // rechaza una arista de otro Tenant propietario. MATCH SIMPLE: con la columna a NULL no se comprueba.
        // Restrict: una arista no se borra (se cierra), y si algún día se borrara no puede dejar el Centro colgando.
        builder.HasIndex(c => new { c.TenantId, c.RelacionEmpresarialEntradaId });
        builder.HasOne<RelacionEmpresarial>().WithMany()
            .HasForeignKey(c => new { c.TenantId, c.RelacionEmpresarialEntradaId })
            .HasPrincipalKey(r => new { r.TenantId, r.Id })
            .OnDelete(DeleteBehavior.Restrict);

        // Prerequisito de las FKs que Visita/... declaran hacia Centro.
        builder.HasIndex(c => new { c.TenantId, c.Id }).IsUnique();

        // Clave alternativa que INCLUYE ClienteId — auditoría Módulo 5, hueco
        // arquitectónico: existían FKs separadas hacia Cliente y Centro en
        // Proyecto, pero nada impedía físicamente un Proyecto cuyo ClienteId
        // no coincidiera con el ClienteId real del Centro (solo lo comprobaba
        // el comando de creación). Esta clave es el destino de la FK
        // compuesta de ProyectoConfiguration que cierra ese hueco.
        builder.HasAlternateKey(c => new { c.TenantId, c.Id, c.ClienteId });

        // Filtro global (soft delete + tenant) centralizado en CaeManagerDbContext.OnModelCreating.
    }
}
