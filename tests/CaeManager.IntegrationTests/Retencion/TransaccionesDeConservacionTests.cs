using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Retencion;

public class TransaccionesDeConservacionTests
{
    [Fact]
    public async Task No_se_bloquean_plazos_ni_se_vinculan_archivos_fuera_de_la_transaccion()
    {
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql().Options;
        await using var db = new CaeManagerDbContext(opciones,
            BaseDatosPostgresDePruebas.ProteccionDePruebas, new TenantActualAmbiental());
        var tenantId = Guid.NewGuid();

        var plazo = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new BloqueoPlazosConservacion(db).BloquearYLeerGeneralAsync(tenantId, default));
        Assert.Contains("transacción", plazo.Message);
        var apunte = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new RegistroArchivosPendientes(db).VincularAsync(tenantId, Guid.NewGuid(), Guid.NewGuid(), "prueba", 1, 1, default));
        Assert.Contains("transacción", apunte.Message);
        Assert.Empty(db.EventosBandejaSalida.Local);
    }
}
