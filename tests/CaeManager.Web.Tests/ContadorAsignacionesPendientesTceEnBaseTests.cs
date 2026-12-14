using CaeManager.Infrastructure.Inbound.Autorizacion;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Web.Tests;

public class ContadorAsignacionesPendientesTceEnBaseTests
{
    [Fact]
    public void Npgsql_traduce_los_contratos_visibles_y_el_recuento_en_una_sola_sentencia()
    {
        var tenant = new TenantActualAmbiental { TenantId = Guid.NewGuid() };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql("Host=127.0.0.1;Port=1;Database=ninguna;Timeout=1")
            .Options;
        using var contexto = new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), tenant);
        Guid[] cartera = [Guid.NewGuid(), Guid.NewGuid()];
        var centroId = Guid.NewGuid();
        var visibles = contexto.ContratosAcceso
            .Where(c => cartera.Contains(c.ClienteEmpresarialId) && c.CentroId == centroId)
            .Select(c => c.Id);

        var sql = ContadorAsignacionesPendientesTceEnBase.Consulta(visibles).ToQueryString();

        sql.Should().MatchRegex(@"app_inbound_tce_asignaciones_pendientes""?\(array_agg\(");
        sql.Should().Contain("\"ContratosAcceso\"").And.Contain("\"TenantId\"").And.Contain("\"EstaEliminado\"");
        sql.Should().Contain("\"ClienteEmpresarialId\"").And.Contain("\"CentroId\" = @");
        sql.Should().Contain("GROUP BY", "sin contratos visibles no debe formarse ningún grupo");
        sql.Trim().TrimEnd(';').Should().NotContain(";");
    }
}
