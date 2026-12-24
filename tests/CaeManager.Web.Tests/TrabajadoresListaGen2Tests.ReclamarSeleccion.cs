using CaeManager.Application.Reclamaciones;
using CaeManager.Application.Trabajadores.Queries.ObtenerTrabajadores;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Features.Comunicaciones;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>«Reclamar documentación» de las filas marcadas, con y sin escritura (<see cref="RecorridoReclamarSeleccion"/>).</summary>
public partial class TrabajadoresListaGen2Tests
{
    [Theory]
    [InlineData(Roles.GestorCae, true, true)]
    [InlineData(Roles.GestorCae, true, false)]
    [InlineData(Roles.Consulta, false, true)]
    public async Task Reclamar_documentacion_de_las_filas_marcadas_solo_con_escritura(string rol, bool conEscritura, bool conAccion)
    {
        if (conAccion) ComunicacionesServicios.Registrar(Services);
        this.ConRolDeEscritura(rol);
        var trabajador = Trabajador("Ana", "Gil Soto");
        var mediador = new MediatorFalso { Almacen = { trabajador, Trabajador("Luis", "Mora Rey") } };
        var cut = Renderizar(mediador);

        await RecorridoReclamarSeleccion.ComprobarAsync(
            cut, Services.GetRequiredService<NavigationManager>(), r => mediador.Retener = r, mediador.Enviadas,
            OrigenSeleccionReclamacion.Trabajadores, typeof(ObtenerTrabajadoresQuery), trabajador.Dto.Id, "Ana Gil Soto", "Luis Mora Rey", conEscritura, conAccion, seleccionSinEscritura: false);
    }
}