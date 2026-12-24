using CaeManager.Application.Reclamaciones;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Features.Comunicaciones;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>«Reclamar documentación» de las filas marcadas, con y sin escritura (<see cref="RecorridoReclamarSeleccion"/>).</summary>
public partial class TrabajadoresListaGen2Tests
{
    [Theory]
    [InlineData(Roles.GestorCae, true)]
    [InlineData(Roles.Consulta, false)]
    public async Task Reclamar_documentacion_de_las_filas_marcadas_solo_con_escritura(string rol, bool conEscritura)
    {
        ComunicacionesServicios.Registrar(Services);
        this.ConRolDeEscritura(rol);
        var trabajador = Trabajador("Ana", "Gil Soto");
        var mediador = new MediatorFalso { Almacen = { trabajador } };
        var cut = Renderizar(mediador);

        await RecorridoReclamarSeleccion.ComprobarAsync(
            cut, Services.GetRequiredService<NavigationManager>(), r => mediador.Retener = r, mediador.Enviadas,
            OrigenSeleccionReclamacion.Trabajadores, trabajador.Dto.Id, "Ana Gil Soto", conEscritura);
    }
}