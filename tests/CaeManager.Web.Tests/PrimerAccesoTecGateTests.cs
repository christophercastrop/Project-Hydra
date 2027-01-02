using AngleSharp.Dom;
using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Cumplimiento.AceptacionContractual;
using CaeManager.Application.Cumplimiento.Commands.AceptarTerminos;
using CaeManager.Application.Cumplimiento.Queries.ObtenerEstadoAceptacionTerminos;
using CaeManager.Application.Inbound.ConsentimientoLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.ContinuarSinAutorizarLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.DarConsentimientoLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura.Queries.ObtenerAsignacionesContratoTec;
using CaeManager.Application.Inbound.ConsentimientoLectura.Queries.ObtenerPrimerAccesoTec;
using CaeManager.Application.Inbound.ConsentimientoLectura.Queries.ObtenerQuienLee;
using CaeManager.Domain.Common;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Components.Layout;
using CaeManager.Web.Features.Cumplimiento;
using CaeManager.Web.Features.Inbound;
using CaeManager.Web.Features.Inbound.TenantTec.Components;
using CaeManager.Web.Features.Inbound.TenantTec.Pages;
using CaeManager.Web.Features.Inbound.TenantTec.Servicios;
using FluentAssertions;
using MediatR;
using System.Security.Claims;
using CaeManager.Infrastructure.Identity;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// La ventana del primer acceso de la Empresa contratista: la casilla nace sin marcar y es opcional, cerrarla no responde nada,
/// y solo dice que se guardó lo que el servidor confirmó.
/// </summary>
public class PrimerAccesoTecGateTests : BunitContext
{
    private static readonly PrimerAccesoTecDto Pendiente =
        new(TextoAutorizacionUnica.Vigente.Version, new EmpresaAutorizanteTec("Montajes Moncayo S.L.", "B10380186"));

    private readonly MediatorFalso _mediador = new();
    private readonly ToastService _toasts = new();
    private readonly VentanasObligatorias _obligatorias;

    public PrimerAccesoTecGateTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddLogging();
        Services.AddSingleton<IMediator>(_mediador);
        Services.AddSingleton(_toasts);
        _obligatorias = new VentanasObligatorias(_mediador);
        Services.AddSingleton(_obligatorias);
        Services.AddMemoryCache();
        Services.AddSingleton<AvisoAutorizacionUnica>();
        // Lo que necesitan las dos ventanas obligatorias reales.
        this.AddBunitPersistentComponentState();
        Services.AddSingleton<IHttpContextAccessor>(new HttpContextAccessor());
    }

    [Fact]
    public void Se_abre_sin_documentos_contractuales_pendientes_con_la_casilla_sin_marcar_y_el_texto_provisional_avisado()
    {
        var cut = Render<PrimerAccesoTecGate>();

        cut.Find(".au-casilla input").HasAttribute("checked").Should().BeFalse();
        cut.Find(".au-cuerpo .alerta-info").TextContent.Should().Contain("Texto provisional");
        cut.Find("[role=dialog]").TextContent.Should().Contain("Montajes Moncayo S.L.");
        Boton(cut, "Continuar sin autorizar").HasAttribute("disabled").Should().BeFalse("se puede continuar sin autorizar");
        _mediador.Enviados.Should().BeEmpty("abrirla no responde nada");
    }

    [Fact]
    public void La_eleccion_es_explicita_y_cambiar_de_Empresa_exige_volver_a_marcar()
    {
        var primera = new EmpresaAutorizanteTec("Uno", "B10380186", Guid.NewGuid()) { RequiereEleccion = true };
        var segunda = new EmpresaAutorizanteTec("Dos", "B10380194", Guid.NewGuid()) { RequiereEleccion = true };
        _mediador.Pendiente = Pendiente with { Autorizante = null, OpcionesAutorizantes = [primera, segunda] };

        var cut = Render<PrimerAccesoTecGate>();
        cut.FindAll(".au-casilla input").Should().BeEmpty();
        cut.Find(".au-cuerpo select").Change(primera.EmpresaId.ToString());
        cut.Find(".au-casilla input").Change(true);
        cut.Find(".au-cuerpo select").Change(segunda.EmpresaId.ToString());
        cut.Find(".au-casilla input").HasAttribute("checked").Should().BeFalse();
        cut.Find(".au-casilla").TextContent.Should().Contain("Dos").And.NotContain("Uno");
        cut.Find(".au-casilla input").Change(true);
        Boton(cut, "Dar permiso").Click();
        _mediador.Enviados.Should().Equal(new DarConsentimientoLecturaCommand(Pendiente.VersionTexto, segunda, DesdePrimerAcceso: true));
    }

    [Fact]
    public void Sin_marcar_continua_y_marcada_autoriza_con_lo_que_se_mostro()
    {
        // Mutante: enviar siempre la autorización, o perder el origen de la ventana.
        var cut = Render<PrimerAccesoTecGate>();
        Boton(cut, "Continuar sin autorizar").Click();
        _mediador.Enviados.Should().Equal(new ContinuarSinAutorizarLecturaCommand(Pendiente.VersionTexto, Pendiente.Autorizante!));
        cut.FindAll("[role=dialog]").Should().BeEmpty();
        Toast().Should().Contain("Has continuado sin autorizar");

        _mediador.Enviados.Clear();
        var otra = Render<PrimerAccesoTecGate>();
        otra.Find(".au-casilla input").Change(true);
        Boton(otra, "Dar permiso").Click();
        _mediador.Enviados.Should().Equal(new DarConsentimientoLecturaCommand(Pendiente.VersionTexto, Pendiente.Autorizante!, DesdePrimerAcceso: true));
        otra.FindAll("[role=dialog]").Should().BeEmpty();
        Toast().Should().Contain("Autorización guardada");
    }

    [Theory]
    [InlineData("Decidir más tarde")]
    [InlineData("X")]
    public void Cerrarla_no_responde_nada_y_no_vuelve_al_navegar_en_la_misma_sesion_abierta(string como)
    {
        // Mutante: contar el cierre como una negativa.
        var cut = Render<PrimerAccesoTecGate>();
        (como == "X" ? cut.Find(".modal-cerrar") : Boton(cut, como)).Click();

        cut.FindAll("[role=dialog]").Should().BeEmpty();
        Navegar();
        cut.FindAll("[role=dialog]").Should().BeEmpty();
        _mediador.Enviados.Should().BeEmpty();
        _toasts.Mensajes.Should().BeEmpty();
        Render<PrimerAccesoTecGate>().FindAll("[role=dialog]").Should().ContainSingle("sin identificador de sesión no se comparte el cierre entre circuitos");
    }

    [Fact]
    public void Aplazar_sobrevive_a_la_recarga_solo_para_el_mismo_Tenant_y_la_misma_sesion_y_no_guarda_respuesta()
    {
        var tenant = new TenantConAviso();
        Services.AddSingleton<ITenantActual>(tenant);
        var usuario = Guid.NewGuid();
        var sesion = Guid.NewGuid();
        IRenderedComponent<PrimerAccesoTecGate> Abrir(Guid sid, Guid? otraCuenta = null)
        {
            var principal = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, (otraCuenta ?? usuario).ToString()),
                new Claim(SignInManagerCuentaDesactivada.ClaimSid, sid.ToString("N"))
            ], "cookie"));
            return Render<PrimerAccesoTecGate>(p => p.AddCascadingValue(Task.FromResult(new AuthenticationState(principal))));
        }

        var banda = Render<Microsoft.AspNetCore.Components.Sections.SectionOutlet>(p => p.Add(x => x.SectionName, "aviso-entrada"));
        var primera = Abrir(sesion);
        Boton(primera, "Decidir más tarde").Click();
        banda.Find("[data-aviso-sistema] a").GetAttribute("href").Should().Be("/inbound/quien-lee");
        _obligatorias.HayAlguna.Should().BeFalse();
        Navegar();
        primera.FindAll("[role=dialog]").Should().BeEmpty();
        Services.GetRequiredService<NavigationManager>().NavigateTo("/inbound/quien-lee");
        banda.WaitForAssertion(() => banda.FindAll("[data-aviso-sistema]").Should().BeEmpty());
        primera.Instance.Dispose();
        Navegar();
        var recarga = Abrir(sesion);
        recarga.FindAll("[role=dialog]").Should().BeEmpty();
        banda.Find("[data-aviso-sistema]").TextContent.Should().Contain("autorización única");
        Abrir(sesion, Guid.NewGuid()).FindAll("[role=dialog]").Should().ContainSingle();
        Abrir(Guid.NewGuid()).FindAll("[role=dialog]").Should().ContainSingle();
        _mediador.Pendiente = Pendiente with { VersionTexto = "otra-version" };
        Abrir(sesion).FindAll("[role=dialog]").Should().ContainSingle();
        _mediador.Pendiente = Pendiente;
        tenant.TenantId = Guid.NewGuid();
        Abrir(sesion).FindAll("[role=dialog]").Should().ContainSingle();
        _mediador.Enviados.Should().BeEmpty();
    }

    [Fact]
    public void Sin_identificador_de_sesion_el_aplazamiento_local_no_sigue_al_otro_Tenant_propietario()
    {
        var tenant = new TenantConAviso();
        Services.AddSingleton<ITenantActual>(tenant);
        var cut = Render<PrimerAccesoTecGate>();
        Boton(cut, "Decidir más tarde").Click();
        tenant.TenantId = Guid.NewGuid();
        Navegar();
        cut.WaitForAssertion(() => cut.FindAll("[role=dialog]").Should().ContainSingle());
        _mediador.Enviados.Should().BeEmpty();
    }

    private static Task<AuthenticationState> CuentaSinSid() => Task.FromResult(new AuthenticationState(
        new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString())], "cookie"))));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Cambiar_de_cuenta_sin_navegar_no_hereda_la_casilla_ni_el_aplazamiento(bool aplazar)
    {
        Services.AddSingleton<ITenantActual>(new TenantConAviso());
        var marco = Render<CascadingValue<Task<AuthenticationState>>>(p => p
            .Add(c => c.Value, CuentaSinSid()).AddChildContent<PrimerAccesoTecGate>(_ => { }));
        var primera = marco.FindComponent<PrimerAccesoTecGate>();
        if (aplazar)
        {
            Boton(primera, "Decidir más tarde").Click();
            primera.FindAll("[role=dialog]").Should().BeEmpty();
        }
        else
            primera.Find(".au-casilla input").Change(true);

        marco.Render(p => p.Add(c => c.Value, CuentaSinSid()).AddChildContent<PrimerAccesoTecGate>(_ => { }));

        var segunda = marco.FindComponent<PrimerAccesoTecGate>();
        segunda.Instance.Should().BeSameAs(primera.Instance);
        Boton(segunda, "Continuar sin autorizar").HasAttribute("disabled").Should().BeFalse();
        _mediador.Enviados.Should().BeEmpty();
    }

    [Fact]
    public async Task La_oferta_en_vuelo_de_otra_cuenta_no_aparece_si_la_nueva_no_puede_responder()
    {
        Services.AddSingleton<ITenantActual>(new TenantConAviso());
        var anterior = _mediador.PrimerAccesoEnVuelo = new TaskCompletionSource<PrimerAccesoTecDto?>();
        var marco = Render<CascadingValue<Task<AuthenticationState>>>(p => p
            .Add(c => c.Value, CuentaSinSid()).AddChildContent<PrimerAccesoTecGate>(_ => { }));
        _mediador.Pendiente = null;
        marco.Render(p => p.Add(c => c.Value, CuentaSinSid()).AddChildContent<PrimerAccesoTecGate>(_ => { }));
        _obligatorias.HayAlguna.Should().BeFalse();

        await marco.InvokeAsync(() => anterior.SetResult(Pendiente));
        await marco.InvokeAsync(() => { });
        marco.FindAll("[role=dialog]").Should().BeEmpty();
        _mediador.Enviados.Should().BeEmpty();
    }

    [Fact]
    public async Task Aplazar_mientras_se_relee_no_descarta_la_retirada_de_la_oferta_ni_cede_el_turno_antes()
    {
        var banda = Render<Microsoft.AspNetCore.Components.Sections.SectionOutlet>(p => p.Add(x => x.SectionName, "aviso-entrada"));
        var cut = Render<PrimerAccesoTecGate>();
        var nueva = _mediador.PrimerAccesoEnVuelo = new TaskCompletionSource<PrimerAccesoTecDto?>();
        Navegar();
        Boton(cut, "Decidir más tarde").Click();
        _obligatorias.HayAlguna.Should().BeTrue();
        banda.Find("[data-aviso-sistema]");

        await cut.InvokeAsync(() => nueva.SetResult(null));
        banda.WaitForAssertion(() => banda.FindAll("[data-aviso-sistema]").Should().BeEmpty());
        cut.WaitForAssertion(() => _obligatorias.HayAlguna.Should().BeFalse());
        _mediador.Enviados.Should().BeEmpty();
    }

    [Fact]
    public void El_aviso_desaparece_al_ir_a_Quien_lee_y_no_vuelve_si_ya_no_hay_oferta()
    {
        var banda = Render<Microsoft.AspNetCore.Components.Sections.SectionOutlet>(p => p.Add(x => x.SectionName, "aviso-entrada"));
        var cut = Render<PrimerAccesoTecGate>();
        Boton(cut, "Decidir más tarde").Click();
        banda.Find("[data-aviso-sistema] a");
        Services.GetRequiredService<NavigationManager>().NavigateTo("/inbound/quien-lee");
        banda.WaitForAssertion(() => banda.FindAll("[data-aviso-sistema]").Should().BeEmpty());
        _mediador.Pendiente = null;
        Navegar();
        banda.FindAll("[data-aviso-sistema]").Should().BeEmpty();
        cut.FindAll("[role=dialog]").Should().BeEmpty();
        _mediador.Enviados.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true, true, "Autorización guardada")]
    [InlineData(true, false, "No se ha guardado tu respuesta")]
    [InlineData(false, true, "Has continuado sin autorizar")]
    public async Task Cerrarla_mientras_guarda_no_calla_en_que_quedo(bool marcada, bool seGuarda, string mensaje)
    {
        // Mutante: aceptar el cierre con la respuesta en curso; la autorización quedaba dada sin decirlo.
        var enVuelo = _mediador.EnVuelo = new TaskCompletionSource();
        _mediador.Responder = () => seGuarda ? Result.Exito() : Result.Fallo(Error.Crear("Otro", "texto interno"));
        var cut = Render<PrimerAccesoTecGate>();
        if (marcada)
            cut.Find(".au-casilla input").Change(true);
        var guardado = Boton(cut, marcada ? "Dar permiso" : "Continuar sin autorizar").ClickAsync(new MouseEventArgs());

        // La X no cierra mientras guarda (salvo que tarde); un cierre que llegue por otra vía tampoco puede callar el resultado.
        cut.Find(".modal-cerrar").HasAttribute("aria-disabled").Should().BeTrue();
        await cut.InvokeAsync(() => cut.FindComponent<Modal>().Instance.VisibleChanged.InvokeAsync(false));
        cut.FindAll("[role=dialog]").Should().ContainSingle("todavía no se sabe si se guardó");

        enVuelo.SetResult();
        await guardado;

        cut.FindAll("[role=dialog]").Should().HaveCount(seGuarda ? 0 : 1);
        (seGuarda ? Toast() : cut.Find("[role=dialog]").TextContent).Should().Contain(mensaje);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Espera_a_las_ventanas_obligatorias_y_sale_al_cerrarse_la_ultima(bool terminos)
    {
        _mediador.DebeAceptarTerminos = terminos;
        _mediador.Contractuales = terminos ? [] : [new("Condiciones", "Condiciones generales", "1.0", new string('a', 64))];
        _obligatorias.Marcar(this, abierta: true);
        var cut = Render<PrimerAccesoTecGate>();
        cut.FindAll("[role=dialog]").Should().BeEmpty();

        _mediador.DebeAceptarTerminos = false;
        _mediador.Contractuales = [];
        _obligatorias.Marcar(this, abierta: false);

        cut.WaitForAssertion(() => cut.FindAll("[role=dialog]").Should().ContainSingle());
    }

    [Fact]
    public void Con_la_ventana_contractual_bloqueada_por_un_fallo_no_sale_aunque_la_base_ya_no_tenga_nada_pendiente()
    {
        // Mutante: preguntar solo a la base. La primera consulta falla y la segunda, la de esta ventana, ya dice que no queda nada.
        _mediador.FallosContractuales = 1;
        var cut = RenderEntrada();
        Dialogos(cut).Should().ContainSingle().Which.Should().NotContain("Autorización única");

        cut.FindAll("[role=dialog] button, [role=alertdialog] button").Single(b => b.TextContent.Trim() == "Reintentar").Click();

        cut.WaitForAssertion(() => Dialogos(cut).Should().ContainSingle().Which.Should().Contain("Autorización única"));
    }

    [Fact]
    public void Con_los_documentos_contractuales_abiertos_no_sale_aunque_otra_pestana_los_acepte()
    {
        _mediador.Contractuales = [new("Condiciones", "Condiciones generales", "1.0", new string('a', 64))];
        var cut = RenderEntrada();

        _mediador.Contractuales = [];
        Navegar();

        Dialogos(cut).Should().ContainSingle().Which.Should().Contain("Condiciones generales");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Espera_a_la_primera_consulta_de_la_ventana_contractual(bool falla)
    {
        // Mutante: no contar como abierta la que aún no sabe si lo está; las dos quedarían a la vez en pantalla.
        var enVuelo = _mediador.ContractualEnVuelo = new TaskCompletionSource<IReadOnlyList<DocumentoContractualPendienteDto>>();
        var cut = RenderEntrada();
        Dialogos(cut).Should().BeEmpty();

        if (falla)
            enVuelo.SetException(new InvalidOperationException("base caída"));
        else
            enVuelo.SetResult([]);

        cut.WaitForAssertion(() => Dialogos(cut).Should().ContainSingle());
        Dialogos(cut).Single().Contains("Autorización única").Should().Be(!falla);
    }

    [Fact]
    public void Al_retirarse_la_seleccion_espera_a_que_la_contractual_vuelva_a_consultar()
    {
        // Mutante: no contar como abierta la ventana que está releyendo lo del Tenant nuevo.
        var tenant = new TenantConAviso();
        Services.AddSingleton<ITenantActual>(tenant);
        var cut = RenderEntrada();
        cut.WaitForAssertion(() => Dialogos(cut).Should().ContainSingle());
        var enVuelo = _mediador.ContractualEnVuelo = new TaskCompletionSource<IReadOnlyList<DocumentoContractualPendienteDto>>();

        tenant.Retirar();
        cut.WaitForAssertion(() => Dialogos(cut).Should().BeEmpty());
        enVuelo.SetException(new InvalidOperationException("base caída"));

        cut.WaitForAssertion(() => Dialogos(cut).Should().ContainSingle().Which.Should().NotContain("Autorización única"));
    }

    [Fact]
    public void Si_una_obligatoria_se_abre_despues_se_oculta_hasta_que_se_cierre()
    {
        var cut = Render<PrimerAccesoTecGate>();
        cut.FindAll("[role=dialog]").Should().ContainSingle();

        _obligatorias.Marcar(this, abierta: true);
        cut.WaitForAssertion(() => cut.FindAll("[role=dialog]").Should().BeEmpty());
        _obligatorias.Marcar(this, abierta: false);

        cut.WaitForAssertion(() => cut.FindAll("[role=dialog]").Should().ContainSingle());
        _mediador.Enviados.Should().BeEmpty();
    }

    [Theory]
    [InlineData("guardada")]
    [InlineData("incierta")]
    [InlineData("ya la dio otra cuenta")]
    public void Al_autorizar_con_Quien_lee_mis_documentos_abierta_la_pagina_se_actualiza(string respuesta)
    {
        // Mutante: no avisar. La página seguía diciendo «Sin conceder» y ofreciendo autorizar hasta recargar.
        Services.AddScoped<IQuienLeeTenantTec, QuienLeeTenantTecConBackend>();
        _mediador.Responder = () =>
        {
            _mediador.Concedida = true;
            return respuesta switch
            {
                "guardada" => Result.Exito(),
                "incierta" => throw new InvalidOperationException("conexión perdida"),
                _ => Result.Fallo(ConsentimientoLecturaErrores.YaDado),
            };
        };
        var pagina = Render<QuienLeeMisDocumentos>();
        pagina.Find(".ql-autorizacion").TextContent.Should().Contain("Sin conceder");
        var ventana = Render<PrimerAccesoTecGate>();

        ventana.Find(".au-casilla input").Change(true);
        Boton(ventana, "Dar permiso").Click();

        pagina.WaitForAssertion(() =>
        {
            pagina.Find(".ql-autorizacion").TextContent.Should().NotContain("Sin conceder");
            pagina.FindAll(".ql-autorizacion button").Select(b => b.TextContent.Trim()).Should().Equal("Revocar la autorización única");
        });
    }

    [Fact]
    public void Mientras_relee_no_deja_abrir_la_autorizacion_con_los_datos_de_antes()
    {
        // Mutantes: repintar solo al terminar, o dejar abrir el diálogo durante la lectura.
        Services.AddScoped<IQuienLeeTenantTec, QuienLeeTenantTecConBackend>();
        var pagina = Render<QuienLeeMisDocumentos>();
        var autorizar = pagina.FindComponents<Boton>().Single(b => b.Markup.Contains("Autorizar")).Instance.OnClick;
        var segunda = _mediador.QuienLeeEnVuelo = new TaskCompletionSource<QuienLeeDto>();

        Services.GetRequiredService<AvisoAutorizacionUnica>().Avisar();

        pagina.FindAll(".ql-autorizacion button").Should().BeEmpty("está leyendo");
        // El clic que el navegador mandó antes de enterarse.
        pagina.InvokeAsync(() => autorizar.InvokeAsync());
        pagina.FindAll("[role=dialog]").Should().BeEmpty("lo que enseñaría es de la lectura anterior");
        pagina.InvokeAsync(() => segunda.SetResult(MediatorFalso.Panorama(concedida: true)));
        pagina.WaitForAssertion(() => pagina.Find(".ql-autorizacion").TextContent.Should().NotContain("Sin conceder"));
        pagina.FindAll("[role=dialog]").Should().BeEmpty();
    }

    [Theory]
    [InlineData("la autorización", "cerrar")]
    [InlineData("la autorización", "continuar")]
    [InlineData("el contrato", "cerrar")]
    [InlineData("el contrato", "continuar")]
    public void En_Inicio_sale_primero_la_autorizacion_y_al_cerrarla_la_confirmacion_del_Cliente(string primeroResponde, string como)
    {
        // Mutante: que cada una se abra cuando llega su consulta; con las dos pendientes se veían a la vez.
        var contratos = new AvisosFalsos();
        Services.AddSingleton<IAvisoContratoTenantTec>(contratos);
        var acceso = _mediador.PrimerAccesoEnVuelo = new TaskCompletionSource<PrimerAccesoTecDto?>();
        var cut = RenderInicio();

        if (primeroResponde == "la autorización")
        {
            cut.InvokeAsync(() => acceso.SetResult(Pendiente));
            cut.WaitForAssertion(() => Dialogos(cut).Should().ContainSingle());
            cut.InvokeAsync(contratos.Responder);
        }
        else
        {
            cut.InvokeAsync(contratos.Responder);
            cut.Render();
            Dialogos(cut).Should().BeEmpty("todavía no se sabe si hay que ofrecer la autorización");
            cut.InvokeAsync(() => acceso.SetResult(Pendiente));
        }

        cut.WaitForAssertion(() => Dialogos(cut).Should().ContainSingle().Which.Should().Contain("Autorización única"));
        cut.FindAll("button").First(b => b.TextContent.Trim() == (como == "cerrar" ? "Decidir más tarde" : "Continuar sin autorizar")).Click();

        cut.WaitForAssertion(() => Dialogos(cut).Should().ContainSingle().Which.Should().Contain("Cliente de prueba")
            .And.NotContain("Autorización única"));
    }

    [Theory]
    [InlineData("falla")]
    [InlineData("no le toca")]
    public void Si_la_autorizacion_no_sale_el_aviso_de_contrato_no_se_queda_esperando(string caso)
    {
        // Mutante: no ceder el turno cuando la consulta falla.
        var contratos = new AvisosFalsos();
        Services.AddSingleton<IAvisoContratoTenantTec>(contratos);
        var acceso = _mediador.PrimerAccesoEnVuelo = new TaskCompletionSource<PrimerAccesoTecDto?>();
        var cut = RenderInicio();
        cut.InvokeAsync(contratos.Responder);
        cut.Render();
        Dialogos(cut).Should().BeEmpty();

        if (caso == "falla")
            acceso.SetException(new InvalidOperationException("base caída"));
        else
            acceso.SetResult(null);

        cut.WaitForAssertion(() => Dialogos(cut).Should().ContainSingle().Which.Should().Contain("Cliente de prueba"));
    }

    [Fact]
    public void Si_la_ventana_de_terminos_no_pudo_leer_no_sale_nada_opcional()
    {
        // Mutante: tomar el fallo por términos aceptados.
        var contratos = new AvisosFalsos();
        Services.AddSingleton<IAvisoContratoTenantTec>(contratos);
        _mediador.FallosTerminos = 1;
        var cut = RenderEntradaEnInicio();
        cut.InvokeAsync(contratos.Responder);
        cut.Render();
        Dialogos(cut).Should().BeEmpty();

        Navegar();
        cut.Render();
        Dialogos(cut).Should().BeEmpty();
    }

    [Fact]
    public void Con_los_terminos_resueltos_las_mismas_ventanas_si_salen_por_turno()
    {
        // Control de la prueba anterior.
        var contratos = new AvisosFalsos();
        Services.AddSingleton<IAvisoContratoTenantTec>(contratos);
        var cut = RenderEntradaEnInicio();
        cut.InvokeAsync(contratos.Responder);

        cut.WaitForAssertion(() => Dialogos(cut).Should().ContainSingle().Which.Should().Contain("Autorización única"));
        cut.FindAll("button").First(b => b.TextContent.Trim() == "Decidir más tarde").Click();
        cut.WaitForAssertion(() => Dialogos(cut).Should().ContainSingle().Which.Should().Contain("Cliente de prueba"));
    }

    [Theory]
    [InlineData("entrada directa")]
    [InlineData("navega con la consulta en curso")]
    [InlineData("navega con la ventana abierta")]
    public void En_Quien_lee_mis_documentos_no_hay_dos_dialogos_de_autorizacion(string caso)
    {
        // Mutantes: no mirar la ruta, o conservar lo leído allí: al salir se vería una oferta que la página pudo dejar respondida.
        Services.AddScoped<IQuienLeeTenantTec, QuienLeeTenantTecConBackend>();
        var navegacion = Services.GetRequiredService<NavigationManager>();
        var acceso = caso == "navega con la ventana abierta" ? null
            : _mediador.PrimerAccesoEnVuelo = new TaskCompletionSource<PrimerAccesoTecDto?>();
        if (caso == "entrada directa")
            navegacion.NavigateTo("/inbound/quien-lee?desde=correo");
        var ventana = Render<PrimerAccesoTecGate>();
        if (caso != "entrada directa")
            navegacion.NavigateTo("/inbound/quien-lee");
        var pagina = Render<QuienLeeMisDocumentos>();
        pagina.Find(".ql-autorizacion button").Click();

        ventana.InvokeAsync(() => acceso?.TrySetResult(Pendiente));
        ventana.Render();

        ventana.FindAll("[role=dialog]").Should().BeEmpty();
        pagina.FindAll("[role=dialog]").Should().ContainSingle("la página ya es donde se autoriza");

        var alSalir = _mediador.PrimerAccesoEnVuelo = new TaskCompletionSource<PrimerAccesoTecDto?>();
        Navegar();
        ventana.Render();
        ventana.FindAll("[role=dialog]").Should().BeEmpty("todavía no se sabe si la página ya lo resolvió");
        ventana.InvokeAsync(() => alSalir.SetResult(Pendiente));
        ventana.WaitForAssertion(() => ventana.FindAll("[role=dialog]").Should().ContainSingle("al salir se vuelve a ofrecer"));
    }

    [Theory]
    [InlineData("guardada", "Has continuado sin autorizar")]
    [InlineData("rechazada", "No se ha guardado tu respuesta")]
    [InlineData("incierta", "No hemos podido confirmar el resultado")]
    public async Task Si_llega_a_Quien_lee_mis_documentos_mientras_guarda_la_ventana_sigue_y_la_pagina_no_abre_la_otra(string respuesta, string mensaje)
    {
        // Mutantes: ocultarla por la ruta con la respuesta en curso; abrir la otra autorización entretanto; o dejarla al terminar.
        Services.AddScoped<IQuienLeeTenantTec, QuienLeeTenantTecConBackend>();
        var enVuelo = _mediador.EnVuelo = new TaskCompletionSource();
        _mediador.Responder = () => respuesta switch
        {
            "guardada" => Result.Exito(),
            "rechazada" => Result.Fallo(Error.Crear("Otro", "texto interno")),
            _ => throw new InvalidOperationException("conexión perdida"),
        };
        var ventana = Render<PrimerAccesoTecGate>();
        var guardado = Boton(ventana, "Continuar sin autorizar").ClickAsync(new MouseEventArgs());
        Services.GetRequiredService<NavigationManager>().NavigateTo("/inbound/quien-lee");
        var pagina = Render<QuienLeeMisDocumentos>();
        ventana.Render();

        ventana.Find("[role=dialog]").GetAttribute("aria-modal").Should().Be("true");
        pagina.Find(".ql-autorizacion button").HasAttribute("disabled").Should().BeTrue();
        // Una pulsación que ya venía de camino cuando se deshabilitó.
        var autorizar = pagina.FindComponents<Boton>().Single(b => b.Markup.Contains("Autorizar"));
        await pagina.InvokeAsync(() => autorizar.Instance.OnClick.InvokeAsync(new MouseEventArgs()));
        pagina.FindAll("[role=dialog]").Should().BeEmpty("hay otra respuesta guardándose");

        enVuelo.SetResult();
        await guardado;

        ventana.FindAll("[role=dialog]").Should().BeEmpty("terminada la respuesta, en esta página se autoriza a mano");
        if (respuesta == "guardada")
            Toast().Should().Contain(mensaje);

        pagina.Find(".ql-autorizacion button").Click();
        pagina.FindAll("[role=dialog]").Should().ContainSingle("resuelta la primera, la página ya deja autorizar");
        _mediador.Enviados.Should().ContainSingle();
        if (respuesta == "guardada")
            return;

        Navegar();
        ventana.WaitForAssertion(() => ventana.Find("[role=dialog]").TextContent.Should().Contain(mensaje, "el motivo no se pierde"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Si_se_desecha_mientras_guarda_la_otra_via_espera_a_que_termine_el_envio(bool lanza)
    {
        // Mutante: apagar el envío al desecharse. Sigue vivo, y su respuesta cerraría el diálogo que se abriera entretanto.
        Services.AddScoped<IQuienLeeTenantTec, QuienLeeTenantTecConBackend>();
        var enVuelo = _mediador.EnVuelo = new TaskCompletionSource();
        if (lanza)
            _mediador.Responder = () => throw new InvalidOperationException("conexión perdida");
        var ventana = Render<PrimerAccesoTecGate>();
        var guardado = Boton(ventana, "Continuar sin autorizar").ClickAsync(new MouseEventArgs());
        var pagina = Render<QuienLeeMisDocumentos>();

        ventana.Instance.Dispose();
        pagina.Render();
        pagina.Find(".ql-autorizacion button").HasAttribute("disabled").Should().BeTrue();

        enVuelo.SetResult();
        await guardado;

        pagina.Find(".ql-autorizacion button").Click();
        pagina.FindAll("[role=dialog]").Should().ContainSingle();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Lo_obligatorio_sin_resolver_solo_lo_libera_una_lectura_favorable_aunque_ya_no_haya_oferta(
        bool noSePuedeComprobar, bool fallaLaOferta)
    {
        // Mutante: no volver a mirar lo obligatorio si la segunda consulta no trae nada que ofrecer.
        var contratos = new AvisosFalsos();
        Services.AddSingleton<IAvisoContratoTenantTec>(contratos);
        _mediador.DebeAceptarTerminos = !noSePuedeComprobar;
        _mediador.FallosTerminos = noSePuedeComprobar ? int.MaxValue : 0;
        var cut = RenderInicio();
        cut.InvokeAsync(contratos.Responder);
        cut.Render();
        Dialogos(cut).Should().BeEmpty();

        _mediador.Pendiente = null;
        _mediador.FallaLaConsulta = fallaLaOferta;
        Navegar();
        cut.Render();
        Dialogos(cut).Should().BeEmpty("sigue sin constar lo obligatorio");
        _obligatorias.HayAlguna.Should().BeTrue();

        _mediador.DebeAceptarTerminos = false;
        _mediador.FallosTerminos = 0;
        Navegar();
        cut.WaitForAssertion(() => Dialogos(cut).Should().ContainSingle().Which.Should().Contain("Cliente de prueba"));
    }

    [Theory]
    [InlineData("faltan los términos")]
    [InlineData("no se pueden comprobar")]
    [InlineData("faltan los documentos contractuales")]
    [InlineData("no se pueden comprobar los documentos contractuales")]
    public void Con_una_oferta_que_no_puede_salir_el_aviso_de_contrato_tampoco_se_adelanta(string caso)
    {
        // Mutante: ceder el turno. Al navegar se vuelve a mirar, y con lo obligatorio resuelto salen por orden en esta misma carga.
        var contratos = new AvisosFalsos();
        Services.AddSingleton<IAvisoContratoTenantTec>(contratos);
        _mediador.DebeAceptarTerminos = caso == "faltan los términos";
        _mediador.FallosTerminos = caso == "no se pueden comprobar" ? 1 : 0;
        if (caso == "faltan los documentos contractuales")
            _mediador.Contractuales = [new("Condiciones", "Condiciones generales", "1.0", new string('a', 64))];
        _mediador.FallosContractuales = caso == "no se pueden comprobar los documentos contractuales" ? 1 : 0;
        var cut = RenderInicio();
        cut.InvokeAsync(contratos.Responder);
        cut.Render();
        Dialogos(cut).Should().BeEmpty();

        _mediador.DebeAceptarTerminos = false;
        _mediador.Contractuales = [];
        Navegar();

        cut.WaitForAssertion(() => Dialogos(cut).Should().ContainSingle().Which.Should().Contain("Autorización única"));
    }

    [Fact]
    public void Dos_respuestas_contractuales_en_orden_inverso_solo_cuenta_la_vigente()
    {
        // Mutante: que la respuesta antigua, con documentos pendientes, retire la oferta o retenga el turno.
        var antigua = _mediador.ContractualEnVuelo = new TaskCompletionSource<IReadOnlyList<DocumentoContractualPendienteDto>>();
        var cut = Render<PrimerAccesoTecGate>();
        Navegar();
        cut.WaitForAssertion(() => cut.FindAll("[role=dialog]").Should().ContainSingle());

        cut.InvokeAsync(() => antigua.SetResult([new("Condiciones", "Condiciones generales", "1.0", new string('a', 64))]));
        cut.Render();
        cut.FindAll("[role=dialog]").Should().ContainSingle();
        _obligatorias.HayObligatoria.Should().BeFalse();
        Boton(cut, "Decidir más tarde").Click();
        cut.WaitForAssertion(() => _obligatorias.HayAlguna.Should().BeFalse("nadie más retiene el turno"));
    }

    [Fact]
    public void Tras_aceptar_los_terminos_la_autorizacion_sale_en_la_misma_carga()
    {
        _mediador.DebeAceptarTerminos = true;
        var cut = RenderEntrada();
        Dialogos(cut).Should().ContainSingle().Which.Should().NotContain("Autorización única");

        cut.Find("label.campo-checkbox input[type=checkbox]").Change(true);
        _mediador.DebeAceptarTerminos = false;
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Aceptar y continuar").Click();

        cut.WaitForAssertion(() => Dialogos(cut).Should().ContainSingle().Which.Should().Contain("Autorización única"));
    }

    [Fact]
    public async Task Si_los_terminos_fallan_al_prerenderizar_y_el_circuito_los_lee_la_autorizacion_sale()
    {
        // Mutante: una marca que sobreviva a la ventana que falló. Al desecharse la del prerenderizado, la del circuito vuelve a leer.
        _mediador.FallosTerminos = 1;
        Render<AceptacionTerminosGate>();
        _obligatorias.HayObligatoria.Should().BeTrue("no consta que estén aceptados");
        await DisposeComponentsAsync();

        var cut = RenderEntrada();

        cut.WaitForAssertion(() => Dialogos(cut).Should().ContainSingle().Which.Should().Contain("Autorización única"));
    }

    [Fact]
    public void Una_consulta_anterior_no_cede_el_turno_mientras_hay_una_obligatoria()
    {
        // Mutante: no dar por vieja la consulta en vuelo al abrirse la obligatoria. Al cerrarse esta, un aviso se adelantaría.
        var alCerrarse = new List<bool>();
        _obligatorias.Cambio += () =>
        {
            if (!_obligatorias.HayObligatoria)
                alCerrarse.Add(_obligatorias.HayAlguna);
        };
        var anterior = _mediador.PrimerAccesoEnVuelo = new TaskCompletionSource<PrimerAccesoTecDto?>();
        var cut = Render<PrimerAccesoTecGate>();
        _obligatorias.Marcar(this, abierta: true);
        cut.InvokeAsync(() => anterior.SetResult(null));
        cut.InvokeAsync(() => { });
        alCerrarse.Clear();

        _obligatorias.Marcar(this, abierta: false);

        alCerrarse.Should().NotBeEmpty();
        alCerrarse[0].Should().BeTrue("todavía no sabe si hay algo que ofrecer");
        cut.WaitForAssertion(() => cut.FindAll("[role=dialog]").Should().ContainSingle());
    }

    [Fact]
    public void Si_la_seleccion_se_retira_durante_la_primera_lectura_la_contractual_sigue_contando_hasta_releer()
    {
        // Mutante: que la primera lectura, ya vieja, la dé por cerrada al terminar.
        var tenant = new TenantConAviso();
        Services.AddSingleton<ITenantActual>(tenant);
        var primera = _mediador.ContractualEnVuelo = new TaskCompletionSource<IReadOnlyList<DocumentoContractualPendienteDto>>();
        var cut = RenderEntrada();
        var segunda = _mediador.ContractualEnVuelo = new TaskCompletionSource<IReadOnlyList<DocumentoContractualPendienteDto>>();
        tenant.Retirar();

        cut.InvokeAsync(() => primera.SetResult([]));
        cut.InvokeAsync(() => { });

        _obligatorias.HayObligatoria.Should().BeTrue("falta saber qué le falta al Tenant al que se ha vuelto");
        Dialogos(cut).Should().BeEmpty();
        cut.InvokeAsync(() => segunda.SetResult([]));
        cut.WaitForAssertion(() => Dialogos(cut).Should().ContainSingle().Which.Should().Contain("Autorización única"));
    }

    [Fact]
    public async Task Una_retirada_que_llega_al_desecharse_no_deja_marcada_la_contractual()
    {
        // Mutante: reconsultar ya desechada. Nadie volvería a desmarcarla, y lo que espera su turno no saldría hasta recargar.
        var tenant = new TenantConAviso();
        Services.AddSingleton<ITenantActual>(tenant);
        var cut = Render<AceptacionContractualGate>();
        cut.WaitForAssertion(() => _obligatorias.HayObligatoria.Should().BeFalse());
        // Sin terminar: aquí el componente sigue montado, y un repintado posterior taparía la marca que quedó.
        _mediador.ContractualEnVuelo = new TaskCompletionSource<IReadOnlyList<DocumentoContractualPendienteDto>>();

        await cut.InvokeAsync(() =>
        {
            // Desde otro hilo, la reconsulta queda en la cola del despachador, detrás del desecho.
            Task.Run(tenant.Retirar).Wait();
            cut.Instance.Dispose();
        });
        // Entra en la misma cola, detrás de la reconsulta.
        await cut.InvokeAsync(() => { });

        _obligatorias.HayObligatoria.Should().BeFalse();
    }

    [Fact]
    public void Reserva_el_turno_al_montarse_y_no_despues_de_pintarse()
    {
        // Mutante: marcarlo solo tras el primer pintado. Lo que se monta en la misma pasada ya habría pintado sin esperarla.
        Render(b =>
        {
            b.OpenComponent<PrimerAccesoTecGate>(0);
            b.CloseComponent();
            b.OpenComponent<Sonda>(1);
            b.AddAttribute(2, nameof(Sonda.AlMontarse), (Action)(() => _obligatorias.HayAlguna.Should().BeTrue()));
            b.CloseComponent();
        }).FindComponent<Sonda>().Instance.Montada.Should().BeTrue();
    }

    private sealed class Sonda : ComponentBase
    {
        [Parameter] public Action AlMontarse { get; set; } = () => { };
        public bool Montada { get; private set; }
        protected override void OnInitialized()
        {
            AlMontarse();
            Montada = true;
        }
    }

    [Fact]
    public void El_aviso_de_contrato_espera_tambien_a_las_obligatorias()
    {
        var contratos = new AvisosFalsos();
        Services.AddSingleton<IAvisoContratoTenantTec>(contratos);
        _mediador.Pendiente = null;
        _obligatorias.Marcar(this, abierta: true);
        var cut = RenderInicio();
        cut.InvokeAsync(contratos.Responder);
        cut.Render();
        Dialogos(cut).Should().BeEmpty();

        _obligatorias.Marcar(this, abierta: false);

        cut.WaitForAssertion(() => Dialogos(cut).Should().ContainSingle().Which.Should().Contain("Cliente de prueba"));
    }

    [Fact]
    public void Una_lectura_anterior_que_llega_tarde_no_pisa_la_de_despues_de_autorizar()
    {
        // Mutante: guardar cada lectura al llegar, sin mirar si ya hay una posterior.
        Services.AddScoped<IQuienLeeTenantTec, QuienLeeTenantTecConBackend>();
        var lenta = _mediador.QuienLeeEnVuelo = new TaskCompletionSource<QuienLeeDto>();
        var pagina = Render<QuienLeeMisDocumentos>();

        _mediador.Concedida = true;
        Services.GetRequiredService<AvisoAutorizacionUnica>().Avisar();
        pagina.WaitForAssertion(() => pagina.Find(".ql-autorizacion").TextContent.Should().NotContain("Sin conceder"));
        pagina.InvokeAsync(() => lenta.SetResult(MediatorFalso.Panorama(concedida: false)));

        pagina.Render();
        pagina.Find(".ql-autorizacion").TextContent.Should().NotContain("Sin conceder");
    }

    [Fact]
    public void Al_poder_haber_cambiado_se_cierra_el_dialogo_que_la_pagina_tenia_abierto()
    {
        // Mutante: dejarlo abierto, con una oferta de antes de la respuesta.
        Services.AddScoped<IQuienLeeTenantTec, QuienLeeTenantTecConBackend>();
        var pagina = Render<QuienLeeMisDocumentos>();
        pagina.Find(".ql-autorizacion button").Click();
        pagina.FindAll("[role=dialog]").Should().ContainSingle("control: el diálogo está abierto");

        Services.GetRequiredService<AvisoAutorizacionUnica>().Avisar();

        pagina.WaitForAssertion(() => pagina.FindAll("[role=dialog]").Should().BeEmpty());
    }

    [Fact]
    public void Si_la_organizacion_se_acredita_con_la_sesion_abierta_sale_al_navegar()
    {
        _mediador.Pendiente = null;
        var cut = Render<PrimerAccesoTecGate>();
        cut.FindAll("[role=dialog]").Should().BeEmpty();
        _mediador.ConsultasObligatorias.Should().Be(0, "a quien no le toca no se le pregunta por las otras ventanas");

        _mediador.Pendiente = Pendiente;
        Navegar();
        cut.WaitForAssertion(() => cut.FindAll("[role=dialog]").Should().ContainSingle());
    }

    [Fact]
    public void Si_falla_la_consulta_no_se_ensena_ni_bloquea_y_se_reintenta_al_navegar()
    {
        _mediador.FallaLaConsulta = true;
        var cut = Render<PrimerAccesoTecGate>();
        cut.Markup.Trim().Should().BeEmpty();

        _mediador.FallaLaConsulta = false;
        Navegar();
        cut.WaitForAssertion(() => cut.FindAll("[role=dialog]").Should().ContainSingle());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Si_el_guardado_lanza_no_dice_que_se_guardo_ni_que_no(bool marcada)
    {
        _mediador.Responder = () => throw new InvalidOperationException("conexión perdida");
        var cut = Render<PrimerAccesoTecGate>();
        if (marcada)
            cut.Find(".au-casilla input").Change(true);
        Boton(cut, marcada ? "Dar permiso" : "Continuar sin autorizar").Click();

        cut.Find("[role=dialog]").TextContent.Should().Contain("No hemos podido confirmar el resultado");
        cut.Find("[role=dialog]").TextContent.Should().NotContain("conexión perdida");
        _toasts.Mensajes.Should().BeEmpty();
    }

    public static TheoryData<Error, bool, string> Rechazos => new()
    {
        { ConsentimientoLecturaErrores.YaDado, true, "ya había dado la autorización única" },
        { ConsentimientoLecturaErrores.YaDecidido, true, "ya respondió a esta autorización" },
        { ConsentimientoLecturaErrores.NoDisponible, true, "no está disponible" },
        { ConsentimientoLecturaErrores.TextoCambiado, false, "han cambiado" },
        { Error.Crear("Otro", "texto interno"), false, "No se ha guardado tu respuesta" },
    };

    [Theory]
    [MemberData(nameof(Rechazos))]
    public void Un_rechazo_se_explica_sin_atribuirse_la_respuesta(Error error, bool cierra, string mensaje)
    {
        _mediador.Responder = () => Result.Fallo(error);
        var cut = Render<PrimerAccesoTecGate>();
        Boton(cut, "Continuar sin autorizar").Click();

        cut.FindAll("[role=dialog]").Should().HaveCount(cierra ? 0 : 1);
        var visto = cierra ? Toast() : cut.Find("[role=dialog]").TextContent;
        visto.Should().Contain(mensaje).And.NotContain("texto interno").And.NotContain("Has continuado");
        if (!cierra)
            _toasts.Mensajes.Should().BeEmpty();
    }

    [Fact]
    public void Si_cambia_la_Empresa_la_casilla_marcada_se_pierde()
    {
        // Mutante: conservar la marca hecha en nombre de otra razón social.
        _mediador.Responder = () =>
        {
            _mediador.Pendiente = Pendiente with { Autorizante = new EmpresaAutorizanteTec("Razón social nueva S.L.", "B10380194") };
            return Result.Fallo(ConsentimientoLecturaErrores.TextoCambiado);
        };
        var cut = Render<PrimerAccesoTecGate>();
        cut.Find(".au-casilla input").Change(true);
        Boton(cut, "Dar permiso").Click();

        cut.Find("[role=dialog]").TextContent.Should().Contain("Razón social nueva S.L.");
        Boton(cut, "Continuar sin autorizar").HasAttribute("disabled").Should().BeFalse();
    }

    [Fact]
    public void Al_retirarse_la_seleccion_de_Tenant_vuelve_a_consultar_y_al_desmontarse_deja_de_escuchar()
    {
        var tenant = new TenantConAviso();
        Services.AddSingleton<ITenantActual>(tenant);
        var cut = Render<PrimerAccesoTecGate>();
        cut.FindAll("[role=dialog]").Should().ContainSingle();

        _mediador.Pendiente = null;
        tenant.Retirar();
        cut.WaitForAssertion(() => cut.FindAll("[role=dialog]").Should().BeEmpty());

        tenant.Oyentes.Should().Be(1);
        cut.Instance.Dispose();
        tenant.Oyentes.Should().Be(0);
    }

    [Fact]
    public void El_modulo_la_registra_para_que_el_marco_la_monte_solo_con_el_circuito()
    {
        // Mutante: no registrarla, o pintarla al prerenderizar.
        var servicios = InboundServicios.Registrar(new ServiceCollection());
        var registrado = servicios.Select(d => d.ImplementationInstance).OfType<ComponenteDeEntrada>().Should().ContainSingle().Subject;
        registrado.Componente.Should().Be(typeof(PrimerAccesoTecGate));
        Services.AddSingleton(registrado);

        SetRendererInfo(new RendererInfo("Static", false));
        Render<ComponentesDeEntrada>().FindAll("[role=dialog]").Should().BeEmpty();
        SetRendererInfo(new RendererInfo("Server", true));
        Render<ComponentesDeEntrada>().FindAll("[role=dialog]").Should().ContainSingle();
    }

    /// <summary>Las tres ventanas de la entrada en el orden del marco, con las dos obligatorias de verdad.</summary>
    private IRenderedComponent<Bunit.Rendering.ContainerFragment> RenderEntrada() => Render(b =>
    {
        b.OpenComponent<AceptacionTerminosGate>(0);
        b.CloseComponent();
        b.OpenComponent<AceptacionContractualGate>(1);
        b.CloseComponent();
        b.OpenComponent<PrimerAccesoTecGate>(2);
        b.CloseComponent();
    });

    /// <summary>Las cuatro: las tres de la entrada y, en la página, el aviso de contrato nuevo.</summary>
    private IRenderedComponent<Bunit.Rendering.ContainerFragment> RenderEntradaEnInicio() => Render(b =>
    {
        b.OpenComponent<AceptacionTerminosGate>(0);
        b.CloseComponent();
        b.OpenComponent<AceptacionContractualGate>(1);
        b.CloseComponent();
        b.OpenComponent<PrimerAccesoTecGate>(2);
        b.CloseComponent();
        b.OpenComponent<AvisoContratoNuevoAlInicio>(3);
        b.CloseComponent();
    });

    /// <summary>La ventana del primer acceso y, en la página, el aviso de contrato nuevo.</summary>
    private IRenderedComponent<Bunit.Rendering.ContainerFragment> RenderInicio() => Render(b =>
    {
        b.OpenComponent<AvisoContratoNuevoAlInicio>(0);
        b.CloseComponent();
        b.OpenComponent<PrimerAccesoTecGate>(1);
        b.CloseComponent();
    });

    private sealed class AvisosFalsos : IAvisoContratoTenantTec
    {
        private readonly TaskCompletionSource<IReadOnlyList<AvisoContratoTec>> _lectura = new();
        public bool Disponible => true;
        public void Responder() => _lectura.SetResult([new AvisoContratoTec(Guid.NewGuid(), "Cliente de prueba", "CP", null, null, 1,
            null, null, null, null, [new CentroAvisoTec("Planta", null, null, null, [], PendienteDeConfirmar: true)], null, null, TienePendientes: true)]);
        public Task<IReadOnlyList<AvisoContratoTec>> PendientesAsync(CancellationToken ct = default) => _lectura.Task;
        public Task<ResultadoAccionTec> ConfirmarAsync(AvisoContratoTec aviso, CancellationToken ct = default) => Task.FromResult(ResultadoAccionTec.Hecho);
    }

    private static List<string> Dialogos(IRenderedComponent<Bunit.Rendering.ContainerFragment> cut) =>
        cut.FindAll("[role=dialog], [role=alertdialog]").Select(d => d.TextContent).ToList();

    private static IElement Boton(IRenderedComponent<PrimerAccesoTecGate> cut, string texto) =>
        cut.Find("[role=dialog]").QuerySelectorAll("button").First(b => b.TextContent.Trim() == texto);

    private void Navegar() => Services.GetRequiredService<NavigationManager>().NavigateTo($"/otra-{Guid.NewGuid():N}");

    private string Toast() => _toasts.Mensajes[^1].Mensaje;

    private sealed class TenantConAviso : ITenantActual, IAvisoSeleccionRetirada
    {
        public Guid? TenantId { get; set; } = Guid.NewGuid();
        public int Oyentes => TenantSeleccionadoRetirado?.GetInvocationList().Length ?? 0;
        public event Action<Guid>? TenantSeleccionadoRetirado;
        public void Retirar() => TenantSeleccionadoRetirado?.Invoke(Guid.NewGuid());
    }

    private sealed class MediatorFalso : IMediator
    {
        public PrimerAccesoTecDto? Pendiente { get; set; } = PrimerAccesoTecGateTests.Pendiente;
        public bool DebeAceptarTerminos { get; set; }
        public IReadOnlyList<DocumentoContractualPendienteDto> Contractuales { get; set; } = [];
        public bool FallaLaConsulta { get; set; }
        /// <summary>Si se fija, la primera consulta del primer acceso espera a que la prueba la complete.</summary>
        public TaskCompletionSource<PrimerAccesoTecDto?>? PrimerAccesoEnVuelo { get; set; }
        /// <summary>Cuántas de las próximas consultas de términos lanzan.</summary>
        public int FallosTerminos { get; set; }
        /// <summary>Cuántas de las primeras consultas contractuales lanzan.</summary>
        public int FallosContractuales { get; set; }
        /// <summary>Si se fija, la primera consulta contractual espera a que la prueba la complete.</summary>
        public TaskCompletionSource<IReadOnlyList<DocumentoContractualPendienteDto>>? ContractualEnVuelo { get; set; }
        /// <summary>Si se fija, la primera lectura de «Quién lee mis documentos» espera a que la prueba la complete.</summary>
        public TaskCompletionSource<QuienLeeDto>? QuienLeeEnVuelo { get; set; }
        /// <summary>Lo que lee «Quién lee mis documentos».</summary>
        public bool Concedida { get; set; }
        public Func<Result> Responder { get; set; } = Result.Exito;
        /// <summary>Si se fija, la respuesta queda guardándose hasta que la prueba la complete.</summary>
        public TaskCompletionSource? EnVuelo { get; set; }
        public int ConsultasObligatorias { get; private set; }
        public List<object> Enviados { get; } = [];

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            object? respuesta;
            switch (request)
            {
                case ObtenerPrimerAccesoTecQuery:
                    if (PrimerAccesoEnVuelo is { } acceso)
                    {
                        PrimerAccesoEnVuelo = null;
                        return TrasLeer<TResponse, PrimerAccesoTecDto?>(acceso.Task);
                    }
                    respuesta = FallaLaConsulta ? throw new InvalidOperationException("base caída") : Pendiente;
                    break;
                case ObtenerEstadoAceptacionTerminosQuery:
                    ConsultasObligatorias++;
                    if (FallosTerminos-- > 0)
                        throw new InvalidOperationException("base caída");
                    respuesta = DebeAceptarTerminos;
                    break;
                case ObtenerAceptacionesContractualesPendientesQuery:
                    ConsultasObligatorias++;
                    if (FallosContractuales-- > 0)
                        throw new InvalidOperationException("base caída");
                    if (ContractualEnVuelo is { } contractual)
                    {
                        ContractualEnVuelo = null;
                        return TrasLeer<TResponse, IReadOnlyList<DocumentoContractualPendienteDto>>(contractual.Task);
                    }
                    respuesta = Contractuales;
                    break;
                case ObtenerQuienLeeQuery:
                    if (QuienLeeEnVuelo is { } lectura)
                    {
                        QuienLeeEnVuelo = null;
                        return TrasLeer<TResponse, QuienLeeDto>(lectura.Task);
                    }
                    respuesta = Panorama(Concedida);
                    break;
                case ObtenerAsignacionesSinContratoVisibleTecQuery:
                    respuesta = Array.Empty<AsignacionSinContratoVisibleTecDto>();
                    break;
                case DarConsentimientoLecturaCommand or ContinuarSinAutorizarLecturaCommand:
                    Enviados.Add(request);
                    if (EnVuelo is { } enVuelo)
                        return TrasEsperar<TResponse>(enVuelo.Task);
                    respuesta = Responder();
                    break;
                case AceptarTerminosCommand:
                    respuesta = Result.Exito();
                    break;
                default:
                    throw new NotSupportedException(request.GetType().Name);
            }

            return Task.FromResult((TResponse)respuesta!);
        }

        public static QuienLeeDto Panorama(bool concedida) => new(
            concedida ? new ConsentimientoVigenteDto(Guid.NewGuid(), DateTime.UtcNow, PrimerAccesoTecGateTests.Pendiente.VersionTexto, null) : null,
            [], true, PrimerAccesoTecGateTests.Pendiente.Autorizante);

        private static async Task<TResponse> TrasLeer<TResponse, TLeido>(Task<TLeido> lectura) => (TResponse)(object)(await lectura)!;

        private async Task<TResponse> TrasEsperar<TResponse>(Task espera)
        {
            await espera;
            return (TResponse)(object)Responder();
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest => throw new NotSupportedException();
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default) where TNotification : INotification => Task.CompletedTask;
    }
}
