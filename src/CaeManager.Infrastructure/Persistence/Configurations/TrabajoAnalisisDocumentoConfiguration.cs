using CaeManager.Domain.DocumentosIa;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CaeManager.Infrastructure.Persistence.Configurations;

public class TrabajoAnalisisDocumentoConfiguration : IEntityTypeConfiguration<TrabajoAnalisisDocumento>
{
    public void Configure(EntityTypeBuilder<TrabajoAnalisisDocumento> builder)
    {
        builder.ToTable("TrabajosAnalisisDocumento");
        builder.HasKey(t => t.Id);

        builder.Property(t => t.Tipo).IsRequired().HasConversion<string>();
        // Estado e Intentos son testigos de concurrencia del reclamo.
        // Recuperar un trabajo estancado siempre suma un intento, así que un
        // intento antiguo que despierta tarde no puede cerrar lo que otro ya
        // recuperó. Y como cerrar no cambia Intentos pero sí Estado, una
        // recuperación no puede reabrir un trabajo que se acaba de cerrar.
        builder.Property(t => t.Estado).IsRequired().HasConversion<string>().IsConcurrencyToken();
        builder.Property(t => t.Intentos).IsConcurrencyToken();
        builder.Property(t => t.UltimoError).HasMaxLength(TrabajoAnalisisDocumento.LongitudMaximaError);
        builder.Property(t => t.MotivoDescarte).HasMaxLength(TrabajoAnalisisDocumento.LongitudMaximaMotivoDescarte);

        // El procesador pide "el pendiente más antiguo de este tenant" en
        // cada ciclo de sondeo — sin este índice sería un scan completo de la
        // tabla en cuanto acumule historial de trabajos ya completados.
        builder.HasIndex(t => new { t.TenantId, t.Estado, t.CreadoEnUtc });
    }
}
