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

    private static IReadOnlyList<AngleSharp.Dom.IElement> CambiosSinCargar(IRenderedComponent<Trabajadores> cut) =>
        cut.FindAll(".banda-accion:has([data-testid=cambios-sin-cargar])");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task El_aviso_que_no_se_pudo_comprobar_se_dice_y_el_siguiente_lo_intenta_de_nuevo(bool cancelacionAjena)
    {
        var circuito = await CircuitoFrescuraDePrueba.RegistrarAsync(this);
        var mediador = new MediatorFalso { Almacen = { Trabajador("Ana", "Primera") } };
        var cut = Renderizar(mediador);
        cut.WaitForAssertion(() => cut.FindAll(".enlace-nombre-fila").Should().ContainSingle());
        CambiosSinCargar(cut).Should().BeEmpty();

        (circuito.Alcance.FallaCancelando, circuito.Alcance.Falla) = (cancelacionAjena, true);
        mediador.Almacen.Add(Trabajador("Berta", "Segunda"));
        circuito.Publicar(2);
        cut.WaitForAssertion(() => CambiosSinCargar(cut).Should().ContainSingle(), CircuitoFrescuraDePrueba.EsperaPositiva);
        cut.FindAll(".enlace-nombre-fila").Should().ContainSingle();
        await Task.Delay(TimeSpan.FromSeconds(1.5));
        circuito.Alcance.Invalidaciones.Should().Be(1, "nadie reintenta por su cuenta");

        circuito.Alcance.Falla = false;
        circuito.Publicar(3);
        cut.WaitForAssertion(() =>
        {
            cut.FindAll(".enlace-nombre-fila").Should().HaveCount(2);
            CambiosSinCargar(cut).Should().BeEmpty();
        }, CircuitoFrescuraDePrueba.EsperaPositiva);
    }

    [Fact]
    public async Task Si_falla_la_relectura_se_dice_y_Actualizar_la_completa()
    {
        var circuito = await CircuitoFrescuraDePrueba.RegistrarAsync(this);
        var mediador = new MediatorFalso { Almacen = { Trabajador("Ana", "Primera") } };
        var cut = Renderizar(mediador);
        cut.WaitForAssertion(() => cut.FindAll(".enlace-nombre-fila").Should().ContainSingle());
        mediador.Retener = p => p is ObtenerTrabajadoresQuery ? throw new InvalidOperationException("Fallo provocado por el test.") : null;
        mediador.Almacen.Add(Trabajador("Berta", "Segunda"));

        circuito.Publicar(2);
        cut.WaitForAssertion(() => CambiosSinCargar(cut).Should().ContainSingle(), CircuitoFrescuraDePrueba.EsperaPositiva);
        cut.FindAll(".enlace-nombre-fila").Should().ContainSingle("la lista que se veía se queda");

        mediador.Retener = null;
        await CambiosSinCargar(cut).Single().QuerySelector("button")!.ClickAsync(new());
        cut.WaitForAssertion(() =>
        {
            cut.FindAll(".enlace-nombre-fila").Should().HaveCount(2);
            CambiosSinCargar(cut).Should().BeEmpty();
        }, CircuitoFrescuraDePrueba.EsperaPositiva);
        circuito.Alcance.Invalidaciones.Should().Be(2, "«Actualizar» también comprueba el acceso");
    }

    [Fact]
    public async Task Un_aviso_que_llega_durante_una_relectura_que_falla_se_relee_al_terminar()
    {
        var circuito = await CircuitoFrescuraDePrueba.RegistrarAsync(this);
        var mediador = new MediatorFalso { Almacen = { Trabajador("Ana", "Primera") } };
        var cut = Renderizar(mediador);
        cut.WaitForAssertion(() => cut.FindAll(".enlace-nombre-fila").Should().ContainSingle());
        var (enVuelo, iniciada) = RetenerLaLista(mediador);

        circuito.Publicar(2);
        await iniciada.WaitAsync(CircuitoFrescuraDePrueba.EsperaPositiva);
        mediador.Retener = null;
        mediador.Almacen.Add(Trabajador("Berta", "Segunda"));
        circuito.Publicar(3);
        await Task.Delay(CircuitoFrescuraDePrueba.EsperaNegativa);
        circuito.Alcance.Invalidaciones.Should().Be(1, "el segundo espera a que termine el primero");
        circuito.Cache.AvisosRecibidos.Should().Be(2);

        enVuelo.SetException(new InvalidOperationException("Fallo provocado por el test."));
        SpinWait.SpinUntil(() => circuito.Alcance.Invalidaciones == 2, CircuitoFrescuraDePrueba.EsperaPositiva).Should().BeTrue();
        cut.WaitForAssertion(() =>
        {
            cut.FindAll(".enlace-nombre-fila").Should().HaveCount(2);
            CambiosSinCargar(cut).Should().BeEmpty();
        }, CircuitoFrescuraDePrueba.EsperaPositiva);
    }

    [Fact]
    public async Task Al_retirarse_la_seleccion_lo_pendiente_de_la_anterior_se_descarta()
    {
        var circuito = await CircuitoFrescuraDePrueba.RegistrarAsync(this);
        var mediador = new MediatorFalso { Almacen = { Trabajador("Ana", "Primera") } };
        var cut = Renderizar(mediador);
        cut.WaitForAssertion(() => cut.FindAll(".enlace-nombre-fila").Should().ContainSingle());
        var (enVuelo, iniciada) = RetenerLaLista(mediador);
        circuito.Publicar(2);
        await iniciada.WaitAsync(CircuitoFrescuraDePrueba.EsperaPositiva);
        mediador.Retener = null;
        circuito.Publicar(3);
        await Task.Delay(CircuitoFrescuraDePrueba.EsperaNegativa);

        Seleccion.Retirar();
        enVuelo.SetException(new InvalidOperationException("Fallo provocado por el test."));

        await Task.Delay(CircuitoFrescuraDePrueba.EsperaNegativa);
        circuito.Alcance.Invalidaciones.Should().Be(1, "el aviso que esperaba era de la organización anterior");
        CambiosSinCargar(cut).Should().BeEmpty("el fallo también");
    }

    [Fact]
    public async Task Una_carga_pedida_por_la_persona_retira_el_mensaje()
    {
        var circuito = await CircuitoFrescuraDePrueba.RegistrarAsync(this);
        var cut = Renderizar(new MediatorFalso { Almacen = { Trabajador("Ana", "Primera") } });
        cut.WaitForAssertion(() => cut.FindAll(".enlace-nombre-fila").Should().ContainSingle());
        circuito.Alcance.Falla = true;
        circuito.Publicar(2);
        cut.WaitForAssertion(() => CambiosSinCargar(cut).Should().ContainSingle(), CircuitoFrescuraDePrueba.EsperaPositiva);

        await cut.InvokeAsync(() => (Task)typeof(Trabajadores).GetMethod("CargarListaAsync",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(cut.Instance, [false])!);

        CambiosSinCargar(cut).Should().BeEmpty();
    }

    [Fact]
    public async Task Al_retirarse_la_seleccion_se_retira_el_mensaje_que_ya_se_veia()
    {
        var circuito = await CircuitoFrescuraDePrueba.RegistrarAsync(this);
        var cut = Renderizar(new MediatorFalso { Almacen = { Trabajador("Ana", "Primera") } });
        cut.WaitForAssertion(() => cut.FindAll(".enlace-nombre-fila").Should().ContainSingle());
        circuito.Alcance.Falla = true;
        circuito.Publicar(2);
        cut.WaitForAssertion(() => CambiosSinCargar(cut).Should().ContainSingle(), CircuitoFrescuraDePrueba.EsperaPositiva);

        Seleccion.Retirar();

        cut.WaitForAssertion(() => CambiosSinCargar(cut).Should().BeEmpty());
        await CierreDePagina.CerrarPaginaAsync(cut, this);
        Seleccion.OyentesDeLaRetirada.Should().Be(0);
    }

    private static (TaskCompletionSource<object> EnVuelo, Task Iniciada) RetenerLaLista(MediatorFalso mediador)
    {
        var enVuelo = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        var iniciada = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        mediador.Retener = p =>
        {
            if (p is not ObtenerTrabajadoresQuery) return null;
            iniciada.TrySetResult();
            return enVuelo.Task;
        };
        return (enVuelo, iniciada.Task);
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
