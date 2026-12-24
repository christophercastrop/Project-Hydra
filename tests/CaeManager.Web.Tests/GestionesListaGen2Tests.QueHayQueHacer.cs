using Bunit;
using CaeManager.Application.Comunicaciones.Queries.ObtenerQueHayQueHacer;
using FluentAssertions;
using Microsoft.AspNetCore.Components.Web;

namespace CaeManager.Web.Tests;

/// <summary>«Qué hay que hacer» en la vista rápida: se pide por la Gestión abierta y se relee al completarla.</summary>
public partial class GestionesListaGen2Tests
{
    [Fact]
    public async Task La_vista_rapida_dice_que_hay_que_hacer_y_lo_relee_al_completar_la_Gestion()
    {
        var gestion = Gestion("Nuria Salas Ortiz", centro: "Centro Logístico Sur", documento: "Reconocimiento médico");
        var mediador = new MediatorFalso { Almacen = { gestion } };
        mediador.TareasPorGestion[gestion.Id] =
        [
            new(TipoTareaPorHacer.CompletarGestion,
                new FuenteTareaPorHacer(OrigenTareaPorHacer.Gestion, gestion.Id, new DateOnly(2026, 8, 14), gestion.CentroNombre),
                gestion.CentroId, gestion.CentroNombre, gestion.TrabajadorId, gestion.TrabajadorNombre,
                gestion.TipoDocumentoId, gestion.TipoDocumentoNombre)
        ];
        var cut = Renderizar(mediador);

        await NombreEnLaFila(cut, "Nuria Salas Ortiz").ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => cut.Find("aside.vista-rapida-gestion [data-tarea] strong").TextContent
            .Should().Be("Completar la Gestión de «Reconocimiento médico» para Nuria Salas Ortiz"));
        mediador.Enviadas.OfType<ObtenerQueHayQueHacerQuery>().Should()
            .Equal(new ObtenerQueHayQueHacerQuery(GestionId: gestion.Id));

        mediador.TareasPorGestion[gestion.Id] = [];
        await BotonDeLaVistaRapida(cut, "Marcar completada").ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => cut.FindAll("aside.vista-rapida-gestion [data-sin-tareas]").Should().ContainSingle());
        mediador.Enviadas.OfType<ObtenerQueHayQueHacerQuery>().Should().HaveCount(2);
    }
}
