using CaeManager.Domain.Inbound.CoordinacionPreventiva;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public sealed class SolicitudPermisoTrabajoCentroConfiguration : IEntityTypeConfiguration<SolicitudPermisoTrabajoCentro>
{
    public void Configure(EntityTypeBuilder<SolicitudPermisoTrabajoCentro> builder)
    {
        builder.ToTable("SolicitudesPermisoTrabajoCentro", t => t.HasCheckConstraint("CK_SolicitudPermisoTrabajo_Datos", """
            "Tipo" IN ('EnCaliente', 'EnAltura', 'EspacioConfinado', 'Electrico')
            AND "TenantOrigenId" <> "TenantId" AND "TrabajadorOrigenId" <> '00000000-0000-0000-0000-000000000000'::uuid
            AND isfinite("SolicitadaEnUtc") AND isfinite("HastaUtc")
            AND "SolicitadaEnUtc" <= "DesdeUtc" AND "DesdeUtc" < "HastaUtc"
            AND ("RetiradaEnUtc" IS NULL) = ("RetiradaPorUsuarioId" IS NULL)
            AND ("RetiradaEnUtc" IS NULL OR ("RetiradaEnUtc" >= "SolicitadaEnUtc" AND "RetiradaEnUtc" < "HastaUtc"))
            """.ReplaceLineEndings("\n")));
        builder.HasKey(s => s.Id);
        builder.Property(s => s.Tipo).HasConversion<string>().HasMaxLength(32);
        builder.Property(s => s.RetiradaEnUtc).IsConcurrencyToken();
        builder.HasOne<TrabajoProgramadoCentro>().WithMany().HasForeignKey(s => new { s.TenantId, s.TrabajoId, s.CentroId })
            .HasPrincipalKey(t => new { t.TenantId, t.Id, t.CentroId }).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<ZonaTrabajoCentro>().WithMany().HasForeignKey(s => new { s.TenantId, s.ZonaId, s.CentroId })
            .HasPrincipalKey(z => new { z.TenantId, z.Id, z.CentroId }).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(s => new
        {
            s.TenantId,
            s.TrabajoId,
            s.VersionTrabajo,
            s.TenantOrigenId,
            s.TrabajadorOrigenId,
            s.Tipo,
            s.DesdeUtc,
            s.HastaUtc
        }).IsUnique().HasFilter("\"RetiradaEnUtc\" IS NULL").HasDatabaseName("UX_SolicitudPermisoTrabajo_Activa");
        builder.HasIndex(s => new { s.TenantId, s.CentroId, s.HastaUtc });
    }
}
