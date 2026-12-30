using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Persistence;

public partial class CaeManagerDbContext : IDisponibilidadDevolucionCertificado
{
    // Proyecciones de solo lectura del catálogo de PostgreSQL, sin tablas gestionadas por EF.
    private sealed class EsquemaPostgres
    {
        public uint Oid { get; init; }
        public string Nombre { get; init; } = null!;
    }

    private sealed class TablaPostgres
    {
        public uint Oid { get; init; }
        public uint Esquema { get; init; }
        public string Nombre { get; init; } = null!;
    }

    private sealed class DisparadorPostgres
    {
        public uint Tabla { get; init; }
        public string Nombre { get; init; } = null!;
        public string Estado { get; init; } = null!;
    }

    private static void MapearCatalogoDeDisparadores(ModelBuilder builder)
    {
        var esquema = builder.Entity<EsquemaPostgres>().HasNoKey().ToView("pg_namespace", "pg_catalog");
        esquema.Property(e => e.Oid).HasColumnName("oid");
        esquema.Property(e => e.Nombre).HasColumnName("nspname");

        var tabla = builder.Entity<TablaPostgres>().HasNoKey().ToView("pg_class", "pg_catalog");
        tabla.Property(t => t.Oid).HasColumnName("oid");
        tabla.Property(t => t.Esquema).HasColumnName("relnamespace");
        tabla.Property(t => t.Nombre).HasColumnName("relname");

        var disparador = builder.Entity<DisparadorPostgres>().HasNoKey().ToView("pg_trigger", "pg_catalog");
        disparador.Property(d => d.Tabla).HasColumnName("tgrelid");
        disparador.Property(d => d.Nombre).HasColumnName("tgname");
        disparador.Property(d => d.Estado).HasColumnName("tgenabled");
    }

    // AbreEscrituraCertificadosInbound retira el disparador y su Down lo repone.
    // O y A se ejecutan en la sesión ordinaria.
    // Una tabla ausente no equivale a escritura abierta. No se conserva el resultado entre lecturas.
    Task<bool> IDisponibilidadDevolucionCertificado.EstaAbiertaAsync(CancellationToken cancellationToken) =>
        (from tabla in Set<TablaPostgres>()
         join esquema in Set<EsquemaPostgres>() on tabla.Esquema equals esquema.Oid
         where esquema.Nombre == "public" && tabla.Nombre == "EvidenciasInbound"
             && !Set<DisparadorPostgres>().Any(d => d.Tabla == tabla.Oid && d.Nombre == "TR_EvidenciasInbound_04"
                 && (d.Estado == "O" || d.Estado == "A"))
         select tabla.Oid).AnyAsync(cancellationToken);
}
