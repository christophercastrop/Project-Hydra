using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.ContratosAcceso;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public class ParticipacionContratoAccesoConfiguration : IEntityTypeConfiguration<ParticipacionContratoAcceso>
{
    public void Configure(EntityTypeBuilder<ParticipacionContratoAcceso> builder)
    {
        // La base respalda parte de las invariantes de ContratoAcceso.Crear, AnadirParticipacion, RetirarParticipacion y
        // AnularParticipacion, igual que los CHECK de ContratosAcceso; el resto, en el comentario de la entidad.
        builder.ToTable("ParticipacionesContratoAcceso", t =>
        {
            t.HasCheckConstraint(
                "CK_ParticipacionesContratoAcceso_ContratistaDistintaDelCliente",
                $"\"{nameof(ParticipacionContratoAcceso.ClienteEmpresarialId)}\" <> \"{nameof(ParticipacionContratoAcceso.EmpresaContratistaId)}\"");
            t.HasCheckConstraint(
                "CK_ParticipacionesContratoAcceso_Estado",
                ContratoAccesoConfiguration.EnValoresDe<EstadoParticipacionContrato>(nameof(ParticipacionContratoAcceso.Estado)));
            t.HasCheckConstraint(
                "CK_ParticipacionesContratoAcceso_ReingresoCoherente",
                """("TratamientoReingreso" IS NULL) = ("ReingresoPorUsuarioId" IS NULL) AND ("TratamientoReingreso" IS NULL) = ("ReingresoEnUtc" IS NULL)""");
            t.HasCheckConstraint(
                "CK_ParticipacionesContratoAcceso_CorteCoherente",
                """
                (("TratamientoCorte" IS NULL AND "CorteRequisitosEnUtc" IS NULL
                  AND ("TratamientoReingreso" IS NULL OR "TratamientoReingreso" = 'Conservar'))
                 OR ("TratamientoCorte" IN ('Rechazar', 'Limpiar') AND "CorteRequisitosEnUtc" IS NOT NULL
                     AND ("TratamientoReingreso" = 'Conservar'
                          OR ("TratamientoReingreso" = "TratamientoCorte" AND "ReingresoEnUtc" = "CorteRequisitosEnUtc")))) IS TRUE
                """.ReplaceLineEndings("\n"));
            // Solo una Retirada tiene fecha de retirada. Una Retirada o una Anulada registra quién y cuándo la sacó; una
            // Activa, no.
            t.HasCheckConstraint(
                "CK_ParticipacionesContratoAcceso_RetiradaCoherente",
                $"(\"{nameof(ParticipacionContratoAcceso.Estado)}\" = '{nameof(EstadoParticipacionContrato.Retirada)}') " +
                $"= (\"{nameof(ParticipacionContratoAcceso.FechaRetirada)}\" IS NOT NULL) " +
                $"AND (\"{nameof(ParticipacionContratoAcceso.Estado)}\" = '{nameof(EstadoParticipacionContrato.Activa)}') = (\"{nameof(ParticipacionContratoAcceso.RetiradaPorUsuarioId)}\" IS NULL) " +
                $"AND (\"{nameof(ParticipacionContratoAcceso.Estado)}\" = '{nameof(EstadoParticipacionContrato.Activa)}') = (\"{nameof(ParticipacionContratoAcceso.RetiradaEnUtc)}\" IS NULL)");
            t.HasCheckConstraint(
                "CK_ParticipacionesContratoAcceso_RetiradaNoAnteriorAlAlta",
                $"\"{nameof(ParticipacionContratoAcceso.FechaRetirada)}\" IS NULL " +
                $"OR \"{nameof(ParticipacionContratoAcceso.FechaRetirada)}\" >= \"{nameof(ParticipacionContratoAcceso.FechaAlta)}\"");
            // El Tenant de la Empresa contratista nunca es el propietario del contrato, como en ContratosAcceso.
            t.HasCheckConstraint(
                "CK_ParticipacionesContratoAcceso_TenantContratistaAjeno",
                $"\"{nameof(ParticipacionContratoAcceso.TenantContratistaId)}\" IS NULL " +
                $"OR \"{nameof(ParticipacionContratoAcceso.TenantContratistaId)}\" <> \"{nameof(ParticipacionContratoAcceso.TenantId)}\"");
        });
        builder.HasKey(p => p.Id);
        // IN-44, parte 2b2: la participación se descubre por la colección del contrato y pasa a ser principal de una FK
        // compuesta con TenantId (la de RegistrosAcceso). Como en MensajeConfiguration: con el Id generado por defecto, EF
        // clasificaría como Modified la participación nueva de un contrato ya cargado y DetectChanges lanzaría «is part of
        // a key». Con ValueGeneratedNever entra como Added. Lo vigila ClavesForaneasCompuestasConTenantTests.
        builder.Property(p => p.Id).ValueGeneratedNever();

        // IN-44, parte 2c1: el dominio refleja en memoria el Tenant TEC que la base copia del contrato. EF lo manda al
        // insertar (el disparador comprueba que coincide) y nunca al actualizar: ahí lo escribe
        // TR_ContratosAcceso_CopiaTenantContratista, y una orden de EF que llegara antes que la del contrato la rechazaría
        // el disparador de la participación. El INSERT sí depende del orden: un comando que vincule un contrato ya guardado y
        // le añada una participación de su Empresa contratista en el mismo SaveChanges tiene que guardar antes el vínculo
        // (el vínculo y el alta adicional se hacen en comandos separados).
        builder.Property(p => p.TenantContratistaId).Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Ignore);

        // Texto, como el estado del contrato.
        builder.Property(p => p.Estado).HasConversion<string>().HasMaxLength(30);
        builder.Property(p => p.TratamientoReingreso).HasConversion<string>().HasMaxLength(20);
        builder.Property(p => p.TratamientoCorte).HasConversion<string>().HasMaxLength(20);

        // Una sola participación activa por Empresa contratista y contrato. Una Empresa contratista retirada o anulada puede
        // volver con otra fila. El índice no cuenta las filas eliminadas, igual que el filtro global.
        builder.HasIndex(p => new { p.TenantId, p.ContratoAccesoId, p.EmpresaContratistaId })
            .IsUnique()
            .HasFilter($"\"{nameof(ParticipacionContratoAcceso.Estado)}\" = '{nameof(EstadoParticipacionContrato.Activa)}' " +
                $"AND NOT \"{nameof(ParticipacionContratoAcceso.EstaEliminado)}\"")
            .HasDatabaseName("UX_ParticipacionesContratoAcceso_ContratistaActiva");

        // Para las lecturas por Empresa contratista (AlcanceEmpresasContratistas, en la parte 2 de IN-44).
        builder.HasIndex(p => new { p.TenantId, p.EmpresaContratistaId });

        builder.HasOne<ParticipacionContratoAcceso>().WithMany()
            .HasForeignKey(p => new { p.TenantId, p.ContratoAccesoId, p.ParticipacionPadreId })
            .HasPrincipalKey(p => new { p.TenantId, p.ContratoAccesoId, p.Id })
            .OnDelete(DeleteBehavior.Restrict);

        // La Empresa contratista es una Empresa del mismo Tenant propietario.
        builder.HasOne<Empresa>().WithMany()
            .HasForeignKey(p => new { p.TenantId, p.EmpresaContratistaId })
            .HasPrincipalKey(e => new { e.TenantId, e.Id })
            .OnDelete(DeleteBehavior.Restrict);

        // La FK compuesta hacia el contrato está en ContratoAccesoConfiguration. El filtro global de soft delete y Tenant
        // está centralizado en CaeManagerDbContext.OnModelCreating.
    }
}
