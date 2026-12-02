using CaeManager.Domain.Inbound.Configuracion;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public class ConfiguracionInboundTenantConfiguration : IEntityTypeConfiguration<ConfiguracionInboundTenant>
{
    /// <summary>Las columnas de los interruptores de las cadenas, en el orden de <see cref="CadenaInbound"/>.</summary>
    internal static readonly string[] ColumnasModoCadena =
    [
        nameof(ConfiguracionInboundTenant.ModoDocumentoCaducado),
        nameof(ConfiguracionInboundTenant.ModoContratoFinalizado),
        nameof(ConfiguracionInboundTenant.ModoNuevaVersionInformacionCentro),
        nameof(ConfiguracionInboundTenant.ModoAltaDeSujeto),
        nameof(ConfiguracionInboundTenant.ModoAccidenteOParalizacion),
        nameof(ConfiguracionInboundTenant.ModoPermisoDeTrabajoAbierto),
        nameof(ConfiguracionInboundTenant.ModoCambioDeActividadOCentro),
        nameof(ConfiguracionInboundTenant.ModoRequisitoQueBloqueaPagoIncumplido),
        nameof(ConfiguracionInboundTenant.ModoSlaDeValidacionRoto),
        nameof(ConfiguracionInboundTenant.ModoCierreDelDia),
    ];

    public void Configure(EntityTypeBuilder<ConfiguracionInboundTenant> builder)
    {
        builder.ToTable("ConfiguracionesInboundTenant", t =>
        {
            // Una fila existe porque hubo un cambio: sin fila valen los valores por omisión del dominio.
            t.HasCheckConstraint(
                "CK_ConfiguracionesInboundTenant_VersionPositiva",
                $"\"{nameof(ConfiguracionInboundTenant.NumeroVersion)}\" >= 1");
            // Los enums se guardan como texto: solo sus nombres.
            t.HasCheckConstraint(
                "CK_ConfiguracionesInboundTenant_ModosCadena",
                string.Join(" AND ", ColumnasModoCadena.Select(ContratoAccesoConfiguration.EnValoresDe<ModoCadena>)));
            t.HasCheckConstraint(
                "CK_ConfiguracionesInboundTenant_AltaPorCif",
                ContratoAccesoConfiguration.EnValoresDe<ModoAltaPorCif>(nameof(ConfiguracionInboundTenant.AltaPorCif)));
        });
        builder.HasKey(c => c.Id);

        foreach (var columna in ColumnasModoCadena)
            builder.Property(columna).HasConversion<string>().HasMaxLength(30).IsRequired();
        builder.Property(c => c.AltaPorCif).HasConversion<string>().HasMaxLength(30);

        // Una por Tenant TCE: dos primeros cambios que se cruzan dejan pasar uno solo.
        builder.HasIndex(c => c.TenantId).IsUnique().HasDatabaseName("IX_ConfiguracionesInboundTenant_TenantId");

        // Cascade y no Restrict, como HistorialVigenciaContratos: la única vía que borra una configuración es la retirada de
        // un Tenant de demostración (RetiradaTenantDemoService). Borrar el padre no edita el historial: el runtime sigue sin
        // UPDATE ni DELETE sobre las dos tablas.
        builder.HasMany(c => c.Historial)
            .WithOne()
            .HasForeignKey(h => new { h.TenantId, h.ConfiguracionInboundTenantId })
            .HasPrincipalKey(c => new { c.TenantId, c.Id })
            .OnDelete(DeleteBehavior.Cascade);
        builder.Navigation(c => c.Historial).UsePropertyAccessMode(PropertyAccessMode.Field);

        // Filtro global (soft delete + tenant) centralizado en CaeManagerDbContext.OnModelCreating.
    }
}
