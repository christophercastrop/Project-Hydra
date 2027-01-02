using CaeManager.Domain.Configuracion;
using CaeManager.Infrastructure.Persistence.Seed;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CaeManager.Infrastructure.Persistence.Configurations;

/// <summary>Fila única por tenant — invariante impuesta en Postgres, no solo por el Id fijo de la semilla del tenant #1.</summary>
public class ParametroSistemaConfiguration : IEntityTypeConfiguration<ParametroSistema>
{
    public void Configure(EntityTypeBuilder<ParametroSistema> builder)
    {
        // R1 de la decisión del 2026-11-18, repetida en la base: el plazo de conservación va de 1 a 5 años.
        // La generación de la política de la extensión (#2294) nace en 0 y solo sube; la base rechaza un valor negativo.
        builder.ToTable("ParametrosSistema", t =>
        {
            t.HasCheckConstraint(
                "CK_ParametrosSistema_AniosRetencionDocumentos", "\"AniosRetencionDocumentos\" BETWEEN 1 AND 5");
            t.HasCheckConstraint(
                "CK_ParametrosSistema_GeneracionPoliticaExtension", "\"GeneracionPoliticaExtension\" >= 0");
            t.HasCheckConstraint(
                "CK_ParametrosSistema_ToleranciaMensualDias", "\"ToleranciaMensualDias\" > 0");
        });
        builder.HasKey(p => p.Id);

        // El Id fijo de la semilla solo protege al tenant #1: cualquier otro
        // tenant siembra su fila con un Id nuevo (ver comentario de TenantId
        // más abajo) y nada en el modelo impedía una segunda fila para el
        // mismo tenant (auditoría Módulo 8).
        builder.HasIndex(p => p.TenantId).IsUnique();

        builder.Property(p => p.ToleranciaMensualDias)
            .HasDefaultValue(ParametroSistema.ToleranciaMensualPorDefecto);
        builder.Property(p => p.MinutosInactividadSesion)
            .HasDefaultValue(ParametroSistema.MinutosInactividadSesionPorDefecto);
        builder.Property(p => p.AniosRetencionDocumentos)
            .HasDefaultValue(CaeManager.Domain.Retencion.PlazoRetencionDocumentos.PorDefecto);

        // La generación de la política de la extensión solo la sube la base (#2294,
        // ParametroSistemaRepository.SubirGeneracionPoliticaExtensionSiAcortaAsync). Guardar la entidad rastreada no la
        // escribe nunca, aunque su copia en memoria sea anterior a una subida: si la escribiera, la bajaría y revivirían
        // las credenciales de la extensión que esa subida dejó vencidas.
        builder.Property(p => p.GeneracionPoliticaExtension)
            .Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Ignore);

        builder.HasData(new
        {
            Id = ParametroSistemaSeedData.IdUnico,
            ToleranciaMensualDias = ParametroSistema.ToleranciaMensualPorDefecto,
            UmbralAmbarDias = ParametroSistemaSeedData.UmbralAmbarDias,
            UmbralRojoDias = ParametroSistemaSeedData.UmbralRojoDias,
            HorasAvisoVisita = ParametroSistemaSeedData.HorasAvisoVisita,
            HorasCriticasVisita = ParametroSistemaSeedData.HorasCriticasVisita,
            HoraInicioJornada = ParametroSistemaSeedData.HoraInicioJornada,
            HoraFinJornada = ParametroSistemaSeedData.HoraFinJornada,
            HorasJornadaMensualGestor = ParametroSistemaSeedData.HorasJornadaMensualGestor,
            MedicionTiempoActiva = ParametroSistemaSeedData.MedicionTiempoActiva,
            SegundosInactividadPausa = ParametroSistemaSeedData.SegundosInactividadPausa,
            ExcluirFueraDeJornadaEnMetricas = ParametroSistemaSeedData.ExcluirFueraDeJornadaEnMetricas,
            MinutosInactividadSesion = ParametroSistema.MinutosInactividadSesionPorDefecto,
            ExigeSegundoFactorTodosLosPerfiles = false,
            AniosRetencionDocumentos = CaeManager.Domain.Retencion.PlazoRetencionDocumentos.PorDefecto,
            GeneracionPoliticaExtension = 0,
            // Un tenant nuevo siembra su propia fila al aprovisionarse (ver
            // Project-Hydra-Negocio/tecnico/docs/MULTITENANCY.md § 7) — esta es la del tenant #1.
            TenantId = TenantSeedData.IdPorDefecto
        });
    }
}
