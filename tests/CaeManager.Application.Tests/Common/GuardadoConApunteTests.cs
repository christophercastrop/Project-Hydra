using CaeManager.Application.Common.Archivos;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Common;

public class GuardadoConApunteTests
{
    [Fact]
    public async Task No_apunta_una_clave_de_la_carpeta_de_otro_Tenant()
    {
        var almacen = new FileStorageServiceFalso { TenantId = Guid.NewGuid() };
        var registro = new RegistroArchivosPendientesFalso();
        var guardado = new GuardadoConApunte(almacen, new TenantActualFijoFalso(Guid.NewGuid()), registro);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            guardado.GuardarAsync(new MemoryStream([1]), "archivo.pdf", CancellationToken.None));

        registro.Apuntadas.Should().BeEmpty();
    }
}
