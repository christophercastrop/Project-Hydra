using CaeManager.Application.Common;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.DocumentosIa;
using CaeManager.Domain.Empresas;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using CaeManager.IntegrationTests.Arranque;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.IntegrationTests.DocumentosIa;

public class ExtraccionIaCachePorTenantPropietarioTests
{
    private static readonly string Hash = new('a', ExtraccionIaCache.LongitudHash);
    private const string Tipo = "Certificado de prueba";

    [Fact]
    public async Task Con_la_misma_clave_cada_Tenant_propietario_recupera_su_extraccion_y_purga_solo_sus_vinculos()
    {
        await using var arnes = await ArnesDeArranqueRuntime.CrearAsync(datosDePruebaActivos: false);
        var a = await SembrarAsync(arnes.Servicios, """{"valor":"A"}""");
        var b = await SembrarAsync(arnes.Servicios, """{"valor":"B"}""");
        a.Cache.Should().NotBe(b.Cache);
        await ComprobarAsync(arnes.Servicios, a);
        await ComprobarAsync(arnes.Servicios, b);

        using (AmbitoTenantExplicito.Establecer(a.Tenant))
        {
            await using var scope = arnes.Servicios.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
            await new ExtraccionIaCacheRepository(db).PurgarVinculadosADocumentosAsync([a.Documento, b.Documento]);
            await db.SaveChangesAsync();
        }

        using (AmbitoTenantExplicito.Establecer(a.Tenant))
        {
            await using var scope = arnes.Servicios.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
            (await new ExtraccionIaCacheRepository(db).ObtenerAsync(Hash, Tipo)).Should().BeNull();
            (await db.ExtraccionesIaCache.AnyAsync(c => c.Id == a.Cache)).Should().BeFalse();
            (await db.ExtraccionesIaCacheDocumentos.AnyAsync()).Should().BeFalse();
            (await db.Documentos.SingleAsync()).Id.Should().Be(a.Documento);
        }
        await ComprobarAsync(arnes.Servicios, b);
    }

    private sealed record Entrada(Guid Tenant, Guid Documento, Guid Cache, Guid Vinculo, string Json);

    private static async Task<Entrada> SembrarAsync(IServiceProvider servicios, string json)
    {
        var tenant = Guid.NewGuid();
        using var ambito = AmbitoTenantExplicito.Establecer(tenant);
        await using var scope = servicios.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var empresa = new Empresa("Empresa de prueba");
        var tipo = new TipoDocumento(Tipo, 12, true, 1, AmbitoAplicacion.Empresa, RequisitoDocumental.Si);
        db.AddRange(empresa, tipo);
        await db.SaveChangesAsync();

        var documento = Documento.DeEmpresa(empresa.Id, tipo.Id, DiaDeNegocio.Hoy().AddDays(-1), VigenciaDocumento.NoCaduca);
        db.Documentos.Add(documento);
        var repositorio = new ExtraccionIaCacheRepository(db);
        var cache = ExtraccionIaCache.Crear(Hash, Tipo, json);
        repositorio.Agregar(cache);
        await db.SaveChangesAsync();
        var vinculo = await repositorio.VincularDocumentoAsync(cache.Id, documento.Id);
        vinculo.Should().NotBeNull();
        await db.SaveChangesAsync();
        return new(tenant, documento.Id, cache.Id, vinculo!.Id, json);
    }

    private static async Task ComprobarAsync(IServiceProvider servicios, Entrada esperada)
    {
        using var ambito = AmbitoTenantExplicito.Establecer(esperada.Tenant);
        await using var scope = servicios.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var repositorio = new ExtraccionIaCacheRepository(db);
        var cache = await repositorio.ObtenerAsync(Hash, Tipo);
        cache.Should().NotBeNull();
        cache!.Id.Should().Be(esperada.Cache);
        cache.TenantId.Should().Be(esperada.Tenant);
        cache.ExtraccionJson.Should().Be(esperada.Json);
        (await repositorio.ObtenerIdAsync(Hash, Tipo)).Should().Be(esperada.Cache);
        var vinculo = await db.ExtraccionesIaCacheDocumentos.SingleAsync();
        vinculo.Id.Should().Be(esperada.Vinculo);
        vinculo.TenantId.Should().Be(esperada.Tenant);
        vinculo.ExtraccionIaCacheId.Should().Be(esperada.Cache);
        vinculo.DocumentoId.Should().Be(esperada.Documento);
    }
}
