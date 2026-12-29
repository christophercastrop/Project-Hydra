using CaeManager.Application.Dashboard.Queries;
using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.Informes;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Components.Inicio;
using CaeManager.Web.Components.Layout;
using CaeManager.Web.Features.Dashboard.Pages;
using CaeManager.Web.Features.Inbound;
using CaeManager.Web.Features.Inbound.Inicio.Components;
using CaeManager.Web.Features.Inbound.TenantTec.Servicios;
using CaeManager.Web.Features.Inbound.Validacion;
using CaeManager.Web.Tests.Email;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace CaeManager.Web.Tests;

public partial class InicioGen2Tests
{
    [Theory]
    [InlineData("es-ES", PapelActivo.Inbound, "Tu trabajo de hoy", "Dar de alta contrato", "6 documentos por validar.")]
    [InlineData("ca-ES", PapelActivo.TenantDeOrigen, "La teva feina d’avui", "Donar d’alta el contracte", "6 documents per validar.")]
    public void El_Gestor_CAE_ve_las_cuatro_tareas_con_la_primera_en_curso(
        string cultura, PapelActivo papel, string titulo, string alta, string cifra)
    {
        var mediador = PrepararInicioInbound(papel: papel);
        mediador.InicioInbound = CifrasInbound(documentos: 6, empresas: 1);

        var bloque = Renderizar(mediador, cultura: cultura).FindComponent<TrabajoDeHoy>();

        bloque.Find("h2").TextContent.Should().Be(titulo);
        var pasos = bloque.FindAll("ol > li");
        pasos.Should().HaveCount(4);
        pasos[0].GetAttribute("aria-current").Should().Be("step");
        pasos[0].QuerySelector("a.boton-primario")!.TextContent.Trim().Should().Be(alta);
        pasos[0].QuerySelector("a.boton-primario")!.GetAttribute("href").Should().Be("/inbound/contratos");
        bloque.FindAll("a.boton-primario").Should().ContainSingle();
        pasos[1].QuerySelector("a")!.GetAttribute("href").Should().Be("/inbound/validacion");
        pasos[1].QuerySelector("[data-cifra]")!.TextContent.Should().Be(cifra);
        pasos[2].QuerySelectorAll("a, button, [data-cifra]").Should().BeEmpty("no hay consulta ni pantalla de correo");
        pasos[3].QuerySelector("a")!.GetAttribute("href").Should().Be("/inbound/documentacion-pendiente");
        pasos[3].QuerySelector("[data-cifra]")!.TextContent.Should().StartWith("1 ");
        mediador.PartesInicioInbound.Should().Equal(ParteInicioInbound.Reclamaciones, ParteInicioInbound.DocumentosPorValidar);
    }

    [Theory]
    [InlineData(null, null, 0, null, null)]
    [InlineData(0, 0, 0, null, null)]
    [InlineData(1, 0, 2, "1 documento por validar.", null)]
    [InlineData(2, 3, 2, "2 documentos por validar.", "3 Empresas contratistas con documentación pendiente.")]
    public void Una_cifra_que_no_se_puede_afirmar_no_se_pinta(
        int? documentos, int? empresas, int sinValorar, string? validar, string? reclamar)
    {
        var mediador = PrepararInicioInbound();
        mediador.InicioInbound = CifrasInbound(documentos, empresas, sinValorar);

        var pasos = Renderizar(mediador).FindComponent<TrabajoDeHoy>().FindAll("ol > li");

        pasos[1].QuerySelector("[data-cifra]")?.TextContent.Should().Be(validar);
        (pasos[1].QuerySelector("[data-cifra]") is null).Should().Be(validar is null);
        pasos[1].QuerySelector("[data-recuento]")?.TextContent.Should().Be("No se han podido contar los documentos por validar.");
        (pasos[1].QuerySelector("[data-recuento=no-disponible]") is null).Should().Be(documentos is not null, "un recuento que falta se dice, y un cero no se afirma");
        pasos[3].QuerySelector("[data-cifra]")?.TextContent.Should().Be(reclamar);
        (pasos[3].QuerySelector("[data-cifra]") is null).Should().Be(reclamar is null);
    }

