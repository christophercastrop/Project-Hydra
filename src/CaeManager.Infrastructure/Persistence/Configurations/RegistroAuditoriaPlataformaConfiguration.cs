using CaeManager.Domain.Plataforma;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CaeManager.Infrastructure.Persistence.Configurations;

public class RegistroAuditoriaPlataformaConfiguration : IEntityTypeConfiguration<RegistroAuditoriaPlataforma>
{
    public void Configure(EntityTypeBuilder<RegistroAuditoriaPlataforma> builder)
    {
        // Las mismas reglas que el agregado, también para lo que no pasa por el dominio (SQL directo,
        // siembras, migraciones futuras), como CK_IncidentesSeguridadSospechados_Senal. El motivo necesita
        // un carácter que no sea espacio en blanco, como string.Trim(): btrim solo quitaría espacios.
        builder.ToTable("RegistrosAuditoriaPlataforma", t =>
        {
            t.HasCheckConstraint("CK_RegistrosAuditoriaPlataforma_Accion",
                "\"Accion\" IN ('RotacionClaveFirmaCredenciales', 'RotacionEmergenciaClaveFirmaCredenciales')");
            t.HasCheckConstraint("CK_RegistrosAuditoriaPlataforma_MotivoInformado",
                "\"Motivo\" ~ '[^[:space:]]'");
        });
        builder.HasKey(r => r.Id);

        builder.Property(r => r.FechaUtc).IsRequired();
        builder.Property(r => r.ActorUsuarioId).IsRequired();
        builder.Property(r => r.Accion).IsRequired().HasConversion<string>().HasMaxLength(60);
        builder.Property(r => r.Motivo).IsRequired().HasMaxLength(RegistroAuditoriaPlataforma.LongitudMaximaMotivo);
        builder.Property(r => r.SegundoFactorVerificado).IsRequired();
        builder.Property(r => r.Detalle).HasMaxLength(RegistroAuditoriaPlataforma.LongitudMaximaDetalle);

        // La consulta que importa: «qué se hizo, y quién, en orden», por acción o por Actor real.
        builder.HasIndex(r => new { r.Accion, r.FechaUtc });
        builder.HasIndex(r => new { r.ActorUsuarioId, r.FechaUtc });

        // Sin HasQueryFilter: plano de Plataforma, no pertenece a un Tenant.
    }
}
