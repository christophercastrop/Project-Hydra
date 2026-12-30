using CaeManager.Domain.Inbound.Configuracion;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public class CambioConfiguracionInboundConfiguration : IEntityTypeConfiguration<CambioConfiguracionInbound>
{
    public void Configure(EntityTypeBuilder<CambioConfiguracionInbound> builder)
    {
        var ajuste = nameof(CambioConfiguracionInbound.Ajuste);
        var anterior = nameof(CambioConfiguracionInbound.ValorAnterior);
        var nuevo = nameof(CambioConfiguracionInbound.ValorNuevo);

        builder.ToTable("CambiosConfiguracionInbound", t =>
        {
            t.HasCheckConstraint(
                "CK_CambiosConfiguracionInbound_VersionConsecutiva",
                $"\"{nameof(CambioConfiguracionInbound.VersionAnterior)}\" >= 0 " +
                $"AND \"{nameof(CambioConfiguracionInbound.VersionNueva)}\" = \"{nameof(CambioConfiguracionInbound.VersionAnterior)}\" + 1");
            t.HasCheckConstraint("CK_CambiosConfiguracionInbound_CambiaElValor", $"\"{anterior}\" <> \"{nuevo}\"");
            t.HasCheckConstraint(
                "CK_CambiosConfiguracionInbound_Ajuste",
                $"\"{ajuste}\" IN ({Lista(CambioConfiguracionInbound.CodigosDeAjuste)})");
            t.HasCheckConstraint(
                "CK_CambiosConfiguracionInbound_ClienteEmpresarial",
                $"(\"{ajuste}\" = '{CambioConfiguracionInbound.CodigoRevalidacionIdentidad}') = (\"ClienteEmpresarialId\" IS NOT NULL) " +
                "AND \"ClienteEmpresarialId\" IS DISTINCT FROM '00000000-0000-0000-0000-000000000000'::uuid");
            static string Plazo(string columna) =>
                $"(CASE WHEN \"{columna}\" ~ '^[1-9][0-9]{{0,9}}$' THEN \"{columna}\"::bigint <= 2147483647 ELSE \"{columna}\" = 'SinConfigurar' END)";
            var cif = Lista(Enum.GetNames<ModoAltaPorCif>());
            var subcontratacion = Lista(Enum.GetNames<ModoAltaSubcontratacion>());
            var cadena = Lista(Enum.GetNames<ModoCadena>());
            t.HasCheckConstraint(
                "CK_CambiosConfiguracionInbound_ValoresDelAjuste",
                $"CASE WHEN \"{ajuste}\" = '{CambioConfiguracionInbound.CodigoAltaPorCif}' " +
                $"THEN \"{anterior}\" IN ({cif}) AND \"{nuevo}\" IN ({cif}) " +
                $"WHEN \"{ajuste}\" = '{CambioConfiguracionInbound.CodigoAltaSubcontratacion}' " +
                $"THEN \"{anterior}\" IN ({subcontratacion}) AND \"{nuevo}\" IN ({subcontratacion}) " +
                $"WHEN \"{ajuste}\" = '{CambioConfiguracionInbound.CodigoPlazoRegistrosAcceso}' " +
                $"THEN {Plazo(anterior)} AND {Plazo(nuevo)} " +
                $"WHEN \"{ajuste}\" = '{CambioConfiguracionInbound.CodigoRevalidacionIdentidad}' " +
                $"THEN \"{anterior}\" IN ('Apagada','Activa') AND \"{nuevo}\" IN ('Apagada','Activa') " +
                $"ELSE \"{anterior}\" IN ({cadena}) AND \"{nuevo}\" IN ({cadena}) END");
        });
        builder.HasKey(h => h.Id);
        builder.Property(h => h.ClienteEmpresarialDelAjusteId).HasColumnName("ClienteEmpresarialId");

        builder.Property(h => h.Ajuste).HasMaxLength(CambioConfiguracionInbound.LongitudMaximaAjuste);
        builder.Property(h => h.ValorAnterior).HasMaxLength(CambioConfiguracionInbound.LongitudMaximaValor);
        builder.Property(h => h.ValorNuevo).HasMaxLength(CambioConfiguracionInbound.LongitudMaximaValor);

        // Una sola fila por versión nueva de cada configuración: dos cambios que se cruzan sobre la misma versión no pasan los
        // dos aunque se salten el token de concurrencia. También sirve la lectura del historial en orden.
        builder.HasIndex(h => new { h.TenantId, h.ConfiguracionInboundTenantId, h.VersionNueva })
            .IsUnique()
            .HasDatabaseName("IX_CambiosConfiguracionInbound_Configuracion_VersionNueva");

        // CambiadoPorUsuarioId vive en Identity, sin FK (como RegistradoPorUsuarioId en HistorialVigenciaContrato).
        // Solo inserción: el runtime no tiene UPDATE ni DELETE (AnadeConfiguracionInboundTenant). Filtro global de tenant
        // centralizado en CaeManagerDbContext.OnModelCreating.
    }

    private static string Lista(IEnumerable<string> valores) => string.Join(", ", valores.Select(v => $"'{v}'"));
}
