using Bunit;
using CaeManager.Application.Trabajadores.Queries.ObtenerTrabajadores;
using FluentAssertions;
using Microsoft.AspNetCore.Components;

namespace CaeManager.Web.Tests;

public partial class TrabajadoresListaGen2Tests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task El_clic_en_vuelo_solo_sobrevive_al_refresco_silencioso_de_las_mismas_filas(bool cabecera, bool cambiaPagina)
    {
        var ana = Trabajador("Ana", "Moreno");
        var mediador = new MediatorFalso { Almacen = { ana } };
        var cut = Renderizar(mediador);
        await AlternarSeleccionMultiple(cut);
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var fabrica = cut.Instance.GetType().GetMethod("CambioSeleccion", flags)!;
        var clic = (EventCallback<ChangeEventArgs>)fabrica.Invoke(cut.Instance, [cabecera ? null : ana.Dto.Id])!;
        if (cambiaPagina) mediador.Almacen.Add(Trabajador("Bea", "Alonso"));

        var refrescar = cut.Instance.GetType().GetMethod("RepintarPorCambioDeEstadoAsync", flags)!;
        await cut.InvokeAsync(() => (Task)refrescar.Invoke(cut.Instance, null)!);
        FilasDeDatos(cut).Should().HaveCount(cambiaPagina ? 2 : 1);
        await cut.InvokeAsync(() => clic.InvokeAsync(new ChangeEventArgs { Value = true }));

        cut.Find("input[aria-label='Seleccionar a Ana Moreno']").HasAttribute("checked").Should().Be(!cambiaPagina);
    }

    [Fact]
    public async Task Los_cambios_de_la_pagina_anterior_no_marcan_filas_despues_de_terminar_el_filtro()
    {
        var ana = Trabajador("Ana", "Moreno");
        var mediador = new MediatorFalso { Almacen = { Trabajador("Bea", "Alonso"), ana } };
        var cut = Renderizar(mediador);
        await AlternarSeleccionMultiple(cut);

        // bUnit desecha los eventos del DOM anterior al renderizar. Retener los callbacks
        // reproduce la entrega tardía de Blazor Server antes de que el navegador confirme el cambio.
        var fabrica = cut.Instance.GetType().GetMethod("CambioSeleccion",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        EventCallback<ChangeEventArgs> Capturar(Guid? id) =>
            (EventCallback<ChangeEventArgs>)fabrica.Invoke(cut.Instance, [id])!;
        var filaAnterior = Capturar(ana.Dto.Id);
        var paginaAnterior = Capturar(null);
        await cut.InvokeAsync(() => CajaDeBusqueda(cut).Instance.ValorChanged.InvokeAsync("Alonso"));
        FilasDeDatos(cut).Should().ContainSingle();
        cut.Find(".lista-filas-acordeon").GetAttribute("aria-busy").Should().Be("false");

        var marcar = new ChangeEventArgs { Value = true };
        await cut.InvokeAsync(() => filaAnterior.InvokeAsync(marcar));
        cut.FindAll(".barra-acciones-lote").Should().BeEmpty();
        await cut.InvokeAsync(() => paginaAnterior.InvokeAsync(marcar));
        cut.FindAll(".barra-acciones-lote").Should().BeEmpty();
        await cut.Find("input[aria-label='Seleccionar los trabajadores de esta página']").ChangeAsync(marcar);
        cut.Find(".barra-acciones-lote-cantidad").TextContent.Trim().Should().Be("1 seleccionado en esta página");
    }

    [Fact]
    public async Task Mientras_llega_el_filtro_no_se_puede_marcar_ni_la_fila_anterior_ni_toda_la_pagina()
    {
        var mediador = new MediatorFalso { Almacen = { Trabajador("Bea", "Alonso"), Trabajador("Ana", "Moreno") } };
        var cut = Renderizar(mediador);
        await AlternarSeleccionMultiple(cut);
        const string fila = "input[aria-label='Seleccionar a Bea Alonso']";
        const string pagina = "input[aria-label='Seleccionar los trabajadores de esta página']";
        await cut.Find(fila).ChangeAsync(new ChangeEventArgs { Value = true });
        cut.FindAll(".barra-acciones-lote").Should().ContainSingle();
        var respuesta = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        mediador.Retener = p => p is ObtenerTrabajadoresQuery { Busqueda: "Alonso" } ? respuesta.Task : null;

        var carga = cut.InvokeAsync(() => CajaDeBusqueda(cut).Instance.ValorChanged.InvokeAsync("Alonso"));
        try
        {
            cut.WaitForAssertion(() => cut.Find(".lista-filas-acordeon").GetAttribute("aria-busy").Should().Be("true"));
            FilasDeDatos(cut).Should().HaveCount(2);
            cut.FindAll(".barra-acciones-lote").Should().BeEmpty("el cambio de filtro invalida el lote anterior");
            cut.Find(fila).HasAttribute("disabled").Should().BeTrue();
            cut.Find(pagina).HasAttribute("disabled").Should().BeTrue();

            // bUnit permite entregar el cambio enviado justo antes de que el navegador recibiera el disabled.
            await cut.Find(fila).ChangeAsync(new ChangeEventArgs { Value = true });
            cut.FindAll(".barra-acciones-lote").Should().BeEmpty();
            await cut.Find(pagina).ChangeAsync(new ChangeEventArgs { Value = true });
            cut.FindAll(".barra-acciones-lote").Should().BeEmpty();
        }
        finally
        {
            respuesta.SetResult(mediador.Filtrar(UltimaConsulta(mediador)));
            await carga;
        }

        FilasDeDatos(cut).Should().ContainSingle();
        cut.Find(pagina).HasAttribute("disabled").Should().BeFalse();
        cut.Find(fila).HasAttribute("disabled").Should().BeFalse();
        await cut.Find(fila).ChangeAsync(new ChangeEventArgs { Value = true });
        cut.Find(".barra-acciones-lote-cantidad").TextContent.Trim().Should().Be("1 seleccionado en esta página");
        cut.FindAll(".barra-acciones-lote button").Select(b => b.TextContent.Trim()).Should().Contain("Asignar a un centro");
    }
}
