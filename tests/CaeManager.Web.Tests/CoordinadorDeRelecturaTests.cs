using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Bunit;
using CaeManager.Application.Common;
using CaeManager.Web.Components.Layout;
using CaeManager.Web.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CaeManager.Web.Tests;

/// <summary>
/// Lo que un circuito relee sin que la persona lo pida pasa por <see cref="CoordinadorDeRelectura"/>: se relee solo si el alcance
/// recalculado después del aviso es igual o mayor que el que había al pintar.
/// </summary>
public class CoordinadorDeRelecturaTests : BunitContext
{
    private static readonly Guid A = Guid.NewGuid();
    private static readonly Guid B = Guid.NewGuid();
    private static readonly Guid C = Guid.NewGuid();

    private static HuellaDeAlcance Cartera(params Guid[] clientes) =>
        LectorDeHuellaDePrueba.Entera with { SinRecorte = false, TenantEntero = false, Clientes = clientes.ToHashSet() };

    private static HuellaDeAlcance TenantEntero() => Cartera() with { TenantEntero = true };

    // ── Comparación ────────────────────────────────────────────────────────

    public static TheoryData<string, HuellaDeAlcance, HuellaDeAlcance, bool> Comparaciones()
    {
        var entera = LectorDeHuellaDePrueba.Entera;
        return new()
        {
            { "el mismo conjunto", Cartera(A, B), Cartera(B, A), true },
            { "un conjunto mayor", Cartera(A), Cartera(A, B), true },
            { "un conjunto menor", Cartera(A, B), Cartera(A), false },
            { "el mismo tamaño con otro Cliente empresarial", Cartera(A, B), Cartera(A, C), false },
            { "de un conjunto al Tenant entero", Cartera(A), TenantEntero(), true },
            { "del Tenant entero a un conjunto", TenantEntero(), Cartera(A, B, C), false },
            { "del Tenant entero a sin recorte", TenantEntero(), entera, true },
            { "de sin recorte al Tenant entero", entera, TenantEntero(), false },
            { "otra cuenta con el mismo alcance", entera, entera with { Usuario = A }, false },
            { "otro Tenant de origen con el mismo alcance", entera, entera with { TenantDeOrigen = A }, false },
            { "otro rol con el mismo alcance", entera with { Rol = "DireccionCae" }, entera with { Rol = "Consulta" }, false },
            { "otro Tenant", entera, entera with { Tenant = A }, false },
            { "otra Asignación de Operación", entera, entera with { Operacion = A }, false },
            { "otra Sesión Privilegiada", entera, entera with { SesionPrivilegiada = A }, false },
            { "otro papel", entera, entera with { Papel = PapelActivo.Inbound }, false },
            { "Outbound se cierra", entera, entera with { OutboundCerrado = true }, false },
            { "Outbound se abre", entera with { OutboundCerrado = true }, entera, true },
            { "deja de estar autorizada", entera, entera with { Autorizada = false }, false },
        };
    }

    [Theory]
    [MemberData(nameof(Comparaciones))]
    public void Un_alcance_cubre_al_anterior_solo_si_no_se_ha_perdido_nada(
        string caso, HuellaDeAlcance anterior, HuellaDeAlcance actual, bool cubre) =>
        actual.CubreA(anterior).Should().Be(cubre, caso);

    // ── Comprobación ───────────────────────────────────────────────────────

    [Fact]
    public async Task Con_el_alcance_igual_o_mayor_se_relee_y_la_comparacion_siguiente_es_con_el_nuevo()
    {
        var (coordinador, lector) = CoordinadorDePrueba.Crear(inicial: Cartera(A));
        var relecturas = 0;

        lector.Huella = Cartera(A, B);
        (await PedirAsync(coordinador, () => relecturas++)).Should().BeTrue();
        lector.Huella = Cartera(A);
        (await PedirAsync(coordinador, () => relecturas++)).Should().BeFalse("ha perdido B, que ya tenía");

        relecturas.Should().Be(1);
        lector.Lecturas.Should().Equal([false, true, true], "cada comprobación descarta lo memoizado; la inicial, no");
        coordinador.Situacion.Should().Be(SituacionDeRelectura.Retirado);
    }

