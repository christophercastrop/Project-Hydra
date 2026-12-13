using System.Text.Json;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Inbound.Configuracion;
using CaeManager.Domain.Tenants;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public sealed class ReglaAvisoTenantInboundConfiguration : IEntityTypeConfiguration<ReglaAvisoTenantInbound>
{
    public void Configure(EntityTypeBuilder<ReglaAvisoTenantInbound> builder)
    {
        builder.ToTable("ReglasAvisoInbound", t =>
        {
            t.HasCheckConstraint("CK_ReglasAvisoInbound_Configuracion",
                """
                "Revision" > 0 AND NOT ("Retirada" AND ("DeSerie" OR "Activa"))
                AND ("PorCorreo" OR "AlIniciarSesion")
                AND char_length("Nombre") <= 200 AND char_length("Asunto") <= 200 AND char_length("Cuerpo") <= 4000
                AND "Nombre" COLLATE "C" !~ U&'[\0001-\001F\007F-\009F]'
                AND "Asunto" COLLATE "C" !~ U&'[\0001-\001F\007F-\009F]'
                AND "Cuerpo" COLLATE "C" !~ U&'[\0001-\0008\000B\000C\000E-\001F\007F-\009F]'
                AND "Nombre" COLLATE "C" ~ U&'[^ \00A0\1680\2000-\200A\2028\2029\202F\205F\3000]'
                AND "Asunto" COLLATE "C" ~ U&'[^ \00A0\1680\2000-\200A\2028\2029\202F\205F\3000]'
                AND "Cuerpo" COLLATE "C" ~ U&'[^ \0009\000A\000D\00A0\1680\2000-\200A\2028\2029\202F\205F\3000]'
                """.ReplaceLineEndings("\n"));
            t.HasCheckConstraint("CK_ReglasAvisoInbound_Serie",
                """
                NOT "DeSerie" OR (
                    ("Disparador" = 'Vencimiento' AND "Nombre" IN ('Vencimiento a 30 días', 'Vencimiento a 15 días', 'Vencimiento a 7 días'))
                    OR ("Disparador" = 'EstadoDelRequerimiento' AND "Nombre" = 'Rechazo inmediato')
                    OR ("Disparador" = 'ResumenPeriodico' AND "Nombre" = 'Resumen semanal'))
                """.ReplaceLineEndings("\n"));
            t.HasCheckConstraint("CK_ReglasAvisoInbound_Pauta",
                """
                "RepetirCadaDias" BETWEEN 0 AND 30 AND "DiasUmbral" BETWEEN 0 AND 90
                AND ("Disparador" = 'Vencimiento' OR "DiasUmbral" = 0)
                AND ("Disparador" IN ('Vencimiento', 'EstadoDelRequerimiento') OR "RepetirCadaDias" = 0)
                AND (("Disparador" = 'ResumenPeriodico') = ("DiaResumen" IS NOT NULL))
                AND ("DiaResumen" IS NULL OR "DiaResumen" BETWEEN 1 AND 5)
                AND (("Disparador" IN ('Vencimiento', 'DocumentoNuevo', 'ResumenPeriodico') AND cardinality("Estados") = 0)
                    OR ("Disparador" = 'EstadoDelRequerimiento' AND cardinality("Estados") BETWEEN 1 AND 4
                        AND "Estados" = array_remove(ARRAY[
                            CASE WHEN 2 = ANY("Estados") THEN 2 END, CASE WHEN 3 = ANY("Estados") THEN 3 END,
                            CASE WHEN 4 = ANY("Estados") THEN 4 END, CASE WHEN 5 = ANY("Estados") THEN 5 END], NULL)
                        AND ("RepetirCadaDias" > 0 OR ("DeSerie" AND "Estados" = ARRAY[2,4]))))
                """.ReplaceLineEndings("\n"));
        });
        builder.HasKey(r => r.Id);
        builder.Property(r => r.Disparador).HasConversion<string>().HasMaxLength(30);
        builder.Property(r => r.Estados).HasField("_estados").HasColumnType("integer[]").IsRequired();
        builder.Property(r => r.Revision).IsConcurrencyToken();
        builder.Property(r => r.TodosLosCentros).IsRequired();
        builder.Property(r => r.Nombre).HasColumnType("text").HasMaxLength(200);
        builder.Property(r => r.Asunto).HasColumnType("text").HasMaxLength(200);
        builder.Property(r => r.Cuerpo).HasColumnType("text").HasMaxLength(4000);
        builder.HasIndex(r => new { r.TenantId, r.Nombre }).IsUnique().HasFilter("\"DeSerie\"")
            .HasDatabaseName("UX_ReglasAvisoInbound_Serie");
        builder.HasOne<Tenant>().WithMany().HasForeignKey(r => r.TenantId).OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class ReglaAvisoCentroInboundConfiguration : IEntityTypeConfiguration<ReglaAvisoCentroInbound>
{
    public void Configure(EntityTypeBuilder<ReglaAvisoCentroInbound> builder)
    {
        builder.ToTable("ReglasAvisoCentrosInbound");
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Id).ValueGeneratedNever();
        builder.Property(c => c.CreadoEl).ValueGeneratedOnAdd().Metadata.SetBeforeSaveBehavior(PropertySaveBehavior.Ignore);
        builder.HasIndex(c => new { c.TenantId, c.ReglaId, c.CentroId }).IsUnique()
            .HasDatabaseName("UX_ReglasAvisoCentrosInbound_Unico");
        builder.HasIndex(c => new { c.TenantId, c.CentroId });
        builder.HasOne<ReglaAvisoTenantInbound>().WithMany(r => r.Centros)
            .HasForeignKey(c => new { c.TenantId, c.ReglaId }).HasPrincipalKey(r => new { r.TenantId, r.Id })
            .OnDelete(DeleteBehavior.Cascade).HasConstraintName("FK_ReglasAvisoCentrosInbound_Regla");
        builder.HasOne<Centro>().WithMany()
            .HasForeignKey(c => new { c.TenantId, c.CentroId }).HasPrincipalKey(c => new { c.TenantId, c.Id })
            .OnDelete(DeleteBehavior.Restrict).HasConstraintName("FK_ReglasAvisoCentrosInbound_Centro");
    }
}

public sealed class GrupoDestinoAvisoInboundConfiguration : IEntityTypeConfiguration<GrupoDestinoAvisoInbound>
{
    public void Configure(EntityTypeBuilder<GrupoDestinoAvisoInbound> builder)
    {
        builder.ToTable("GruposDestinoAvisoInbound", t =>
            t.HasCheckConstraint("CK_GruposDestinoAvisoInbound_Interno", "\"Destino\" = 'GestoresCaeInternos'"));
        builder.HasKey(g => g.Id);
        builder.Property(g => g.PrimeraPasadaIntentada).IsConcurrencyToken();
        builder.Property(g => g.HuellaReglasCompletadas).HasMaxLength(64).IsConcurrencyToken();
        builder.Property(g => g.UltimaPasadaCompletada).IsConcurrencyToken();
        builder.HasIndex(g => new { g.TenantId, g.Destino }).IsUnique()
            .HasDatabaseName("UX_GruposDestinoAvisoInbound_Destino");
        builder.HasOne<Tenant>().WithMany().HasForeignKey(g => g.TenantId).OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class AvisoProgramadoInboundConfiguration : IEntityTypeConfiguration<AvisoProgramadoInbound>
{
    public void Configure(EntityTypeBuilder<AvisoProgramadoInbound> builder)
    {
        builder.ToTable("AvisosProgramados", t =>
        {
            t.HasCheckConstraint("CK_AvisosProgramados_Hecho",
                """
                ("HechoId" IS NULL OR "HechoId" <> '00000000-0000-0000-0000-000000000000')
                AND ("ToleranciaHasta" IS NULL OR ("HechoId" IS NOT NULL AND "ToleranciaHasta" >= "DiaPrevisto"))
                """.ReplaceLineEndings("\n"));
            t.HasCheckConstraint("CK_AvisosProgramados_Entrega",
                """
                "Intentos" >= 0 AND ("Estado" IN ('Pendiente', 'Descartado') OR ("Intentos" > 0 AND "Estado" IN ('EnCurso', 'Entregado')))
                AND (("Estado" = 'EnCurso') = ("ReservadoEnUtc" IS NOT NULL))
                AND (("Estado" = 'Entregado') = ("EntregadoEnUtc" IS NOT NULL))
                AND ("RevisionProgramada" IS NULL OR "RevisionProgramada" > 0)
                AND (("Estado" = 'Descartado') = ("MotivoDescarte" IS NOT NULL))
                AND ("MotivoDescarte" IS NULL OR "MotivoDescarte" IN ('RevisionCambiada', 'SinDestinatarios'))
                """.ReplaceLineEndings("\n"));
        });
        builder.HasKey(a => a.Id);
        builder.Property(a => a.PautaProgramada).HasColumnType("jsonb").HasConversion(
            p => JsonSerializer.Serialize(p, (JsonSerializerOptions?)null),
            json => JsonSerializer.Deserialize<PautaProgramadaInbound>(json, (JsonSerializerOptions?)null));
        builder.Property(a => a.Estado).HasConversion<string>().HasMaxLength(20).IsConcurrencyToken();
        builder.Property(a => a.Intentos).IsConcurrencyToken();
        builder.Property(a => a.MotivoDescarte).HasConversion<string>().HasMaxLength(30);
        builder.HasOne<ReglaAvisoTenantInbound>().WithMany()
            .HasForeignKey(a => new { a.TenantId, a.ReglaId }).HasPrincipalKey(r => new { r.TenantId, r.Id })
            .OnDelete(DeleteBehavior.Cascade).HasConstraintName("FK_AvisosProgramados_Regla");
        builder.HasOne<GrupoDestinoAvisoInbound>().WithMany()
            .HasForeignKey(a => new { a.TenantId, a.GrupoDestinoId }).HasPrincipalKey(g => new { g.TenantId, g.Id })
            .OnDelete(DeleteBehavior.Cascade).HasConstraintName("FK_AvisosProgramados_Grupo");
        // El resumen también es único aunque no tenga HechoId.
        builder.HasIndex(a => new { a.TenantId, a.GrupoDestinoId, a.ReglaId, a.HechoId, a.DiaPrevisto })
            .IsUnique().AreNullsDistinct(false).HasDatabaseName("UX_AvisosProgramados_Ocurrencia")
            .HasFilter("\"MotivoDescarte\" IS DISTINCT FROM 'RevisionCambiada'");
        builder.HasIndex(a => new { a.TenantId, a.DiaPrevisto }).HasFilter("\"Estado\" <> 'Entregado'");
    }
}

public sealed class EntregaAvisoInboundConfiguration : IEntityTypeConfiguration<EntregaAvisoInbound>
{
    public void Configure(EntityTypeBuilder<EntregaAvisoInbound> builder)
    {
        builder.ToTable("EntregasAvisoInbound", t =>
            t.HasCheckConstraint("CK_EntregasAvisoInbound_Resultado",
                """
                "Canal" IN ('Correo', 'InicioSesion')
                AND (("Estado" = 'Pendiente' AND "Intento" IS NULL AND "FinalizadaEnUtc" IS NULL AND "MotivoDescarte" IS NULL)
                    OR ("FinalizadaEnUtc" IS NOT NULL AND "Intento" IS NOT NULL AND (
                        ("Estado" = 'Entregado' AND "Intento" > 0 AND "MotivoDescarte" IS NULL)
                        OR ("Estado" = 'Descartado' AND "MotivoDescarte" IS NOT NULL AND (
                            ("Intento" >= 0 AND "MotivoDescarte" = 'RevisionCambiada')
                            OR ("Intento" > 0 AND "MotivoDescarte" IN ('DestinatarioNoVigente', 'HechoNoVigente', 'CanalNoVigente')))))))
                """.ReplaceLineEndings("\n")));
        builder.HasKey(e => e.Id);
        builder.Property(e => e.Id).ValueGeneratedNever();
        builder.Property(e => e.Canal).HasConversion<string>().HasMaxLength(20);
        builder.Property(e => e.Estado).HasConversion<string>().HasMaxLength(20).IsConcurrencyToken()
            .HasDefaultValue(EstadoEntregaAvisoInbound.Pendiente).HasSentinel(EstadoEntregaAvisoInbound.Pendiente)
            .Metadata.SetBeforeSaveBehavior(PropertySaveBehavior.Ignore);
        builder.Property(e => e.Intento).Metadata.SetBeforeSaveBehavior(PropertySaveBehavior.Ignore);
        builder.Property(e => e.FinalizadaEnUtc).Metadata.SetBeforeSaveBehavior(PropertySaveBehavior.Ignore);
        builder.Property(e => e.MotivoDescarte).HasConversion<string>().HasMaxLength(30)
            .Metadata.SetBeforeSaveBehavior(PropertySaveBehavior.Ignore);
        builder.HasIndex(e => new { e.TenantId, e.AvisoId, e.UsuarioId, e.Canal }).IsUnique()
            .HasDatabaseName("UX_EntregasAvisoInbound_Destinatario");
        builder.HasOne<AvisoProgramadoInbound>().WithMany(a => a.Entregas)
            .HasForeignKey(e => new { e.TenantId, e.AvisoId }).HasPrincipalKey(a => new { a.TenantId, a.Id })
            .OnDelete(DeleteBehavior.Cascade).HasConstraintName("FK_EntregasAvisoInbound_Aviso");
    }
}
