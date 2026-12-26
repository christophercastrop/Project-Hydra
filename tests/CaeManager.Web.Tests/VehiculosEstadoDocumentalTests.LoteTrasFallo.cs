using AngleSharp.Dom;
using Bunit;
using CaeManager.Application.Vehiculos.Commands.EliminarVehiculos;
using CaeManager.Application.Vehiculos.Queries.ObtenerVehiculos;
using CaeManager.Web.Components.DesignSystem;
using FluentAssertions;
using Microsoft.AspNetCore.Components.Web;

namespace CaeManager.Web.Tests;

/// <summary>El lote solo actúa sobre filas de la pregunta vigente: ni mientras se lee otra lista ni si su lectura falla.</summary>
public partial class VehiculosEstadoDocumentalTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Al_pedir_otra_lista_se_suelta_la_seleccion_y_su_confirmacion_tambien_si_la_lectura_falla(bool conDialogoAbierto)
    {
        var lectura = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var mediador = new MediadorFalso
        {
            Almacen = { Vehiculo("Camión grúa"), Vehiculo("Furgoneta") },
            Espera = peticion => peticion is ObtenerVehiculosQuery { Busqueda: not null } ? lectura.Task : Task.CompletedTask,
        };
        var cut = Renderizar(mediador);
        await AlternarSeleccionMultiple(cut);
        await MarcarAsync(cut, "Camión grúa");
        if (conDialogoAbierto)
        {
            await cut.Find(".barra-acciones-lote").QuerySelectorAll("button")
                .Single(b => b.TextContent.Trim() == "Eliminar seleccionados").ClickAsync(new MouseEventArgs());
            cut.FindComponents<DialogoConfirmacion>().Should().Contain(d => d.Instance.Visible, "control: la confirmación está abierta");
        }

        var busqueda = cut.InvokeAsync(() => cut.FindComponent<BarraFiltros>().Instance.BusquedaChanged.InvokeAsync("Furgo"));

        cut.WaitForAssertion(() => cut.FindAll(".barra-acciones-lote").Should().BeEmpty("la lista pedida aún no ha llegado"));
        cut.FindComponents<DialogoConfirmacion>().Should().NotContain(d => d.Instance.Visible);
        lectura.SetException(new InvalidOperationException("Fallo de lectura"));
        await busqueda;

        cut.FindAll(".barra-acciones-lote").Should().BeEmpty();
        cut.FindComponents<DialogoConfirmacion>().Should().NotContain(d => d.Instance.Visible);
        mediador.Enviadas.OfType<EliminarVehiculosCommand>().Should().BeEmpty();
    }
}