    [Fact]
    public async Task Tras_perder_alcance_no_se_relee_mas_aunque_se_recupere_y_se_dice_una_sola_vez()
    {
        var (coordinador, lector) = CoordinadorDePrueba.Crear(inicial: Cartera(A, B));
        var cambios = 0;
        coordinador.SituacionCambiada += () => cambios++;

        lector.Huella = Cartera(A);
        await PedirAsync(coordinador, () => { });
        lector.Huella = Cartera(A, B);
        var releido = await PedirAsync(coordinador, () => { });

        releido.Should().BeFalse();
        cambios.Should().Be(1);
        lector.Lecturas.Should().HaveCount(2, "ya no se vuelve a comprobar");
    }

    [Fact]
    public async Task Sin_poder_calcular_el_alcance_no_se_relee_ni_se_reintenta_y_el_aviso_se_queda()
    {
        var (coordinador, lector) = CoordinadorDePrueba.Crear();
        lector.Fallo = new InvalidOperationException("sin conexión");

        (await PedirAsync(coordinador, () => { })).Should().BeFalse();
        lector.Lecturas.Should().HaveCount(2, "la inicial y una sola comprobación");
        coordinador.Situacion.Should().Be(SituacionDeRelectura.SinCargar);

        lector.Fallo = null;
        (await PedirAsync(coordinador, () => { })).Should().BeTrue("el aviso siguiente sí se puede comprobar");
        coordinador.Situacion.Should().Be(SituacionDeRelectura.SinCargar, "otras pantallas pueden seguir sin lo que no se cargó");
    }

    [Fact]
    public async Task Un_aviso_durante_la_comprobacion_obliga_a_comprobar_otra_vez_antes_de_releer()
    {
        var (coordinador, lector) = CoordinadorDePrueba.Crear(inicial: Cartera(A, B));
        var enCurso = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lector.AntesDeResponder = () => enCurso.Task;
        var relecturas = 0;

        var peticion = PedirAsync(coordinador, () => relecturas++);
        lector.Huella = Cartera(A);
        coordinador.AnotarAviso();
        enCurso.SetResult();

        (await peticion).Should().BeFalse("la lectura en curso empezó antes del segundo aviso");
        relecturas.Should().Be(0);
        coordinador.Situacion.Should().Be(SituacionDeRelectura.Retirado);
    }

