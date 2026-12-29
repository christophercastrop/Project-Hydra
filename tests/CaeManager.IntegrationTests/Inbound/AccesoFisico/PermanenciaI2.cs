using CaeManager.Application.Inbound.AccesoFisico.Informes;
using CaeManager.Domain.Tenants;
using FluentAssertions;

namespace CaeManager.IntegrationTests.Inbound.AccesoFisico;

public partial class BitacoraIngresosBajoRuntimeTests
{
    internal async Task<Type[]> PermanenciaI2Async()
    {
        var x = await EntrarAsync(_tceX, _usuarioX, _a, A(8));
        var y = await EntrarAsync(_tceY, _usuarioY, _y, A(9));
        await SalirAsync(_tceX, _usuarioX, x, A(12));
        await SalirAsync(_tceY, _usuarioY, y, A(10));
        await VerificarAsync(_tceX, _usuarioX, _a, _y, "Nave logística norte", 4);
        await VerificarAsync(_tceY, _usuarioY, _y, _a, "Nave de Y", 1);
        return [typeof(ObtenerInformePermanenciaQuery)];

        async Task VerificarAsync(Tenant tce, Guid usuario, Lugar propio, Lugar ajeno, string nombre, int horas)
        {
            var fuera = await InformarAsync(tce, usuario, new(Dia, Dia, ajeno.Sitio.CentroId));
            fuera.PorCentro.Should().BeEmpty();
            fuera.PorTrabajador.Should().BeEmpty();
            fuera.PorEmpresaContratista.Should().BeEmpty();
            var dentro = await InformarAsync(tce, usuario, new(Dia, Dia, propio.Sitio.CentroId));
            dentro.PorCentro.Should().ContainSingle().Which.Nombre.Should().Be(nombre);
            var todo = await InformarAsync(tce, usuario, new(Dia, Dia));
            todo.PorCentro.Should().ContainSingle().Which.Nombre.Should().Be(nombre);
            todo.PorTrabajador.Should().ContainSingle().Which.Permanencia.Should().Be(TimeSpan.FromHours(horas));
        }
    }
}
