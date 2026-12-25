using CaeManager.Application.Centros;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// El generador de documentos filtra por la contratista principal sobre la proyección de
/// <see cref="ContratistaPrincipalDelCentro"/>. Los contextos en memoria aceptan cualquier forma; EF solo traduce el filtro
/// si la proyección usa inicializador y no constructor.
/// </summary>
public class TraduccionContratistaPrincipalDelCentroTests
{
    [Fact]
    public void Filtrar_por_la_contratista_principal_se_traduce_a_SQL()
    {
        var options = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql("Host=localhost;Database=solo-para-construir-el-modelo;Username=x;Password=x")
            .Options;
        using var contexto = new CaeManagerDbContext(
            options, new EphemeralDataProtectionProvider(), new TenantActualAmbiental { TenantId = Guid.NewGuid() });
        var contratistaId = Guid.NewGuid();
        var centroId = Guid.NewGuid();

        var sql = contexto.Centros.Where(c => c.Id == centroId)
            .ConSuContratistaPrincipal(contexto.RelacionesEmpresariales)
            .Where(c => c.ContratistaPrincipalId == contratistaId)
            .ToQueryString();

        sql.Should().Contain("\"RelacionEmpresarialEntradaId\"").And.Contain("\"VigenciaHasta\" IS NULL");
    }
}
