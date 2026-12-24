using CaeManager.Application.Empresas.Queries.ObtenerEmpresas;
using CaeManager.Application.Reclamaciones;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Features.Comunicaciones;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>«Reclamar documentación» de las filas marcadas, con y sin escritura (<see cref="RecorridoReclamarSeleccion"/>).</summary>
public partial class EmpresasListaGen2Tests
{
    [Theory]
    [InlineData(Roles.GestorCae, true, true)]
    [InlineData(Roles.GestorCae, true, false)]
    [InlineData(Roles.Consulta, false, true)]
    public async Task Reclamar_documentacion_de_las_filas_marcadas_solo_con_escritura(string rol, bool conEscritura, bool conAccion)
    {
        if (conAccion) ComunicacionesServicios.Registrar(Services);
        this.ConRolDeEscritura(rol);
        var fila = Empresa("Refrielectric S.A.");
        var mediador = new MediatorFalso { Almacen = { fila, Empresa("Montajes Ebro S.L.") } };
        var cut = Renderizar(mediador);

        await RecorridoReclamarSeleccion.ComprobarAsync(
            cut, Services.GetRequiredService<NavigationManager>(), r => mediador.Retener = r, mediador.Enviadas,
            OrigenSeleccionReclamacion.Empresas, typeof(ObtenerEmpresasQuery), fila.Id, "Refrielectric S.A.", "Montajes Ebro S.L.", conEscritura, conAccion);
    }
}