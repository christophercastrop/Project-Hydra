using AngleSharp.Dom;
using Bunit;
using CaeManager.Application.Plataforma.Queries.ObtenerAccesosSoporteTalveg;
using CaeManager.Application.Tenants.Queries.ObtenerActividadSoporte;
using CaeManager.Domain.Plataforma;
using CaeManager.Domain.Soporte;
using CaeManager.Web.Features.Delegaciones.Pages;
using FluentAssertions;
using Microsoft.AspNetCore.Components.Web;

namespace CaeManager.Web.Tests;

/// <summary>
/// El cajón de actividad de soporte, en sus dos vías de lectura (delegación y
/// Sesión Privilegiada): un fallo al leer no se presenta como ausencia de
/// actividad.
/// </summary>
public partial class DelegacionesGen2Tests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Si_falla_la_lectura_de_actividad_el_cajon_lo_dice_y_Reintentar_la_vuelve_a_pedir(bool porSesion)
    {
        var fallar = true;
        var (cut, mediador) = await RenderizarConActividadAsync(porSesion, accesos: 1, _ => fallar
            ? throw new InvalidOperationException("sin base de datos")
            : [new ActividadSoporteDto(Guid.NewGuid(), null, TipoActividadSoporte.Navegacion, "/documentos", DateTime.UtcNow)]);

        await BotonesDeActividad(cut)[0].ClickAsync(new MouseEventArgs());

        CajonDeActividad(cut).TextContent.Should()
            .Contain("No pudimos cargar la actividad registrada")
            .And.NotContain("Sin actividad registrada");

        fallar = false;
        await CajonDeActividad(cut).QuerySelectorAll("button")
            .Single(b => b.TextContent.Trim() == "Reintentar").ClickAsync(new MouseEventArgs());

        var consultas = mediador.Enviadas.Select(x => x.Peticion).OfType<ObtenerActividadSoporteQuery>().ToList();
        consultas.Should().HaveCount(2);
        consultas[1].Should().Be(consultas[0], "se vuelve a pedir la misma visita por la misma vía");
        CajonDeActividad(cut).TextContent.Should()
            .Contain("/documentos")
            .And.NotContain("No pudimos cargar la actividad registrada");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Una_lectura_sin_actividad_se_sigue_presentando_como_vacia(bool porSesion)
    {
        var (cut, _) = await RenderizarConActividadAsync(porSesion, accesos: 1, _ => []);

        await BotonesDeActividad(cut)[0].ClickAsync(new MouseEventArgs());

        CajonDeActividad(cut).TextContent.Should()
            .Contain("Sin actividad registrada")
            .And.NotContain("No pudimos cargar la actividad registrada");
    }

    /// <summary>
    /// El primer fallo llega cuando ya se ve otra lectura: la de la misma visita
    /// pedida de nuevo, o la de otra Sesión Privilegiada.
    /// </summary>
    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(true, 1)]
    public async Task Un_fallo_tardio_de_una_lectura_anterior_no_cambia_el_cajon(bool porSesion, int segundoBoton)
    {
        var retenida = new TaskCompletionSource();
        var llamadas = 0;
        var (cut, mediador) = await RenderizarConActividadAsync(porSesion, accesos: 2, _ => []);
        mediador.EsperaActividad = _ => ++llamadas == 1 ? retenida.Task : Task.CompletedTask;

        var primera = BotonesDeActividad(cut)[0].ClickAsync(new MouseEventArgs());
        await BotonesDeActividad(cut)[segundoBoton].ClickAsync(new MouseEventArgs());
        CajonDeActividad(cut).TextContent.Should().Contain("Sin actividad registrada", "control positivo: la segunda ya respondió");

        retenida.SetException(new InvalidOperationException("sin base de datos"));
        await primera;

        CajonDeActividad(cut).TextContent.Should()
            .Contain("Sin actividad registrada")
            .And.NotContain("No pudimos cargar la actividad registrada");
    }

    /// <summary>
    /// La respuesta de una lectura anterior llega, sin fallo y vacía, cuando el
    /// cajón ya muestra las filas de la misma visita pedida de nuevo.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Una_respuesta_tardia_y_vacia_no_borra_las_filas_de_la_ultima_lectura(bool porSesion)
    {
        var retenida = new TaskCompletionSource();
        var llamadas = 0;
        var respuestas = 0;
        // La primera respuesta que sale es la de la segunda lectura: la primera sigue retenida.
        var (cut, mediador) = await RenderizarConActividadAsync(porSesion, accesos: 1, _ => ++respuestas == 1
            ? [new ActividadSoporteDto(Guid.NewGuid(), null, TipoActividadSoporte.Navegacion, "/documentos", DateTime.UtcNow)]
            : []);
        mediador.EsperaActividad = _ => ++llamadas == 1 ? retenida.Task : Task.CompletedTask;

        var primera = BotonesDeActividad(cut)[0].ClickAsync(new MouseEventArgs());
        await BotonesDeActividad(cut)[0].ClickAsync(new MouseEventArgs());
        CajonDeActividad(cut).TextContent.Should().Contain("/documentos", "control positivo: la segunda ya pintó sus filas");

        retenida.SetResult();
        await primera;

        respuestas.Should().Be(2, "control positivo: la primera también respondió");
        CajonDeActividad(cut).TextContent.Should()
            .Contain("/documentos")
            .And.NotContain("Sin actividad registrada");
    }

    private async Task<(IRenderedComponent<Delegaciones> Cut, Mediador Mediador)> RenderizarConActividadAsync(
        bool porSesion, int accesos, Func<ObtenerActividadSoporteQuery, IReadOnlyList<ActividadSoporteDto>> actividad)
    {
        var ahora = DateTime.UtcNow;
        _configurarMediador = m =>
        {
            m.Actividad = actividad;
            if (porSesion)
                m.AccesosSoporteTalveg = Enumerable.Range(0, accesos)
                    .Select(_ => new AccesoSoporteTalvegDto(Guid.NewGuid(), CapacidadPrivilegio.SoporteLectura, "Prueba", "TCK-42",
                        ahora.AddMinutes(-5), ahora.AddHours(1), null, EstadoAccesoSoporteTalveg.Abierto))
                    .ToList();
        };

        var (cut, mediador, _) = porSesion
            ? await RenderizarAsync(esAdministradorPlataforma: false)
            : await RenderizarAsync(Delegacion(soporte: true));
        return (cut, mediador);
    }

    private static List<IElement> BotonesDeActividad(IRenderedComponent<Delegaciones> cut) =>
        cut.FindAll("button").Where(b => b.TextContent.Trim() == "Ver actividad registrada").ToList();

    private static IElement CajonDeActividad(IRenderedComponent<Delegaciones> cut) => cut.Find(".drawer-cuerpo");
}