    [Theory]
    [InlineData(false, true, Roles.GestorCae, PapelActivo.Inbound)]
    [InlineData(true, false, Roles.GestorCae, PapelActivo.Inbound)]
    [InlineData(true, true, Roles.Consulta, PapelActivo.Inbound)]
    [InlineData(true, true, Roles.GestorCae, PapelActivo.Outbound)]
    [InlineData(true, true, Roles.GestorCae, PapelActivo.OperacionQueYaNoAutoriza)]
    public void Sin_linea_validacion_habilitada_o_capacidad_no_hay_bloque_ni_lecturas(
        bool vigente, bool habilitada, string rol, PapelActivo papel)
    {
        var mediador = PrepararInicioInbound(rol, papel, new LineaDePrueba { Vigente = vigente }, habilitada);

        var cut = Renderizar(mediador, rol: rol);

        cut.FindComponent<TrabajoDeHoy>().Markup.Trim().Should().BeEmpty();
        mediador.ConsultasInicioInbound.Should().Be(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void El_aviso_del_Tenant_TEC_se_conserva_y_solo_hay_bloque_si_tambien_es_Tenant_TCE(bool vigente)
    {
        var mediador = PrepararInicioInbound(Roles.Administrador, PapelActivo.TenantDeOrigen,
            new LineaDePrueba { Vigente = vigente }, aviso: true);

        var cut = Renderizar(mediador, rol: Roles.Administrador);

        DialogosDelAviso(cut).Should().ContainSingle();
        cut.FindComponent<TrabajoDeHoy>().FindAll("ol > li").Should().HaveCount(vigente ? 4 : 0);
    }

    [Fact]
    public void Un_fallo_del_bloque_deja_visibles_el_Inicio_y_el_aviso()
    {
        var mediador = PrepararInicioInbound(Roles.Administrador, PapelActivo.TenantDeOrigen,
            new LineaDePrueba { Falla = true }, aviso: true);

        var cut = Renderizar(mediador, rol: Roles.Administrador);

        cut.WaitForAssertion(() => cut.FindAll("[data-limite-errores]").Should().ContainSingle());
        cut.FindAll(".dashboard-resumen").Should().NotBeEmpty();
        DialogosDelAviso(cut).Should().ContainSingle();
        mediador.ConsultasInicioInbound.Should().Be(0);
    }

    [Fact]
    public void Si_fallan_las_cifras_quedan_las_tareas_sin_cifra_y_el_fallo_se_registra_sin_datos_personales()
    {
        var mediador = PrepararInicioInbound();
        var registro = new RegistroQueCapturaTodo<TrabajoDeHoy>();
        Services.AddSingleton<ILogger<TrabajoDeHoy>>(registro);
        var causa = new PostgresException("persona@ejemplo.test", "ERROR", "ERROR", "57014");
        var error = new InvalidOperationException("otra@ejemplo.test", causa);
        mediador.FalloInicioInbound = error;
        mediador.InicioInbound = CifrasInbound(documentos: 0, empresas: null);

        var cut = Renderizar(mediador);
        var bloque = cut.FindComponent<TrabajoDeHoy>();

        bloque.FindAll("ol > li").Should().HaveCount(4);
        bloque.FindAll("[data-cifra]").Should().BeEmpty();
        cut.FindAll("[data-limite-errores]").Should().BeEmpty();
        registro.DebeEstarLimpioDeDatosPersonales(error.Message, causa.MessageText);
        var entrada = registro.Entradas.Should().ContainSingle().Which;
        entrada.Nivel.Should().Be(LogLevel.Error);
        entrada.Contenido.Should().Contain(DiagnosticoExcepcion.Describir(error));
        var alerta = Services.GetRequiredService<IAlertaOperativa>().Should().BeOfType<AlertaMudaDeInicio>().Which;
        var captura = alerta.CapturadasSinMensaje.Should().ContainSingle().Which;
        captura.Codigo.Should().Be("Inbound.Inicio.CifrasNoCalculadas");
        captura.Excepcion.Should().BeSameAs(error);
    }

    [Fact]
    public void Si_falla_solo_el_recuento_la_tarea_dice_que_no_se_ha_podido_contar_y_la_otra_cifra_sigue()
    {
        var mediador = PrepararInicioInbound();
        mediador.InicioInbound = CifrasInbound(documentos: 4, empresas: 3);
        mediador.FalloRecuentoInbound = new InvalidOperationException("sin base de datos");

        var pasos = Renderizar(mediador).FindComponent<TrabajoDeHoy>().FindAll("ol > li");

        pasos[1].QuerySelector("[data-recuento=no-disponible]")!.TextContent.Should().Be("No se han podido contar los documentos por validar.");
        pasos[1].QuerySelector("[data-cifra]").Should().BeNull();
        pasos[3].QuerySelector("[data-cifra]")!.TextContent.Should().StartWith("3 ");
        Services.GetRequiredService<IAlertaOperativa>().Should().BeOfType<AlertaMudaDeInicio>().Which
            .CapturadasSinMensaje.Should().ContainSingle().Which.Codigo.Should().Be("Inbound.Inicio.CifrasNoCalculadas");
    }

    [Fact]
    public void Un_recuento_que_falta_sin_haber_fallado_deja_constancia_y_no_se_da_por_fallo()
    {
        var mediador = PrepararInicioInbound();
        var registro = new RegistroQueCapturaTodo<TrabajoDeHoy>();
        Services.AddSingleton<ILogger<TrabajoDeHoy>>(registro);
        mediador.InicioInbound = CifrasInbound(documentos: null, empresas: 3);

        var bloque = Renderizar(mediador).FindComponent<TrabajoDeHoy>();

        bloque.WaitForAssertion(() => bloque.Find("[data-recuento=no-disponible]"));
        var entrada = registro.Entradas.Should().ContainSingle("la otra cifra sí ha llegado").Which;
        entrada.Nivel.Should().Be(LogLevel.Warning);
        entrada.Contenido.Should().Contain($"Parte={ParteInicioInbound.DocumentosPorValidar}");
        entrada.Excepcion.Should().BeNull();
        Services.GetRequiredService<IAlertaOperativa>().Should().BeOfType<AlertaMudaDeInicio>().Which
            .CapturadasSinMensaje.Should().BeEmpty();
    }

    [Fact]
    public void Una_cancelacion_ajena_a_salir_de_la_pantalla_se_registra_como_aviso_y_no_como_fallo()
    {
        var mediador = PrepararInicioInbound();
        var registro = new RegistroQueCapturaTodo<TrabajoDeHoy>();
        Services.AddSingleton<ILogger<TrabajoDeHoy>>(registro);
        var ajena = new OperationCanceledException("persona@ejemplo.test");
        mediador.FalloInicioInbound = ajena;
        mediador.FalloRecuentoInbound = ajena;

        var bloque = Renderizar(mediador).FindComponent<TrabajoDeHoy>();

        bloque.WaitForAssertion(() => bloque.Find("[data-recuento=no-disponible]"));
        bloque.FindAll("ol > li").Should().HaveCount(4);
        bloque.FindAll("[data-cifra]").Should().BeEmpty();
        mediador.PartesInicioInbound.Should().Equal(ParteInicioInbound.Reclamaciones, ParteInicioInbound.DocumentosPorValidar);
        registro.DebeEstarLimpioDeDatosPersonales(ajena.Message);
        registro.Entradas.Select(e => e.Nivel).Should().Equal(
            [LogLevel.Warning, LogLevel.Warning], "cada lectura cortada deja su aviso: su cifra falta en una pantalla que se sigue viendo");
        foreach (var (entrada, parte) in registro.Entradas.Zip(mediador.PartesInicioInbound))
            entrada.Contenido.Should().Contain($"Parte={parte}");
        Services.GetRequiredService<IAlertaOperativa>().Should().BeOfType<AlertaMudaDeInicio>().Which
            .CapturadasSinMensaje.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_recuento_cortado_al_cerrarse_el_circuito_no_se_registra_como_fallo()
    {
        var mediador = PrepararInicioInbound();
        var registro = new RegistroQueCapturaTodo<TrabajoDeHoy>();
        Services.AddSingleton<ILogger<TrabajoDeHoy>>(registro);
        mediador.InicioInbound = CifrasInbound(documentos: null, empresas: 3);
        var recuento = new TaskCompletionSource<InicioInboundDto?>();
        mediador.RecuentoInboundPendiente = recuento.Task;
        var bloque = Renderizar(mediador).FindComponent<TrabajoDeHoy>();
        bloque.WaitForAssertion(() => mediador.PartesInicioInbound.Should().Contain(ParteInicioInbound.DocumentosPorValidar));

        var cierre = Services.GetRequiredService<PuertaAccesoDatos>().CerrarAsync(TimeSpan.FromSeconds(10));
        mediador.TokenInicioInbound.IsCancellationRequested.Should().BeFalse("la pantalla sigue puesta: solo se ha cerrado la puerta");
        recuento.SetException(new OperationCanceledException());

        (await cierre).Should().BeTrue();
        bloque.WaitForAssertion(() => bloque.Find("[data-recuento=no-disponible]"));
        registro.Entradas.Should().BeEmpty();
        Services.GetRequiredService<IAlertaOperativa>().Should().BeOfType<AlertaMudaDeInicio>().Which
            .CapturadasSinMensaje.Should().BeEmpty();
    }

    [Fact]
    public void Con_el_panel_en_fallo_tambien_se_piden_los_documentos_por_validar()
    {
        var mediador = PrepararInicioInbound();
        mediador.InicioInbound = CifrasInbound(documentos: 4, empresas: 3);
        mediador.FalloKpis = new InvalidOperationException("sin base de datos");

        var cut = Renderizar(mediador);

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("No pudimos cargar el panel"));
        cut.WaitForAssertion(() => cut.Find("[data-cifra=documentos]").TextContent.Should().Be("4 documentos por validar."));
        mediador.PartesInicioInbound.Should().Equal(ParteInicioInbound.Reclamaciones, ParteInicioInbound.DocumentosPorValidar);
    }

    // Las lecturas del circuito van de una en una: un recuento pedido antes de que el panel acabe las suyas lo dejaría esperando.
    [Fact]
    public void El_recuento_se_pide_cuando_el_panel_ya_ha_cargado_y_mientras_tanto_dice_que_esta_contando()
    {
        var mediador = PrepararInicioInbound();
        mediador.InicioInbound = CifrasInbound(documentos: 4, empresas: 3);
        var panel = new TaskCompletionSource();
        var recuento = new TaskCompletionSource<InicioInboundDto?>();
        mediador.KpisPendientes = panel.Task;
        mediador.RecuentoInboundPendiente = recuento.Task;

        var cut = Renderizar(mediador);
        var bloque = cut.FindComponent<TrabajoDeHoy>();

        bloque.WaitForAssertion(() => bloque.Find("[data-cifra=reclamaciones]"));
        mediador.PartesInicioInbound.Should().Equal(ParteInicioInbound.Reclamaciones);
        bloque.Find("[data-recuento=contando]").TextContent.Should().Be("Contando los documentos por validar…");

        panel.SetResult();

        cut.WaitForAssertion(() => mediador.PartesInicioInbound.Should().Equal(
            ParteInicioInbound.Reclamaciones, ParteInicioInbound.DocumentosPorValidar));
        cut.WaitForAssertion(() => cut.FindAll(".dashboard-resumen").Should().NotBeEmpty("el panel se pinta sin esperar al recuento"));
        bloque.Find("[role=status] > [data-recuento=contando]");
        bloque.FindAll("[data-cifra=documentos]").Should().BeEmpty();

        recuento.SetResult(CifrasInbound(documentos: 4, empresas: null));

        bloque.WaitForAssertion(() => bloque.Find("[data-cifra=documentos]").TextContent.Should().Be("4 documentos por validar."));
        bloque.Find("[role=status] > [data-cifra=documentos]");
        bloque.FindAll("[data-recuento]").Should().BeEmpty();
        cut.Render();
        mediador.ConsultasInicioInbound.Should().Be(2, "repintar el Inicio no repite el recuento ni sus trazas");
    }

    [Fact]
    public async Task Las_tareas_salen_sin_esperar_a_las_cifras_y_salir_cancela_la_consulta()
    {
        var mediador = PrepararInicioInbound();
        var registro = new RegistroQueCapturaTodo<TrabajoDeHoy>();
        Services.AddSingleton<ILogger<TrabajoDeHoy>>(registro);
        var pendiente = new TaskCompletionSource<InicioInboundDto?>();
        mediador.InicioInboundPendiente = pendiente.Task;

        // En el sitio del bloque del Inicio, no además: la consulta pendiente retiene la puerta que otro bloque pediría.
        ComponentFactories.Add<TrabajoDeHoy>(() => new TrabajoDeHoyObservado());

        var bloque = Renderizar(mediador).FindComponent<TrabajoDeHoy>();

        bloque.FindAll("ol > li").Should().HaveCount(4);
        bloque.FindAll("[data-cifra]").Should().BeEmpty();
        var inicio = bloque.Instance.Should().BeOfType<TrabajoDeHoyObservado>().Which.Inicio;
        var token = mediador.TokenInicioInbound;
        token.IsCancellationRequested.Should().BeFalse();
        await DisposeComponentsAsync();
        token.IsCancellationRequested.Should().BeTrue("salir del Inicio corta la lectura entre Tenants");
        pendiente.SetCanceled(token);
        await inicio.WaitAsync(TimeSpan.FromSeconds(5));
        registro.Entradas.Should().BeEmpty("salir de la pantalla no es un fallo");
    }

    /// <summary>Deja esperar a que el bloque termine de cargar, también después de salir de la pantalla.</summary>
    private sealed class TrabajoDeHoyObservado : TrabajoDeHoy
    {
        public Task Inicio { get; private set; } = Task.CompletedTask;

        protected override Task OnInitializedAsync() => Inicio = base.OnInitializedAsync();
    }

    // El caso sin salir prueba que la espera basta para que el recuento se hubiera pedido.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Al_salir_mientras_se_leen_las_reclamaciones_ya_no_se_pide_el_recuento(bool salir)
    {
        var mediador = PrepararInicioInbound();
        var registro = new RegistroQueCapturaTodo<TrabajoDeHoy>();
        Services.AddSingleton<ILogger<TrabajoDeHoy>>(registro);
        mediador.InicioInbound = CifrasInbound(documentos: 4, empresas: null);
        var reclamaciones = new TaskCompletionSource<InicioInboundDto?>();
        mediador.InicioInboundPendiente = reclamaciones.Task;
        var cut = Renderizar(mediador);
        cut.WaitForAssertion(() => cut.FindAll(".dashboard-resumen").Should().NotBeEmpty("el panel ya está listo"));

        if (salir)
            await DisposeComponentsAsync();
        reclamaciones.SetResult(CifrasInbound(documentos: null, empresas: 3));
        for (var i = 0; i < 50; i++)
            await Renderer.Dispatcher.InvokeAsync(async () => await Task.Yield());

        ParteInicioInbound[] esperadas = salir
            ? [ParteInicioInbound.Reclamaciones]
            : [ParteInicioInbound.Reclamaciones, ParteInicioInbound.DocumentosPorValidar];
        mediador.PartesInicioInbound.Should().Equal(esperadas);
        registro.Entradas.Should().BeEmpty();
    }

    // Una organización solo Inbound no tiene alcance en el panel, pero quien mira puede tener contratos arriba.
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(null, true)]
    public void Con_contratos_a_su_alcance_no_se_dice_que_no_tiene_cartera(bool? hayContratos, bool avisa)
    {
        var mediador = PrepararInicioInbound(kpis: KpisACero() with { SinCarteraAsignada = true });
        mediador.InicioInbound = CifrasInbound(documentos: 1, empresas: null) with { HayContratosAlAlcance = hayContratos };

        var cut = Renderizar(mediador);

        cut.FindComponent<TrabajoDeHoy>().FindAll("ol > li").Should().HaveCount(4);
        cut.Markup.Contains("Sin cartera asignada").Should().Be(avisa);
    }

    [Fact]
    public void Mientras_no_sabe_si_hay_contratos_no_adelanta_el_aviso_de_cartera()
    {
        var mediador = PrepararInicioInbound(kpis: KpisACero() with { SinCarteraAsignada = true });
        var lectura = new TaskCompletionSource<InicioInboundDto?>();
        mediador.InicioInboundPendiente = lectura.Task;

        var cut = Renderizar(mediador);

        cut.Markup.Should().NotContain("Sin cartera asignada");
        lectura.SetResult(CifrasInbound(documentos: null, empresas: null) with { HayContratosAlAlcance = false });
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Sin cartera asignada"));
    }

    // Sin una respuesta afirmativa, quien no tiene cartera ve el aviso de siempre y no un esqueleto que no termina.
    [Theory]
    [InlineData("la lectura falla")]
    [InlineData("la línea falla")]
    [InlineData("sin línea")]
    [InlineData("validación apagada")]
    [InlineData("solo lee")]
    public void Sin_saber_si_hay_contratos_queda_el_aviso_de_cartera(string caso)
    {
        var mediador = PrepararInicioInbound(
            rol: caso == "solo lee" ? Roles.Consulta : Roles.GestorCae,
            linea: new LineaDePrueba { Vigente = caso != "sin línea", Falla = caso == "la línea falla" },
            habilitada: caso != "validación apagada",
            kpis: KpisACero() with { SinCarteraAsignada = true });
        mediador.InicioInbound = CifrasInbound(documentos: 1, empresas: 1) with { HayContratosAlAlcance = true };
        if (caso == "la lectura falla")
            mediador.FalloInicioInbound = new InvalidOperationException("Fallo de la lectura");

        var cut = Renderizar(mediador);

        cut.Markup.Should().Contain("Sin cartera asignada");
    }

    private static IReadOnlyList<(string Texto, string? Ruta)> PendientesDelCierre(IRenderedComponent<Inicio> cut) =>
        [.. cut.FindAll(CierrePendiente).Select(c =>
            (c.QuerySelector(".inicio-cierre-texto")!.TextContent.Trim(), c.QuerySelector("a")!.GetAttribute("href")))];

    [Fact]
    public void Con_documentos_por_validar_o_reclamar_el_cierre_los_dice_y_no_que_no_hay_nada_pendiente()
    {
        var mediador = PrepararInicioInbound();
        mediador.InicioInbound = CifrasInbound(documentos: 6, empresas: 2);

        var cut = Renderizar(mediador);

        cut.WaitForAssertion(() => PendientesDelCierre(cut).Should().Equal(
            ("6 documentos por validar.", "/inbound/validacion"),
            ("2 Empresas contratistas con documentación pendiente.", "/inbound/documentacion-pendiente")));
        cut.Markup.Should().NotContain(NadaPendiente);
    }

    [Theory]
    [InlineData(0, null)]
    [InlineData(1, "1 documento por validar.")]
    [InlineData(null, "No se han podido contar los documentos por validar.")]
    public async Task Mientras_se_cuentan_los_documentos_el_cierre_espera_y_despues_dice_lo_que_hay(int? documentos, string? texto)
    {
        var mediador = PrepararInicioInbound();
        mediador.InicioInbound = CifrasInbound(documentos: null, empresas: 0);
        var recuento = new TaskCompletionSource<InicioInboundDto?>();
        mediador.RecuentoInboundPendiente = recuento.Task;
        var cut = Renderizar(mediador);
        cut.WaitForAssertion(() => PendientesDelCierre(cut).Should().Equal(("Contando los documentos por validar…", "/inbound/validacion")));
        cut.Markup.Should().NotContain(NadaPendiente);

        await cut.InvokeAsync(() => recuento.SetResult(CifrasInbound(documentos, empresas: null)));

        cut.WaitForAssertion(() => PendientesDelCierre(cut).Select(p => p.Texto).Should().Equal(texto is null ? [] : [texto]));
        if (texto is null)
            Cierre(cut).Should().Be(NadaPendiente);
        else
            cut.Markup.Should().NotContain(NadaPendiente);
    }

    [Fact]
    public void Si_no_se_sabe_a_quien_hay_que_reclamar_el_cierre_no_dice_que_no_hay_nada_pendiente()
    {
        var mediador = PrepararInicioInbound();
        mediador.InicioInbound = CifrasInbound(documentos: 0, empresas: null);

        var cut = Renderizar(mediador);

        cut.WaitForAssertion(() => Cierre(cut).Should().Be("No se han podido comprobar todos tus pendientes."));
    }

    [Theory]
    [InlineData(true, "No se han podido comprobar todos tus pendientes.")]
    [InlineData(false, NadaPendiente)]
    public void Sin_poder_saber_si_hay_linea_el_cierre_lo_dice_y_sin_linea_no_cambia(bool falla, string cierre)
    {
        var mediador = PrepararInicioInbound(linea: new LineaDePrueba { Vigente = false, Falla = falla });
        mediador.InicioInbound = CifrasInbound(documentos: 6, empresas: 2);

        var cut = Renderizar(mediador);

        cut.WaitForAssertion(() => Cierre(cut).Should().Be(cierre));
        PendientesDelCierre(cut).Should().BeEmpty();
    }

    [Fact]
    public void Reintentar_la_region_sustituye_la_comprobacion_fallida()
    {
        var linea = new LineaDePrueba { Vigente = false, Falla = true };
        var cut = Renderizar(PrepararInicioInbound(linea: linea));
        cut.WaitForAssertion(() => Cierre(cut).Should().Be("No se han podido comprobar todos tus pendientes."));

        linea.Falla = false;
        cut.Find("[data-limite-errores] button").Click();

        cut.WaitForAssertion(() => Cierre(cut).Should().Be(NadaPendiente));
    }

    [Fact]
    public void Lo_que_declara_un_componente_no_sustituye_ni_retira_lo_de_otro()
    {
        var pendientes = new PendientesDeInicio(() => { });
        var (uno, otro) = (pendientes.De(new object()), pendientes.De(new object()));
        var (requerimientos, validacion) = (new PendienteDeInicio("Requerimientos", "/r", "Ver"), new PendienteDeInicio("Validación", "/v", "Ver"));
        uno.EsperarRespuesta(true);
        otro.EsperarRespuesta(true);
        uno.Declarar(requerimientos);
        otro.Declarar(validacion);
        uno.EsperarRespuesta(false);

        pendientes.Declarados.Should().Equal(requerimientos, validacion);
        pendientes.SinRespuesta.Should().BeTrue("el otro sigue sin responder");

        otro.EsperarRespuesta(false);
        otro.Declarar();
        otro.MarcarSinComprobar(true);
        uno.MarcarSinComprobar(false);

        pendientes.Declarados.Should().Equal(requerimientos);
        pendientes.SinRespuesta.Should().BeFalse();
        pendientes.SinComprobar.Should().BeTrue();
    }

    private static InicioInboundDto CifrasInbound(int? documentos, int? empresas, int sinValorar = 0) =>
        new(new DateOnly(2026, 3, 2), documentos,
            empresas is { } total ? new ReclamacionesInicioInboundDto(total, 0, total, sinValorar) : null);

    private MediadorDeInicio PrepararInicioInbound(string rol = Roles.GestorCae, PapelActivo papel = PapelActivo.Inbound,
        LineaDePrueba? linea = null, bool habilitada = true, bool aviso = false, KpisDashboardDto? kpis = null)
    {
        var mediador = new MediadorDeInicio { Kpis = kpis ?? KpisACero() with { TrabajadoresActivos = 1 } };
        InboundServicios.Registrar(Services);
        Services.AddLogging();
        Services.AddSingleton<IAlertaOperativa>(new AlertaMudaDeInicio());
        Services.AddSingleton<IAvisoContratoTenantTec>(aviso ? new AvisosDePrueba(AvisoPendiente()) : new AvisosDePrueba());
        Services.AddSingleton<ILineaInboundVigente>(linea ?? new LineaDePrueba());
        Services.AddSingleton<IAutorizacionInbound>(new AutorizacionInbound(new UsuarioInbound(rol, papel)));
        Services.AddSingleton(Options.Create(new OpcionesValidacionInbound { Habilitado = habilitada }));
        Services.AddSingleton<ISender>(mediador);
        Services.AddSingleton<ICurrentUserService>(new UsuarioInbound(rol, papel));
        return mediador;
    }

    private sealed class LineaDePrueba : ILineaInboundVigente
    {
        public bool Vigente { get; set; } = true;
        public bool Falla { get; set; }

        public Task<bool> EstaVigenteAsync(CancellationToken cancellationToken = default) =>
            Falla ? throw new InvalidOperationException("Fallo de la línea Inbound") : Task.FromResult(Vigente);
    }

    private sealed class UsuarioInbound(string rol, PapelActivo papel) : ICurrentUserService
    {
        private readonly string _rolOrigen = rol;
        public string RolEfectivo { get; set; } = rol;

        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>(RolEfectivo);
        public Task<string?> ObtenerRolOrigenAsync() => Task.FromResult<string?>(_rolOrigen);
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
        public Task<PapelActivo> ObtenerPapelActivoAsync() => Task.FromResult(papel);
    }
}
