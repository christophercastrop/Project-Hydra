using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

public class CupoSinCotejoDeIdentidadTests
{
    [Fact]
    public async Task La_lectura_que_incluye_Empresas_de_baja_rechaza_el_cotejo_antes_de_consultar()
    {
        // Sin proveedor de base de datos. El contexto debe rechazar la combinación antes de generar SQL.
        await using var contexto = new CaeManagerDbContext(new DbContextOptionsBuilder<CaeManagerDbContext>().Options,
            new EphemeralDataProtectionProvider(), new TenantActualAmbiental { TenantId = Guid.NewGuid() });
        var contratos = (IContratosAccesoQueryContext)contexto;
        var filtro = new FiltroAsignacionesConfirmadas(Guid.NewGuid(), null, null, [Guid.NewGuid()]);

        var error = await Assert.ThrowsAsync<ArgumentException>(() => contratos.ListarConfirmadasPorLoteAsync(
            [filtro], default, cotejarIdentidad: true, conEmpresaDeBaja: true));

        error.ParamName.Should().Be("cotejarIdentidad");
    }
}
