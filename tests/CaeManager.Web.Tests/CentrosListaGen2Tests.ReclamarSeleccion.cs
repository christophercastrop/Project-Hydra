using CaeManager.Application.Centros.Queries.ObtenerCentros;
using CaeManager.Application.Reclamaciones;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Features.Comunicaciones;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>«Reclamar documentación» de las filas marcadas, con y sin escritura (<see cref="RecorridoReclamarSeleccion"/>).</summary>
public partial class CentrosListaGen2Tests
{
    [Theory]
    [InlineData(Roles.GestorCae, true, true)]
    [InlineData(Roles.GestorCae, true, false)]
    [InlineData(Roles.Consulta, false, true)]
    public async Task Reclamar_documentacion_de_las_filas_marcadas_solo_con_escritura(string rol, bool conEscritura, bool conAccion)
    {
        if (conAccion) ComunicacionesServicios.Registrar(Services);
        this.ConRolDeEscritura(rol);
        var fila = Centro("Centro Logístico Norte");
        var cut = Renderizar(fila, Centro("Centro Logístico Sur"));
        var mediador = _mediador;

        await RecorridoReclamarSeleccion.ComprobarAsync(
            cut, Services.GetRequiredService<NavigationManager>(), r => mediador.Retener = r, mediador.Enviadas,
            OrigenSeleccionReclamacion.Centros, typeof(ObtenerCentrosQuery), fila.Id, "Centro Logístico Norte", "Centro Logístico Sur", conEscritura, conAccion);
    }
}