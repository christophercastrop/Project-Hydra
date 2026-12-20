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
        // Estado, Intentos e IniciadoEnUtc son los testigos de concurrencia
        // del reclamo: quien guarda tiene que haber leído el mismo. Sin ellos,
        // un intento antiguo podría cerrar lo que otro ya recuperó, y una
        // recuperación tardía, reabrir un trabajo recién cerrado.
        // IniciadoEnUtc, que cada reclamo renueva, hace falta porque devolver
        // un trabajo al apagarse no suma intento: el reclamo siguiente vuelve
        // a tener el mismo Estado y los mismos Intentos. Npgsql trunca a
        // microsegundos igual al guardar que al comparar, así que el valor en
        // memoria coincide con el de la fila.
        builder.Property(t => t.Estado).IsRequired().HasConversion<string>().IsConcurrencyToken();
        builder.Property(t => t.Intentos).IsConcurrencyToken();
        builder.Property(t => t.IniciadoEnUtc).IsConcurrencyToken();
        builder.Property(t => t.UltimoError).HasMaxLength(TrabajoAnalisisDocumento.LongitudMaximaError);
        builder.Property(t => t.MotivoDescarte).HasMaxLength(TrabajoAnalisisDocumento.LongitudMaximaMotivoDescarte);

        // El procesador pide "el pendiente más antiguo de este tenant" en
        // cada ciclo de sondeo — sin este índice sería un scan completo de la
        // tabla en cuanto acumule historial de trabajos ya completados.
        builder.HasIndex(t => new { t.TenantId, t.Estado, t.CreadoEnUtc });
    }
}
