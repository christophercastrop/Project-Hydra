using CaeManager.Domain.Documentos;
using FluentAssertions;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace CaeManager.IntegrationTests;

/// <summary>El modelo y el descubrimiento de migraciones se inspeccionan sin crear una base.</summary>
public class MetadatosDeMigracionesTests
{
    [Fact]
    public void El_modelo_de_la_migracion_de_huella_conserva_los_tres_tokens_de_revision()
    {
        var migracion = new global::CaeManager.Migrations.PostgreSQL.Migrations.VinculaVerificacionOficialAlOriginal();
        var revision = migracion.TargetModel.FindEntityType(typeof(RevisionIaDocumento).FullName!)!;
        revision.FindProperty(nameof(RevisionIaDocumento.Motivo))!.IsConcurrencyToken.Should().BeTrue();
        revision.FindProperty(nameof(RevisionIaDocumento.Resuelta))!.IsConcurrencyToken.Should().BeTrue();
        revision.FindProperty(nameof(RevisionIaDocumento.FechaEmisionDetectada))!.IsConcurrencyToken.Should().BeTrue();
    }

    [Fact]
    public void EF_descubre_todas_las_clases_Migration_del_ensamblado()
    {
        // AddTarifasCliente se saltaba en silencio: es una migración escrita a
        // mano (sin .Designer.cs) y le faltaban los atributos [DbContext] y
        // [Migration], que es donde EF Core lee el identificador. Sin ellos la
        // clase existe, compila y no la aplica nadie — la tabla TarifasCliente
        // no llegaba a crearse nunca y el módulo de Facturación fallaba al
        // usarla. No hay error ni aviso: por eso hace falta este test.
        // Ensamblado de PostgreSQL, no Infrastructure: cada motor tiene su
        // propio juego de migraciones (ver InfrastructureServiceCollectionExtensions).
        var clasesMigracion = typeof(CaeManager.Migrations.PostgreSQL.Migrations.LineaBaseCompactada).Assembly
            .GetTypes()
            .Where(t => typeof(Migration).IsAssignableFrom(t) && t is { IsAbstract: false, IsGenericType: false })
            .Select(t => t.Name)
            .OrderBy(n => n)
            .ToList();

        using var contexto = BaseDatosPostgresDePruebas.ContextoSinConexion();
        var descubiertas = contexto.GetService<IMigrationsAssembly>().Migrations.Values
            .Select(t => t.Name)
            .OrderBy(n => n)
            .ToList();

        clasesMigracion.Should().NotBeEmpty("el ensamblado debe tener migraciones");
        descubiertas.Should().BeEquivalentTo(
            clasesMigracion,
            "toda clase Migration del ensamblado debe ser descubierta por EF; si falta alguna, "
            + "probablemente sea manual y le falten los atributos [DbContext]/[Migration]");
    }
}
