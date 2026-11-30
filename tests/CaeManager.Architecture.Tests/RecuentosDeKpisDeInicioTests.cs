using CaeManager.Application.Dashboard.Queries;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Sin conexión, sobre el modelo real de PostgreSQL: los dos recuentos de Trabajadores y los dos de Visitas de los KPI de
/// Inicio se traducen cada par a una sola sentencia, con el filtro de Tenant del modelo dentro. El número de sentencias
/// emitidas contra PostgreSQL real lo mide <c>RecuentosDeKpisDeInicioBajoRlsTests</c> en la suite de integración.
/// </summary>
public class RecuentosDeKpisDeInicioTests
{
    [Fact]
    public void Los_dos_recuentos_de_Trabajadores_salen_de_una_sola_sentencia_con_el_filtro_de_Tenant()
    {
        using var contexto = CrearContextoSinConexion();
        var ids = new List<Guid> { Guid.NewGuid() };

        var sql = ObtenerKpisDashboardQueryHandler.RecuentoDeTrabajadores(
            contexto.Trabajadores.TagWith(ObtenerKpisDashboardQueryHandler.EtiquetaRecuentoTrabajadores).Where(t => ids.Contains(t.Id)),
            new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc)).ToQueryString();

        UnaSolaSentencia(sql, "\"Trabajadores\"", ObtenerKpisDashboardQueryHandler.EtiquetaRecuentoTrabajadores);
        sql.Should().Contain("\"CreadoEnUtc\"", "el recuento de nuevos este mes va en la misma sentencia");
    }

    [Fact]
    public void Los_dos_recuentos_de_Visitas_salen_de_una_sola_sentencia_con_el_filtro_de_Tenant()
    {
        using var contexto = CrearContextoSinConexion();
        var hoy = new DateOnly(2026, 11, 30);
        var activas = contexto.Visitas.TagWith(ObtenerKpisDashboardQueryHandler.EtiquetaRecuentoVisitas)
            .Where(v => !v.EstaCancelada && v.FechaFin >= hoy);

        var sql = ObtenerKpisDashboardQueryHandler.RecuentoDeVisitas(activas, hoy.AddDays(2)).ToQueryString();

        UnaSolaSentencia(sql, "\"Visitas\"", ObtenerKpisDashboardQueryHandler.EtiquetaRecuentoVisitas);
        sql.Should().Contain("\"EstaCancelada\"").And.Contain("\"FechaInicio\"", "programadas y urgentes van en la misma sentencia");
    }

    private static void UnaSolaSentencia(string sql, string tabla, string etiqueta)
    {
        sql.Should().Contain("-- " + etiqueta, "la etiqueta identifica la sentencia en los tests de integración");
        sql.Should().Contain(tabla).And.Contain("\"TenantId\"", "el filtro de Tenant del modelo sigue dentro de la sentencia agregada");
        sql.Trim().TrimEnd(';').Should().NotContain(";", "los dos recuentos van en una sola sentencia");
        CuantasVeces(sql.ToLowerInvariant(), "count(").Should().Be(2, "dos recuentos en la misma fila agregada");
    }

    private static int CuantasVeces(string texto, string patron)
    {
        var veces = 0;
        for (var i = texto.IndexOf(patron, StringComparison.Ordinal); i >= 0; i = texto.IndexOf(patron, i + patron.Length, StringComparison.Ordinal))
            veces++;
        return veces;
    }

    private static CaeManagerDbContext CrearContextoSinConexion()
    {
        var tenantActual = new TenantActualAmbiental { TenantId = Guid.NewGuid() };
        var options = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql("Host=localhost;Database=solo-para-construir-el-modelo;Username=x;Password=x")
            .Options;

        return new CaeManagerDbContext(options, new EphemeralDataProtectionProvider(), tenantActual);
    }
}
