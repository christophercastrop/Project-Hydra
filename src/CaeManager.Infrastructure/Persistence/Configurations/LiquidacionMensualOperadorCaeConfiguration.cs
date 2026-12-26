using CaeManager.Domain.Dashboard;
using CaeManager.Domain.Tenants;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CaeManager.Infrastructure.Persistence.Configurations;

public class LiquidacionMensualOperadorCaeConfiguration : IEntityTypeConfiguration<LiquidacionMensualOperadorCae>
{
    public void Configure(EntityTypeBuilder<LiquidacionMensualOperadorCae> builder)
    {
        builder.ToTable("LiquidacionesMensualesOperadorCae", t =>
        {
            // El Operador CAE no se liquida a sí mismo y no hay cifras negativas (la base lo exige aunque se salte el dominio).
            t.HasCheckConstraint("CK_LiquidacionesMensualesOperadorCae_NoEsElBeneficiario", "\"PropietarioTenantId\" <> \"TenantId\"");
            t.HasCheckConstraint("CK_LiquidacionesMensualesOperadorCae_MesValido", "\"Mes\" BETWEEN 1 AND 12 AND \"Numero\" >= 1");
            t.HasCheckConstraint("CK_LiquidacionesMensualesOperadorCae_SinNegativos",
                "COALESCE(LEAST(\"VisitasExtranjeroUnidades\", \"CentrosUnidades\", \"ObrasUnidades\", \"Gestiones\"), 0) >= 0 "
                + "AND COALESCE(LEAST(\"VisitasExtranjeroPrecio\", \"CentrosPrecio\", \"ObrasPrecio\"), 0) >= 0");
        });
        builder.HasKey(l => l.Id);
        // Una por Operador, Tenant beneficiario, mes y cierre: dos procesos a la vez no la duplican.
        builder.HasIndex(l => new { l.TenantId, l.PropietarioTenantId, l.Anyo, l.Mes, l.Numero })
            .IsUnique().HasDatabaseName("IX_LiquidacionesMensualesOperadorCae_UnaPorCierre");
        builder.Property(l => l.PropietarioTenantNombre).IsRequired().HasMaxLength(Tenant.LongitudMaximaNombre);
        builder.ComplexProperty(l => l.VisitasTrabajadorExtranjero, c => Concepto(c, "VisitasExtranjero"));
        builder.ComplexProperty(l => l.CentrosNuevos, c => Concepto(c, "Centros"));
        builder.ComplexProperty(l => l.ObrasNuevas, c => Concepto(c, "Obras"));
    }

    private static void Concepto(ComplexPropertyBuilder<ConceptoLiquidadoOperadorCae> concepto, string prefijo)
    {
        concepto.IsRequired();
        concepto.Property(c => c.Unidades).HasColumnName(prefijo + "Unidades");
        concepto.Property(c => c.PrecioUnitario).HasColumnName(prefijo + "Precio").HasPrecision(18, 2);
        concepto.Property(c => c.MonedaIso).HasColumnName(prefijo + "Moneda").HasMaxLength(TarifaOperadorCae.LongitudMonedaIso);
        concepto.Property(c => c.CobroActivo).HasColumnName(prefijo + "CobroActivo");
        concepto.Ignore(c => c.Importe);
    }
}
