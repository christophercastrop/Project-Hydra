using System.Text.RegularExpressions;
using CaeManager.Architecture.Tests.Soporte;
using FluentAssertions;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Un Tenant dado de alta nace con su catálogo de tipos de documento. Sin él no puede subir ni exigir nada, y la pantalla no lo
/// explica: así nacían todos hasta el 2026-12-19. Una vía de alta nueva de Application que añada un Tenant sin pedir
/// <c>ICatalogoInicialTenant</c> falla aquí, se llame como se llame su repositorio. Cuenta por fichero: no comprueba en qué rama ni bajo qué ámbito se hacen
/// (eso lo prueban los tests de cada alta).
/// </summary>
public class AltasDeTenantConCatalogoInicialTests
{
    [Fact]
    public void Toda_alta_de_Tenant_de_Application_pide_el_catalogo_inicial()
    {
        var altas = FuentesDeSrc.Archivos()
            .Select(a => (Ruta: FuentesDeSrc.Relativa(a).Replace('\\', '/'), Archivo: a))
            .Where(a => a.Ruta.Contains("CaeManager.Application/", StringComparison.Ordinal) && a.Ruta.EndsWith(".cs", StringComparison.Ordinal))
            .Select(a => (a.Ruta, Texto: File.ReadAllText(a.Archivo)))
            .Select(a => (a.Ruta, CreaTenant: Regex.IsMatch(a.Texto, @"\bnew Tenant\("),
                Altas: Regex.Count(a.Texto, @"\b_?tenants?(Repo\w*)?\.Agregar\(", RegexOptions.IgnoreCase),
                Catalogos: Regex.Count(a.Texto, @"\.AgregarAlTenantActivo\(\)")))
            .Where(a => a.CreaTenant || a.Altas > 0)
            .ToList();

        altas.Should().HaveCountGreaterThanOrEqualTo(3, "control positivo: las tres vías de alta conocidas se ven");
        altas.Where(a => a.Catalogos == 0 || a.Altas != a.Catalogos).Select(a => a.Ruta).Should().BeEmpty(
            "cada alta de Tenant añade el catálogo inicial con ICatalogoInicialTenant, junto a ParametroSistema");
    }
}
