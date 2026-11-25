using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.ContratosAcceso;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public class ParticipacionContratoAccesoConfiguration : IEntityTypeConfiguration<ParticipacionContratoAcceso>
{
    public void Configure(EntityTypeBuilder<ParticipacionContratoAcceso> builder)
    {
        // La base respalda las invariantes de ContratoAcceso.Crear, AnadirParticipacion y RetirarParticipacion, igual que
        // los CHECK de ContratosAcceso.
        builder.ToTable("ParticipacionesContratoAcceso", t =>
        {
            t.HasCheckConstraint(
                "CK_ParticipacionesContratoAcceso_ContratistaDistintaDelCliente",
                $"\"{nameof(ParticipacionContratoAcceso.ClienteEmpresarialId)}\" <> \"{nameof(ParticipacionContratoAcceso.EmpresaContratistaId)}\"");
            t.HasCheckConstraint(
                "CK_ParticipacionesContratoAcceso_Estado",
                ContratoAccesoConfiguration.EnValoresDe<EstadoParticipacionContrato>(nameof(ParticipacionContratoAcceso.Estado)));
            // Retirada si y solo si tiene fecha de retirada, y entonces también quién y cuándo la retiró.
            t.HasCheckConstraint(
                "CK_ParticipacionesContratoAcceso_RetiradaCoherente",
                $"(\"{nameof(ParticipacionContratoAcceso.Estado)}\" = '{nameof(EstadoParticipacionContrato.Retirada)}') " +
                $"= (\"{nameof(ParticipacionContratoAcceso.FechaRetirada)}\" IS NOT NULL) " +
                $"AND (\"{nameof(ParticipacionContratoAcceso.FechaRetirada)}\" IS NULL) = (\"{nameof(ParticipacionContratoAcceso.RetiradaPorUsuarioId)}\" IS NULL) " +
                $"AND (\"{nameof(ParticipacionContratoAcceso.FechaRetirada)}\" IS NULL) = (\"{nameof(ParticipacionContratoAcceso.RetiradaEnUtc)}\" IS NULL)");
            t.HasCheckConstraint(
                "CK_ParticipacionesContratoAcceso_RetiradaNoAnteriorAlAlta",
                $"\"{nameof(ParticipacionContratoAcceso.FechaRetirada)}\" IS NULL " +
                $"OR \"{nameof(ParticipacionContratoAcceso.FechaRetirada)}\" >= \"{nameof(ParticipacionContratoAcceso.FechaAlta)}\"");
        });
        builder.HasKey(p => p.Id);

        // Texto, como el estado del contrato.
        builder.Property(p => p.Estado).HasConversion<string>().HasMaxLength(30);

        // Una sola participación sin retirar por Empresa contratista y contrato. Una Empresa contratista retirada puede
        // volver con otra fila. El índice no cuenta las filas eliminadas, igual que el filtro global.
        builder.HasIndex(p => new { p.TenantId, p.ContratoAccesoId, p.EmpresaContratistaId })
            .IsUnique()
            .HasFilter($"\"{nameof(ParticipacionContratoAcceso.FechaRetirada)}\" IS NULL AND NOT \"{nameof(ParticipacionContratoAcceso.EstaEliminado)}\"")
            .HasDatabaseName("UX_ParticipacionesContratoAcceso_ContratistaSinRetirar");

        // Para las lecturas por Empresa contratista (AlcanceEmpresasContratistas, en la parte 2 de IN-44).
        builder.HasIndex(p => new { p.TenantId, p.EmpresaContratistaId });

        // La Empresa contratista es una Empresa del mismo Tenant propietario.
        builder.HasOne<Empresa>().WithMany()
            .HasForeignKey(p => new { p.TenantId, p.EmpresaContratistaId })
            .HasPrincipalKey(e => new { e.TenantId, e.Id })
            .OnDelete(DeleteBehavior.Restrict);

        // La FK compuesta hacia el contrato está en ContratoAccesoConfiguration. El filtro global de soft delete y Tenant
        // está centralizado en CaeManagerDbContext.OnModelCreating.
    }
}
