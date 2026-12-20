using Bunit;
using CaeManager.Application.Trabajadores.Queries.ObtenerTrabajadores;
using CaeManager.Web.Features.Trabajadores.Pages;
using FluentAssertions;

namespace CaeManager.Web.Tests;

public partial class TrabajadoresListaGen2Tests
{
    [Fact]
    public async Task Un_cambio_de_estado_tras_perder_el_acceso_retira_al_Trabajador_de_la_lista()
    {
        var circuito = await CircuitoFrescuraDePrueba.RegistrarAsync(this);
        var mediador = new MediatorFalso { Almacen = { Trabajador("Ana", "Retirada") } };
        // La consulta lee el alcance memoizado en el circuito: sin descartarlo, seguiría devolviendo al Trabajador.
        mediador.Retener = p =>
        {
            if (p is ObtenerTrabajadoresQuery && !circuito.Alcance.Visible) mediador.Almacen.Clear();
            return null;
        };
        var cut = Renderizar(mediador);
        cut.WaitForAssertion(() => cut.FindAll(".enlace-nombre-fila").Should().ContainSingle());

        circuito.Alcance.Revocado = true;
        circuito.Publicar(2);

        cut.WaitForAssertion(() => cut.FindAll(".enlace-nombre-fila").Should().BeEmpty(), CircuitoFrescuraDePrueba.EsperaPositiva);
    }

