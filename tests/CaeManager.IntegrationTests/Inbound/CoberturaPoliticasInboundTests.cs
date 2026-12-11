using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.IntegrationTests.Tenants;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound;

/// <summary>
/// Lo único de la cobertura RLS que es propio de Inbound. Que toda tabla con Tenant tenga RLS, FORCE y
/// <c>aislamiento_tenant</c> con la forma probada bajo runtime, y que el catálogo base de Plataforma no tenga RLS ni
/// <c>TenantId</c> y el runtime solo lo lea, lo prueba ya <see cref="CoberturaRlsDelModeloTests"/> para el modelo entero;
/// aquí no se repite. Lo que ese inventario no ve es una tabla sin ninguna columna de Tenant, sin <c>UsuarioId</c> y sin FK
/// a una tabla con Tenant: para él es global y no le pide nada. En Inbound eso solo es legítimo para el catálogo base de
/// Plataforma, así que toda tabla configurada en <c>CaeManager.Infrastructure.Inbound.*</c> lleva <c>TenantId</c> o está en
/// <see cref="CoberturaRlsDelModeloTests.CatalogoBaseDePlataformaSinRls"/> con su motivo, donde se le comprueba que sigue
/// sin RLS y que el runtime solo la lee.
/// </summary>
public class CoberturaPoliticasInboundTests
{
    /// <summary>
    /// Tablas de las configuraciones de EF de <c>CaeManager.Infrastructure.Inbound.*</c>, con si llevan <c>TenantId</c>.
    /// También la usa <see cref="AutorizacionesLectura.RespuestasSinAutorizacionInboundTests"/> para saber qué tablas contar.
    /// </summary>
    internal static Dictionary<string, bool> TablasConTenant(CaeManagerDbContext contexto) =>
        typeof(CaeManagerDbContext).Assembly.GetTypes()
            .Where(t => t.Namespace?.StartsWith("CaeManager.Infrastructure.Inbound.", StringComparison.Ordinal) == true)
            .SelectMany(t => t.GetInterfaces())
            .Where(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEntityTypeConfiguration<>))
            .Select(i => contexto.Model.FindEntityType(i.GenericTypeArguments[0])
                ?? throw new InvalidOperationException($"Configuración Inbound fuera del modelo: {i}"))
            .ToDictionary(e => e.GetTableName()!, e => e.FindProperty("TenantId") is not null);

    [Fact]
    public async Task Toda_tabla_Inbound_lleva_TenantId_o_es_del_catalogo_base_de_Plataforma()
    {
        // Solo el modelo de EF: no hace falta una base migrada ni abrir conexión.
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql("Host=modelo-sin-conexion").Options;
        await using var contexto = new CaeManagerDbContext(
            opciones, new EphemeralDataProtectionProvider(), new TenantActualAmbiental());
        var tablas = TablasConTenant(contexto);

        tablas.Should().Contain(t => t.Value, "control positivo: el barrido ve las tablas Inbound con TenantId");
        tablas.Where(t => !t.Value).Should().NotBeEmpty(
            "control positivo: el barrido ve también las tablas Inbound sin TenantId (hoy, las del catálogo base)");
        tablas.Where(t => !t.Value).Select(t => t.Key)
            .Except(CoberturaRlsDelModeloTests.CatalogoBaseDePlataformaSinRls.Keys)
            .Should().BeEmpty(
                "una tabla Inbound sin TenantId queda fuera del inventario de {0}; o lleva TenantId o se clasifica, con su " +
                "motivo, en {0}.{1}", nameof(CoberturaRlsDelModeloTests), nameof(CoberturaRlsDelModeloTests.CatalogoBaseDePlataformaSinRls));
    }
}
