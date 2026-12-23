using CaeManager.Domain.Exportacion;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CaeManager.Infrastructure.Persistence.Configurations;

public class SolicitudExportacionCompletaConfiguration : IEntityTypeConfiguration<SolicitudExportacionCompleta>
{
    /// <summary>Filtro del índice único parcial: una sola solicitud viva (Pendiente o EnCurso) por Tenant.</summary>
    public const string FiltroSolicitudViva = "\"Estado\" IN ('Pendiente', 'EnCurso')";

    public void Configure(EntityTypeBuilder<SolicitudExportacionCompleta> builder)
    {
        builder.ToTable("SolicitudesExportacionCompleta");
        builder.HasKey(s => s.Id);

        // El estado es el token de concurrencia optimista (ASVS 4.0.3 V1.11.3 y V11.1.6): cada UPDATE lleva en su WHERE
        // el estado que se leyó, así que una transición sobre un estado que otro proceso ya cambió (p. ej. el
        // generador de un líder anterior contra la Fallida que acaba de confirmar el barrido del nuevo) afecta a cero
        // filas y EF lanza DbUpdateConcurrencyException en vez de sobrescribir. Sin columna nueva.
        // El token no distingue dos EnCurso: un reclamo sin entregar puede renovarse, o devolverse a Pendiente y volver a
        // hacerse (GeneradorExportacionCompletaHostedService). Quien guarda desde EnCurso sin haber recibido el reclamo,
        // el barrido de estancadas, no puede fiarse de lo que leyó antes y vuelve a comprobar su condición con la fila
        // bloqueada. El generador que sí lo recibió no lo necesita: un reclamo entregado no se renueva ni se devuelve.
        builder.Property(s => s.Estado).IsRequired().HasConversion<string>().HasMaxLength(20).IsConcurrencyToken();
        builder.Property(s => s.ContrasenaProtegida).HasMaxLength(1000);
        builder.Property(s => s.UbicacionFichero).HasMaxLength(SolicitudExportacionCompleta.LongitudMaximaUbicacion);
        builder.Property(s => s.MotivoFallo).HasMaxLength(SolicitudExportacionCompleta.LongitudMaximaMotivoFallo);

        // El límite de una cada 24 horas y el sondeo del servicio de fondo leen por Tenant, estado y fecha.
        builder.HasIndex(s => new { s.TenantId, s.Estado, s.SolicitadaEnUtc });

        // Respaldo del candado por Tenant de la solicitud: aunque un camino futuro registrara una solicitud sin
        // tomarlo, la base no admite dos vivas del mismo Tenant.
        builder.HasIndex(s => s.TenantId)
            .IsUnique()
            .HasFilter(FiltroSolicitudViva)
            .HasDatabaseName("IX_SolicitudesExportacionCompleta_TenantId_Viva");
    }
}
