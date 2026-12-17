using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public sealed class PropuestaSubcontratacionTecConfiguration : IEntityTypeConfiguration<PropuestaSubcontratacionTec>
{
    public void Configure(EntityTypeBuilder<PropuestaSubcontratacionTec> builder)
    {
        builder.ToTable("PropuestasSubcontratacionTec", t =>
        {
            t.HasCheckConstraint("CK_PropuestaSubcontratacionTec_Datos", """
                "TenantId" <> "TenantTceId" AND "EmpresaPropiaId" <> "EmpresaPropuestaId"
                AND "IdentificacionFiscal" COLLATE "C" ~ '^[A-Z0-9]{9}$'
                AND btrim("ContactoNombre") <> '' AND btrim("ContactoCorreo") <> ''
                AND "ContactoNombre" !~ '[[:cntrl:]]' AND "ContactoCorreo" !~ '[[:cntrl:]]'
                AND isfinite("FechaAltaSolicitada") AND isfinite("PropuestaEnUtc")
                AND "FechaAltaSolicitada" >= ("PropuestaEnUtc" AT TIME ZONE 'Europe/Madrid')::date
                AND ("RetiradaPorUsuarioId" IS NULL) = ("RetiradaEnUtc" IS NULL)
                AND ("RetiradaEnUtc" IS NULL OR (isfinite("RetiradaEnUtc") AND "RetiradaEnUtc" >= "PropuestaEnUtc"))
                """.ReplaceLineEndings("\n"));
        });
        builder.HasKey(p => p.Id);
        builder.Property(p => p.IdentificacionFiscal).HasMaxLength(9);
        builder.Property(p => p.ContactoNombre).HasMaxLength(ContratoAcceso.LongitudMaximaContactoNombre);
        builder.Property(p => p.ContactoCorreo).HasMaxLength(ContratoAcceso.LongitudMaximaContactoCorreo);
        builder.Property(p => p.RetiradaEnUtc).IsConcurrencyToken();
        builder.HasOne<Empresa>().WithMany().HasForeignKey(p => new { p.TenantId, p.EmpresaPropiaId })
            .HasPrincipalKey(e => new { e.TenantId, e.Id }).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Empresa>().WithMany().HasForeignKey(p => new { p.TenantId, p.EmpresaPropuestaId })
            .HasPrincipalKey(e => new { e.TenantId, e.Id }).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(p => new { p.TenantId, p.ContratoAccesoId, p.IdentificacionFiscal })
            .IsUnique().HasFilter("\"RetiradaEnUtc\" IS NULL");
    }
}
