using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Seed;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.IntegrationTests.Tenants;

/// <summary>El catálogo con el que nace un Tenant, leído de la base: completo, propio y con un solo tipo de salud.</summary>
internal static class CatalogoInicialComprobado
{
    public static async Task ComprobarAsync(CaeManagerDbContext contexto, Guid tenantId)
    {
        var tipos = await contexto.TiposDocumento.IgnoreQueryFilters().AsNoTracking()
            .Include(t => t.Aliases).Where(t => t.TenantId == tenantId).ToListAsync();
        var esperados = TipoDocumentoSeedData.CrearCopiasSinTiposDeSaludSalvoAptitud();

        tipos.Select(t => t.Nombre).Should().BeEquivalentTo(esperados.Select(t => t.Nombre));
        var deSalud = tipos.Where(t => t.RevelaSalud).Should().ContainSingle().Subject;
        deSalud.Id.Should().NotBe(TipoDocumentoSeedData.CertificadoAptitudId, "es una copia propia, no la fila del Tenant inicial");
        deSalud.Nombre.Should().Be("Certificado de aptitud médica");
        deSalud.SoloConclusionAptitud.Should().BeTrue();
        tipos.Sum(t => t.Aliases.Count).Should().Be(esperados.Sum(t => t.Aliases.Count));
        var ids = tipos.Select(t => t.Id).ToHashSet();
        tipos.Where(t => t.SustitutoId is not null).Should().OnlyContain(t => ids.Contains(t.SustitutoId!.Value), "el sustituto es del mismo Tenant");
    }
}