    [Fact]
    public async Task Si_llega_un_aviso_durante_una_comprobacion_que_falla_vale_la_siguiente()
    {
        var (coordinador, lector) = CoordinadorDePrueba.Crear();
        var enCurso = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        (lector.AntesDeResponder, lector.Fallo) = (() => enCurso.Task, new InvalidOperationException("sin conexión"));

        var peticion = PedirAsync(coordinador, () => { });
        lector.Fallo = null;
        coordinador.AnotarAviso();
        enCurso.SetResult();

        (await peticion).Should().BeTrue("la que falló empezó antes del segundo aviso, y la siguiente sí se pudo hacer");
        lector.Lecturas.Should().HaveCount(3, "la inicial, la que falló y la que vale");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Lo_que_llega_en_cualquier_paso_hasta_la_relectura_se_tiene_en_cuenta(bool retirada)
    {
        var pasosProbados = 0;
        for (var paso = 1; await LlegarEnElPasoAsync(paso, retirada); paso++) pasosProbados++;

        pasosProbados.Should().BeGreaterThan(1, "hay pasos entre leer el alcance y releer");

        // Devuelve si la petición llegó a dar ese paso.
        static async Task<bool> LlegarEnElPasoAsync(int paso, bool retirada)
        {
            var (coordinador, lector) = CoordinadorDePrueba.Crear(inicial: Cartera(A, B));
            var enCurso = new TaskCompletionSource();
            lector.AntesDeResponder = () => enCurso.Task;
            var relecturas = 0;
            var pasos = new PasoAPaso();
            var peticion = pasos.Empezar(() => PedirAsync(coordinador, () => relecturas++));
            enCurso.SetResult();

            for (var dados = 1; dados < paso; dados++)
                if (!pasos.Dar()) return false;
            if (!pasos.HayMas) return false;

            if (retirada)
            {
                coordinador.AlRevalidarLaSeleccion(EstadoDeLaSeleccion.Denegada);
            }
            else
            {
                lector.Huella = Cartera(A);
                coordinador.AnotarAviso();
            }

            await pasos.DarHastaAcabarAsync(peticion);

            (await peticion).Should().BeFalse("llegó antes de releer (paso {0})", paso);
            relecturas.Should().Be(0);
            coordinador.Situacion.Should().Be(SituacionDeRelectura.Retirado);
            return true;
        }
    }

    [Fact]
    public async Task Dos_pantallas_con_el_mismo_aviso_comparten_la_comprobacion()
    {
        var (coordinador, lector) = CoordinadorDePrueba.Crear();
        var enCurso = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lector.AntesDeResponder = () => enCurso.Task;
        var relecturas = 0;
        Task Releer() { Interlocked.Increment(ref relecturas); return Task.CompletedTask; }

        coordinador.AnotarAviso();
        var una = coordinador.ReleerAsync(Releer);
        var otra = coordinador.ReleerAsync(Releer);
        enCurso.SetResult();
        await Task.WhenAll(una, otra);

        relecturas.Should().Be(2);
        lector.Lecturas.Should().Equal([false, true]);
    }

    [Fact]
    public async Task Entre_dos_comprobaciones_seguidas_pasa_el_intervalo_minimo_y_lo_que_llega_entretanto_va_en_la_misma()
    {
        var reloj = new RelojParado();
        var (coordinador, lector) = CoordinadorDePrueba.Crear(reloj: reloj);
        await PedirAsync(coordinador, () => { });
        reloj.Esperas.Should().BeEmpty("la primera no espera a nada");

        var segunda = PedirAsync(coordinador, () => { });
        coordinador.AnotarAviso();

        lector.Lecturas.Should().HaveCount(2, "la segunda comprobación espera");
        reloj.Esperas.Should().Equal(CoordinadorDeRelectura.IntervaloMinimo);
        reloj.Vencer();
        (await segunda).Should().BeTrue();
        lector.Lecturas.Should().HaveCount(3, "los dos avisos se comprueban juntos");
    }

    // ── Huella inicial ─────────────────────────────────────────────────────

    [Fact]
    public async Task Sin_huella_inicial_no_hay_con_que_comparar_y_no_se_relee()
    {
        var lector = new LectorDeHuellaDePrueba { Fallo = new InvalidOperationException("sin conexión") };
        using var coordinador = new CoordinadorDeRelectura(
            lector, new PuertaAccesoDatos(), new SeleccionRetirable(), NullLogger<CoordinadorDeRelectura>.Instance);

        await coordinador.Invoking(c => c.GuardarHuellaInicialAsync()).Should().NotThrowAsync("no debe tumbar el circuito");
        lector.Fallo = null;

        (await PedirAsync(coordinador, () => { })).Should().BeFalse();
        coordinador.Situacion.Should().Be(SituacionDeRelectura.SinCargar);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Una_denegacion_que_ya_estaba_al_abrir_no_recarga_la_pagina_sola(bool porElCicloDelCircuito)
    {
        var seleccion = new SeleccionRetirable();
        var (coordinador, _) = CoordinadorDePrueba.Crear(seleccion, LectorDeHuellaDePrueba.Entera with { Autorizada = false });

        if (porElCicloDelCircuito) seleccion.Retirar();
        else (await PedirAsync(coordinador, () => { })).Should().BeFalse();

        coordinador.Situacion.Should().Be(SituacionDeRelectura.Bloqueado, "se oculta, pero recargar sola podría repetirse sin fin");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Una_retirada_tras_fallar_la_huella_inicial_oculta_la_pagina_sin_recargarla_sola(bool porElCicloDelCircuito)
    {
        PrepararPantalla();
        var bloqueada = JSInterop.SetupModule("./js/acceso-retirado.js").SetupVoid("bloquear", _ => true);
        bloqueada.SetVoidResult();
        var seleccion = new SeleccionRetirable();
        var lector = new LectorDeHuellaDePrueba { Fallo = new InvalidOperationException("sin conexión") };
        using var coordinador = new CoordinadorDeRelectura(
            lector, new PuertaAccesoDatos(), seleccion, NullLogger<CoordinadorDeRelectura>.Instance);
        await coordinador.GuardarHuellaInicialAsync();
        Services.AddScoped(_ => coordinador);
        var cut = Render<AccesoRetirado>();
        lector.Fallo = null;
        await PedirAsync(coordinador, () => { });
        cut.FindAll(".acceso-retirado").Should().BeEmpty("sin huella, pero con la selección autorizada, solo se dice");

        lector.Huella = LectorDeHuellaDePrueba.Entera with { Autorizada = false };
        if (porElCicloDelCircuito) seleccion.Retirar();
        else (await PedirAsync(coordinador, () => { })).Should().BeFalse();

        cut.WaitForAssertion(() => bloqueada.Invocations.Should().ContainSingle());
        cut.Find(".acceso-retirado").TextContent.Should().Contain("Hay que actualizar la página").And.Contain("Actualizar");
        Historial().Should().BeEmpty();
    }

    [Fact]
    public void Una_seleccion_que_no_se_pudo_comprobar_bloquea_y_la_retirada_posterior_no_recarga()
    {
        var seleccion = new SeleccionRetirable();
        var (coordinador, _) = CoordinadorDePrueba.Crear(seleccion);

        coordinador.AlRevalidarLaSeleccion(EstadoDeLaSeleccion.Vigente);
        coordinador.Situacion.Should().Be(SituacionDeRelectura.AlDia);
        coordinador.AlRevalidarLaSeleccion(EstadoDeLaSeleccion.SinComprobar);
        seleccion.Retirar();

        coordinador.Situacion.Should().Be(SituacionDeRelectura.Bloqueado, "un fallo no es una denegación");
    }

    [Fact]
    public async Task Un_aviso_con_la_seleccion_sin_comprobar_oculta_la_pagina_y_no_relee_ni_recarga_sola()
    {
        PrepararPantalla();
        var bloqueada = JSInterop.SetupModule("./js/acceso-retirado.js").SetupVoid("bloquear", _ => true);
        bloqueada.SetVoidResult();
        var (coordinador, lector) = CoordinadorDePrueba.Crear();
        Services.AddScoped(_ => coordinador);
        var cut = Render<AccesoRetirado>();
        var relecturas = 0;

        lector.Fallo = new SeleccionSinComprobarException(new InvalidOperationException("sin conexión"));
        (await PedirAsync(coordinador, () => relecturas++)).Should().BeFalse();
        lector.Fallo = null;
        (await PedirAsync(coordinador, () => relecturas++)).Should().BeFalse("ya no se sale de aquí sin recargar");

        cut.WaitForAssertion(() => bloqueada.Invocations.Should().ContainSingle());
        cut.Find(".acceso-retirado").TextContent.Should().Contain("Hay que actualizar la página");
        cut.Find(".acceso-retirado a").TextContent.Trim().Should().Be("Actualizar");
        relecturas.Should().Be(0);
        Historial().Should().BeEmpty("un fallo no es una denegación");
    }

    [Fact]
    public void Un_fallo_posterior_no_quita_la_recarga_a_una_denegacion_comprobada()
    {
        var (coordinador, _) = CoordinadorDePrueba.Crear();

        coordinador.AlRevalidarLaSeleccion(EstadoDeLaSeleccion.Denegada);
        coordinador.AlRevalidarLaSeleccion(EstadoDeLaSeleccion.SinComprobar);

        coordinador.Situacion.Should().Be(SituacionDeRelectura.Retirado);
    }

    [Fact]
    public void La_huella_se_guarda_despues_de_fijar_la_seleccion_del_circuito()
    {
        var programa = SinComentarios(File.ReadAllText(Path.Combine(RaizDelRepositorio(), "src", "CaeManager.Web", "Program.cs")));
        programa.Should().Contain("AddScoped<CircuitHandler, CaeManager.Web.Services.HuellaDelCircuitoHandler>");

        // Blazor ordena los handlers por Order; el que fija la selección no lo cambia.
        new HuellaDelCircuitoHandler(CoordinadorDePrueba.Crear().Coordinador).Order.Should().BeGreaterThan(0);
        typeof(RevalidacionCircuitoActivoHandler).GetProperty("Order")!.DeclaringType
            .Should().Be<Microsoft.AspNetCore.Components.Server.Circuits.CircuitHandler>();
    }

    [Fact]
    public async Task La_retirada_de_la_seleccion_por_el_ciclo_del_circuito_cierra_la_pagina_sin_esperar_a_un_aviso()
    {
        var seleccion = new SeleccionRetirable();
        var (coordinador, lector) = CoordinadorDePrueba.Crear(seleccion);

        seleccion.Retirar();

        coordinador.Situacion.Should().Be(SituacionDeRelectura.Retirado);
        (await PedirAsync(coordinador, () => { })).Should().BeFalse();
        lector.Lecturas.Should().HaveCount(1, "no hace falta comprobar nada más");
        coordinador.Dispose();
        seleccion.Oyentes.Should().Be(0);
    }

    [Fact]
    public async Task Con_el_circuito_cerrandose_un_fallo_no_se_presenta_como_cambios_sin_cargar()
    {
        var puerta = new PuertaAccesoDatos();
        var (coordinador, lector) = CoordinadorDePrueba.Crear(puerta: puerta);
        await puerta.CerrarAsync(TimeSpan.FromSeconds(1));
        lector.Fallo = new OperationCanceledException();

        (await PedirAsync(coordinador, () => { })).Should().BeFalse();
        coordinador.Situacion.Should().Be(SituacionDeRelectura.AlDia);
    }

    // ── Agrupación ─────────────────────────────────────────────────────────

    [Fact]
    public async Task Lo_que_llega_durante_una_relectura_hace_una_sola_vuelta_mas_aunque_la_primera_falle()
    {
        var (coordinador, _) = CoordinadorDePrueba.Crear();
        var primera = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var relecturas = 0;
        var fallos = new List<Exception>();
        var automatica = new RelecturaAutomatica(
            coordinador, () => ++relecturas == 1 ? primera.Task : Task.CompletedTask, fallos.Add);

        var enCurso = automatica.PedirAsync();
        for (var i = 0; i < 3; i++)
        {
            coordinador.AnotarAviso();
            await automatica.PedirAsync();
        }

        relecturas.Should().Be(1, "la primera sigue en curso");
        primera.SetException(new InvalidOperationException("la primera falla"));
        await enCurso;

        relecturas.Should().Be(2, "tres avisos, una sola vuelta más");
        fallos.Should().ContainSingle();
    }

    // ── Lo que ve la persona ───────────────────────────────────────────────

    [Fact]
    public async Task La_banda_aparece_al_no_poder_comprobar_y_actualizar_recarga_la_pagina()
    {
        PrepararPantalla();
        var (coordinador, lector) = CoordinadorDePrueba.Crear();
        Services.AddScoped(_ => coordinador);
        var cut = Render<BandaCambiosSinCargar>();
        cut.FindAll("[data-testid='cambios-sin-cargar']").Should().BeEmpty();

        lector.Fallo = new InvalidOperationException("sin conexión");
        await PedirAsync(coordinador, () => { });

        cut.WaitForAssertion(() => cut.Find("[data-testid='cambios-sin-cargar']").TextContent
            .Should().Contain("No se han podido cargar los últimos cambios."));
        Historial().Should().BeEmpty("no se recarga sola");
        await cut.Find("[data-testid='cambios-sin-cargar'] button").ClickAsync(new());
        Historial().Should().ContainSingle().Which.Options.ForceLoad.Should().BeTrue();
    }

    [Fact]
    public async Task Al_perder_alcance_se_bloquea_la_pagina_y_se_recarga_una_sola_vez()
    {
        PrepararPantalla();
        var modulo = JSInterop.SetupModule("./js/acceso-retirado.js");
        var bloqueada = modulo.SetupVoid("bloquear", _ => true);
        var (coordinador, lector) = CoordinadorDePrueba.Crear(inicial: Cartera(A, B));
        Services.AddScoped(_ => coordinador);
        Services.GetRequiredService<NavigationManager>().NavigateTo("comunicaciones?conversacion=1#mensaje");
        var previas = Historial().Count;
        var cut = Render<AccesoRetirado>();
        cut.FindAll(".acceso-retirado").Should().BeEmpty();

        lector.Huella = Cartera(A);
        await PedirAsync(coordinador, () => { });

        cut.WaitForAssertion(() => bloqueada.Invocations.Should().ContainSingle());
        Historial().Should().HaveCount(previas, "primero se oculta y después se navega");
        var bloqueo = cut.Find(".acceso-retirado");
        (bloqueo.GetAttribute("role"), bloqueo.GetAttribute("aria-modal")).Should().Be(("alertdialog", "true"),
            "es lo que reconoce hayDialogoModalAbierto: sin ello, los atajos globales siguen actuando por debajo");
        bloqueo.GetAttribute("aria-label").Should().Be("Tu acceso ha cambiado");
        var enlace = cut.Find(".acceso-retirado a");
        enlace.GetAttribute("href").Should().EndWith("comunicaciones?conversacion=1", "con el fragmento no se pediría la página");
        enlace.GetAttribute("data-enhance-nav").Should().Be("false");

        bloqueada.SetVoidResult();
        cut.WaitForAssertion(() => Historial().Should().HaveCount(previas + 1));
        Historial().First().Options.ForceLoad.Should().BeTrue();
        cut.Render();
        Historial().Should().HaveCount(previas + 1);
        cut.FindAll(".acceso-retirado").Should().ContainSingle("si la recarga no llega a producirse, queda el bloqueo");
    }

    [Fact]
    public async Task Si_el_navegador_no_puede_completar_el_bloqueo_se_recarga_igual()
    {
        PrepararPantalla();
        JSInterop.SetupModule("./js/acceso-retirado.js").SetupVoid("bloquear", _ => true)
            .SetException(new Microsoft.JSInterop.JSException("sin módulo"));
        var seleccion = new SeleccionRetirable();
        var (coordinador, _) = CoordinadorDePrueba.Crear(seleccion);
        Services.AddScoped(_ => coordinador);
        var cut = Render<AccesoRetirado>();

        await Task.Run(seleccion.Retirar);

        cut.WaitForAssertion(() => Historial().Should().ContainSingle().Which.Options.ForceLoad.Should().BeTrue());
    }

    [Fact]
    public async Task Con_cambios_sin_guardar_la_recarga_se_detiene_y_queda_el_bloqueo_con_su_enlace()
    {
        PrepararPantalla();
        JSInterop.Mode = JSRuntimeMode.Loose;
        var seleccion = new SeleccionRetirable();
        var (coordinador, _) = CoordinadorDePrueba.Crear(seleccion);
        Services.AddScoped(_ => coordinador);
        Render<CaeManager.Web.Components.DesignSystem.AvisoCambiosSinGuardar>(p => p.Add(c => c.HayCambios, () => true));
        var cut = Render<AccesoRetirado>();

        await Task.Run(seleccion.Retirar);

        cut.WaitForAssertion(() => Historial().Should().ContainSingle()
            .Which.State.Should().Be(Bunit.TestDoubles.NavigationState.Prevented));
        cut.Render();
        Historial().Should().ContainSingle("no se insiste");
        cut.Find(".acceso-retirado a").GetAttribute("data-enhance-nav").Should().Be("false", "la salida es del navegador, no del aviso");
    }

    // ── Suscripciones ──────────────────────────────────────────────────────

    /// <summary>
    /// Solo dos piezas se suscriben a los notificadores del proceso, y las dos acaban en el coordinador. Una suscripción nueva
    /// releería con el alcance memoizado: tiene que pasar por una de ellas o anotar el aviso y ampliar esta lista.
    /// </summary>
    [Fact]
    public void Solo_las_dos_suscripciones_conocidas_escuchan_avisos_y_las_dos_acaban_en_el_coordinador()
    {
        var src = Path.Combine(RaizDelRepositorio(), "src");
        var ficheros = Directory.EnumerateFiles(src, "*.*", SearchOption.AllDirectories)
            .Where(f => (f.EndsWith(".cs", StringComparison.Ordinal) || f.EndsWith(".razor", StringComparison.Ordinal))
                && !Regex.IsMatch(f, @"[\\/](obj|bin)[\\/]"))
            .ToDictionary(f => f, f => SinComentarios(File.ReadAllText(f)));
        string[] Con(string patron) => [.. ficheros.Where(f => Regex.IsMatch(f.Value, patron)).Select(f => Path.GetFileName(f.Key)).Order()];

        Con(@"\.Suscribir\(").Should().Equal("CacheEstadoCircuito.cs", "SuscripcionMensajesDelTenantActual.cs");
        Con(@"\bCambioRecibido\s*\+=").Should().Equal("RepintadoPorCambioDeEstado.cs");
        Con(@"\.AnotarAviso\(").Should().Equal(
            "Bandeja.razor.cs", "CampanaAvisos.razor", "PresenciaEnHilo.razor", "RepintadoPorCambioDeEstado.cs",
            "SuscripcionMensajesDelTenantActual.cs");
    }

    private static string SinComentarios(string texto) =>
        string.Join('\n', texto.Split('\n').Where(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal)));

    // ── Andamiaje ──────────────────────────────────────────────────────────

    private static Task<bool> PedirAsync(CoordinadorDeRelectura coordinador, Action releer)
    {
        coordinador.AnotarAviso();
        return coordinador.ReleerAsync(() =>
        {
            releer();
            return Task.CompletedTask;
        });
    }

    private void PrepararPantalla()
    {
        Services.AddLocalization();
        Services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
    }

    private IReadOnlyCollection<Bunit.TestDoubles.NavigationHistory> Historial() =>
        ((Bunit.TestDoubles.BunitNavigationManager)Services.GetRequiredService<NavigationManager>()).History;

    private static string RaizDelRepositorio()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "CaeManager.slnx")))
            dir = Path.GetDirectoryName(dir);
        return dir ?? throw new InvalidOperationException("No se encontró la raíz del repositorio.");
    }

    /// <summary>Un despachador que no avanza solo: cada reanudación espera a que el caso la pida.</summary>
    private sealed class PasoAPaso : SynchronizationContext
    {
        private readonly ConcurrentQueue<(SendOrPostCallback Paso, object? Estado)> _cola = new();

        public bool HayMas => !_cola.IsEmpty;
        public override void Post(SendOrPostCallback d, object? state) => _cola.Enqueue((d, state));

        public T Empezar<T>(Func<T> empezar) => Dentro(this, empezar);

        public bool Dar()
        {
            if (!_cola.TryDequeue(out var siguiente)) return false;
            // Sin contexto: así ninguna reanudación se encadena con la anterior y cada una es un paso.
            return Dentro(null, () => { siguiente.Paso(siguiente.Estado); return true; });
        }

        /// <summary>Una espera de tiempo reanuda desde otro hilo, así que la cola puede volver a llenarse tras vaciarse.</summary>
        public async Task DarHastaAcabarAsync(Task peticion)
        {
            var limite = Task.Delay(TimeSpan.FromSeconds(10));
            while (!peticion.IsCompleted && !limite.IsCompleted)
                if (!Dar()) await Task.Delay(5);
            peticion.IsCompleted.Should().BeTrue("la petición acaba");
        }

        private static T Dentro<T>(SynchronizationContext? contexto, Func<T> hacer)
        {
            var anterior = Current;
            SetSynchronizationContext(contexto);
            try { return hacer(); }
            finally { SetSynchronizationContext(anterior); }
        }
    }

    /// <summary>El tiempo no pasa: las esperas vencen cuando lo dice el caso.</summary>
    private sealed class RelojParado : TimeProvider
    {
        private Action? _vencer;

        public List<TimeSpan> Esperas { get; } = [];
        public override long GetTimestamp() => 0;
        public void Vencer() => _vencer!();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Esperas.Add(dueTime);
            _vencer = () => callback(state);
            return new Parado();
        }

        private sealed class Parado : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class SeleccionRetirable : ITenantActual, IAvisoSeleccionRetirada
    {
        private Action<Guid>? _retirado;
        public Guid? TenantId { get; } = Guid.NewGuid();
        public int Oyentes => _retirado?.GetInvocationList().Length ?? 0;

        public event Action<Guid>? TenantSeleccionadoRetirado
        {
            add => _retirado += value;
            remove => _retirado -= value;
        }

        public void Retirar() => _retirado?.Invoke(TenantId!.Value);
    }
}