    [Fact]
    public async Task Si_no_se_puede_comprobar_el_acceso_un_cambio_de_estado_no_relee_la_lista()
    {
        var circuito = await CircuitoFrescuraDePrueba.RegistrarAsync(this);
        var mediador = new MediatorFalso { Almacen = { Trabajador("Ana", "Conservada") } };
        var cut = Renderizar(mediador);
        cut.WaitForAssertion(() => cut.FindAll(".enlace-nombre-fila").Should().ContainSingle());
        var lecturas = mediador.Enviadas.OfType<ObtenerTrabajadoresQuery>().Count();

        circuito.Alcance.Falla = true;
        circuito.Publicar(2);

        // Sin WaitForAssertion: solo vuelve a mirar cuando la página repinta, y aquí no repinta.
        SpinWait.SpinUntil(() => circuito.Alcance.Invalidaciones == 1, CircuitoFrescuraDePrueba.EsperaPositiva).Should().BeTrue();
        await Task.Delay(CircuitoFrescuraDePrueba.EsperaNegativa);
        mediador.Enviadas.OfType<ObtenerTrabajadoresQuery>().Should().HaveCount(lecturas);
        cut.FindAll(".enlace-nombre-fila").Should().ContainSingle();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task El_aviso_que_no_se_pudo_comprobar_se_relee_al_recuperarse_sin_otro_aviso(bool cancelacionAjena)
    {
        var circuito = await CircuitoFrescuraDePrueba.RegistrarAsync(this);
        var mediador = new MediatorFalso { Almacen = { Trabajador("Ana", "Primera") } };
        var cut = Renderizar(mediador);
        cut.WaitForAssertion(() => cut.FindAll(".enlace-nombre-fila").Should().ContainSingle());

        (circuito.Alcance.FallaCancelando, circuito.Alcance.Falla) = (cancelacionAjena, true);
        mediador.Almacen.Add(Trabajador("Berta", "Segunda"));
        circuito.Publicar(2);
        SpinWait.SpinUntil(() => circuito.Alcance.Invalidaciones == 1, CircuitoFrescuraDePrueba.EsperaPositiva).Should().BeTrue();
        cut.FindAll(".enlace-nombre-fila").Should().ContainSingle();

        circuito.Alcance.Falla = false;
        cut.WaitForAssertion(() => cut.FindAll(".enlace-nombre-fila").Should().HaveCount(2), TimeSpan.FromSeconds(15));
    }

    [Fact]
    public async Task Cerrada_la_pagina_no_se_sigue_reintentando()
    {
        var circuito = await CircuitoFrescuraDePrueba.RegistrarAsync(this);
        var cut = Renderizar(new MediatorFalso { Almacen = { Trabajador("Ana", "Primera") } });
        cut.WaitForAssertion(() => cut.FindAll(".enlace-nombre-fila").Should().ContainSingle());
        circuito.Alcance.Falla = true;
        circuito.Publicar(2);
        SpinWait.SpinUntil(() => circuito.Alcance.Invalidaciones == 1, CircuitoFrescuraDePrueba.EsperaPositiva).Should().BeTrue();

        await CierreDePagina.CerrarPaginaAsync(cut, this);

        await Task.Delay(TimeSpan.FromSeconds(1.5));
        circuito.Alcance.Invalidaciones.Should().Be(1, "el primer reintento es al segundo");
    }

    [Fact]
    public async Task Frescura_no_pide_datos_sin_Empresa_elegida_ni_mientras_se_resuelve()
    {
        var circuito = await CircuitoFrescuraDePrueba.RegistrarAsync(this);
        var mediador = ConCartera(origenGestionado: false);
        var puerta = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        mediador.RetenerAutorizados = puerta.Task;
        Registrar(mediador, "trabajadores");
        var cut = Render<Trabajadores>();
        cut.WaitForAssertion(() => mediador.Enviadas.OfType<CaeManager.Application.Tenants.Queries.ObtenerClientesAutorizados.ObtenerClientesAutorizadosQuery>().Should().ContainSingle());
        try
        {
            circuito.Publicar(2);
            await Task.Delay(CircuitoFrescuraDePrueba.EsperaNegativa);
            circuito.Cache.AvisosRecibidos.Should().Be(1);
            mediador.Enviadas.OfType<ObtenerTrabajadoresQuery>().Should().BeEmpty("la Empresa todavía se está resolviendo");
            cut.FindAll(".lista-filas-acordeon").Should().BeEmpty();
        }
        finally
        {
            puerta.TrySetResult();
        }
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Selecciona una empresa de tu cartera"));
        circuito.Publicar(3);
        await Task.Delay(CircuitoFrescuraDePrueba.EsperaNegativa);
        circuito.Cache.AvisosRecibidos.Should().Be(2);
        mediador.Enviadas.OfType<ObtenerTrabajadoresQuery>().Should().BeEmpty("no hay Empresa elegida");
        cut.FindAll(".lista-filas-acordeon").Should().BeEmpty();
    }

    [Fact]
    public async Task Frescura_conserva_la_lista_buena_si_falla_la_relectura_del_aviso()
    {
        var circuito = await CircuitoFrescuraDePrueba.RegistrarAsync(this);
        var mediador = new MediatorFalso { Almacen = { Trabajador("Ana", "Conservada") } };
        var cut = Renderizar(mediador);
        cut.WaitForAssertion(() => cut.FindAll(".enlace-nombre-fila").Should().ContainSingle());
        var nombres = cut.FindAll(".enlace-nombre-fila").Select(e => e.TextContent).ToArray();
        var lecturas = mediador.Enviadas.OfType<ObtenerTrabajadoresQuery>().Count();
        var fallo = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        var iniciada = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        mediador.Retener = p =>
        {
            if (p is not ObtenerTrabajadoresQuery) return null;
            iniciada.TrySetResult();
            return fallo.Task;
        };
        circuito.Publicar(2);
        await iniciada.Task.WaitAsync(CircuitoFrescuraDePrueba.EsperaPositiva);
        mediador.Enviadas.OfType<ObtenerTrabajadoresQuery>().Should().HaveCount(lecturas + 1);
        fallo.SetException(new InvalidOperationException("Fallo de relectura provocado por el test."));
        await Task.Delay(CircuitoFrescuraDePrueba.EsperaNegativa);
        circuito.Cache.AvisosRecibidos.Should().Be(1);
        cut.FindAll(".enlace-nombre-fila").Select(e => e.TextContent).Should().Equal(nombres);
        cut.Markup.Should().NotContain("No pudimos cargar");
        cut.FindComponents<CaeManager.Web.Components.DesignSystem.EstadoVacio>().Should().BeEmpty();
        cut.Markup.Should().NotContain("aria-busy=\"true\"");
    }
}
