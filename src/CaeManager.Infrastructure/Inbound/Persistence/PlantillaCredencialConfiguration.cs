using CaeManager.Domain.Inbound.AccesoFisico;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public class PlantillaCredencialConfiguration : IEntityTypeConfiguration<PlantillaCredencial>
{
    public void Configure(EntityTypeBuilder<PlantillaCredencial> builder)
    {
        builder.ToTable("PlantillasCredencial", t =>
        {
            // Repite CampoOpcionalCredencial como lista blanca para una escritura que se salte el dominio: un código que no sea
            // uno de los ocho (un dato médico, el motivo de un bloqueo o cualquier otro) no entra. Ampliarla es una migración.
            t.HasCheckConstraint(
                "CK_PlantillasCredencial_SoloCamposPermitidos",
                "\"CamposOpcionales\" <@ ARRAY['Foto', 'EmpresaContratista', 'CentrosAutorizados', 'FechaValidez', " +
                "'DocumentoIdentidadParcial', 'LogotipoCliente', 'TelefonoEmergenciasCentro', 'TextoLibre']::text[]");
            // Repite ColorCarne: un color nuevo es una migración.
            t.HasCheckConstraint(
                "CK_PlantillasCredencial_ColorPermitido",
                "\"Color\" IN ('Azul', 'Petroleo', 'Ciruela', 'Pizarra', 'Vino', 'Cafe')");
            // El texto libre existe, y no está en blanco, si y solo si su campo está activo.
            t.HasCheckConstraint(
                "CK_PlantillasCredencial_TextoLibreCoherente",
                "CASE WHEN 'TextoLibre' = ANY (\"CamposOpcionales\") THEN \"TextoLibre\" IS NOT NULL AND btrim(\"TextoLibre\") <> '' ELSE \"TextoLibre\" IS NULL END");
        });
        builder.HasKey(p => p.Id);

        builder.Property<List<string>>("_camposOpcionales")
            .HasColumnName(nameof(PlantillaCredencial.CamposOpcionales))
            .HasColumnType("text[]")
            .IsRequired();
        builder.Ignore(p => p.CamposOpcionales);
        builder.Property(p => p.TextoLibre).HasMaxLength(PlantillaCredencial.LongitudMaximaTextoLibre);
        // El valor por omisión de la base cubre las altas de la ranura anterior, que no conoce la columna.
        builder.Property(p => p.Color).HasConversion<string>().HasMaxLength(16).HasDefaultValue(ColorCarne.Azul)
            .HasSentinel(ColorCarne.Azul);

        // Una por Tenant TCE: dos altas que se cruzan dejan pasar una sola (el comando responde el conflicto).
        builder.HasIndex(p => p.TenantId).IsUnique().HasDatabaseName("IX_PlantillasCredencial_TenantId");

        // ActualizadaPorUsuarioId vive en Identity, sin FK (como RegistradoPorUsuarioId en RegistroAcceso).
        // Filtro global de tenant centralizado en CaeManagerDbContext.OnModelCreating.
    }
}
