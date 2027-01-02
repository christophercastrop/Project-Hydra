using Microsoft.Extensions.Logging;
using System.Globalization;
using System.Security.Claims;
using Bunit;
using CaeManager.Application.Configuracion.Commands.ActualizarConfiguracionOperativa;
using CaeManager.Application.Configuracion.Commands.ActualizarParametroSistema;
using CaeManager.Application.Configuracion.Commands.ActualizarPresupuestoIa;
using CaeManager.Application.Configuracion.Queries;
using CaeManager.Application.Tenants.Commands.RegistrarEncargoAdministracion;
using CaeManager.Application.Tenants.Commands.RetirarEncargoAdministracion;
using CaeManager.Application.Tenants.Queries.ObtenerEncargosAdministracion;
using CaeManager.Domain.Common;
using CaeManager.Domain.Tenants;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Configuracion.Components;
using CaeManager.Web.Features.EncargoDeAdministracion;
using CaeManager.Web.Features.EncargoDeAdministracion.Recursos;
using CaeManager.Web.Services;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;

namespace CaeManager.Web.Tests;

/// <summary>
/// Pantalla del Encargo de administración (decisión D-8, 2026-10-08): el panel que lo muestra, lo
/// retira y lo registra, el aviso de quien administra por encargo y la tarjeta del presupuesto de IA.
///
/// <para>
/// <b>Lo que SÍ observa:</b> qué pinta cada componente con lo que devuelven las consultas, qué
/// comando envía cada botón y con qué datos, que retirar pregunta antes y que la cláusula vacía no
/// llega a enviarse.
/// </para>
/// <para>
/// <b>Lo que NO observa:</b> la autoridad. Quién puede leer, registrar o retirar el encargo lo
/// deciden las consultas y los comandos (Application.Tests y, bajo RLS, IntegrationTests); aquí las
/// consultas ya vienen respondidas. Tampoco que el claim del encargo esté bien puesto en el
/// principal: eso es del middleware del rol efectivo.
/// </para>
/// </summary>
public class EncargoAdministracionComponentesTests : BunitContext
{
    private const string Operador = "Operador CAE externo de prueba";
    private const string Clausula = "Cláusula 7.ª del contrato de servicio";

    private readonly MediatorFalso _mediator = new();

    public EncargoAdministracionComponentesTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddSingleton<IMediator>(_mediator);
        Services.AddSingleton<ToastService>();
    }

    private ToastService Toasts => Services.GetRequiredService<ToastService>();

    private static EncargoAdministracionDto Encargo(
        EstadoEncargoAdministracion estado = EstadoEncargoAdministracion.Vigente, string operador = Operador,
        OrigenEncargoAdministracion origen = OrigenEncargoAdministracion.AprovisionamientoDePlataforma) =>
        new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), operador, Clausula, "v1",
            origen, origen == OrigenEncargoAdministracion.SiembraDeDemostracion ? null : Guid.NewGuid(),
            new DateTime(2026, 10, 1, 9, 0, 0, DateTimeKind.Utc), new DateTime(2026, 10, 1, 9, 0, 0, DateTimeKind.Utc),
            null, null, estado == EstadoEncargoAdministracion.Retirado ? new DateTime(2026, 10, 5, 9, 0, 0, DateTimeKind.Utc) : null,
            estado);

    private void ComoUsuario(bool porEncargo, bool pleno = false)
    {
        Services.AddScoped<AuthenticationStateProvider>(_ => new Autenticacion(porEncargo, pleno));
        Services.AddAuthorizationCore();
        Services.AddCascadingAuthenticationState();
    }

    // ------------------------------------------------------------------ panel

    [Fact]
    public async Task Si_falla_la_retirada_registra_el_id_del_encargo_y_el_diagnostico()
    {
        var registro = Services.CapturarRegistroM9<EncargoAdministracionPanel>();
        var encargo = Encargo();
        _mediator.Encargos = [encargo];
        _mediator.AlRetirar = _ => throw new InvalidOperationException(ComprobacionDeRegistroM9.CorreoDePrueba);
        var cut = Render<EncargoAdministracionPanel>();

        await cut.Find("[data-testid=encargo-retirar]").ClickAsync(new());
        await cut.InvokeAsync(() => cut.FindComponent<DialogoConfirmacion>().Instance.OnConfirmar.InvokeAsync());

        registro.ComprobarDiagnostico(LogLevel.Error, typeof(InvalidOperationException), "Error al retirar el Encargo de administración",
            $"EncargoId={encargo.Id}");
    }

    [Fact]
    public void El_panel_pinta_el_encargo_sin_retirar_con_su_Operador_CAE_y_su_clausula()
    {
        _mediator.Encargos = [Encargo(), Encargo(EstadoEncargoAdministracion.Retirado, "Operador CAE externo anterior")];

        var cut = Render<EncargoAdministracionPanel>();

        var fila = cut.FindAll("[data-testid=encargo-vigente]").Should().ContainSingle("el retirado ya no gobierna nada").Subject;
        fila.TextContent.Should().Contain(Operador).And.Contain(Clausula).And.Contain("Vigente").And.Contain("Sin fecha de fin");
        cut.Markup.Should().NotContain("Operador CAE externo anterior");
        cut.Markup.Should().Contain("Deja constancia de la cláusula del contrato").And.NotContain("es administrador de");
    }

    /// <summary>
    /// Desde la decisión de Chris del 2026-10-20 el encargo no da ni quita permisos: las personas del
    /// Operador CAE externo con acceso entran con su perfil de origen, también el de Administrador.
    /// </summary>
    [Fact]
    public void El_panel_no_niega_la_gestion_de_cuentas()
    {
        _mediator.Encargos = [Encargo()];

        var panel = Render<EncargoAdministracionPanel>().Find("[data-testid=encargo-administracion]");

        panel.TextContent.Should().Contain("No da ni quita acceso")
            .And.Contain("El Operador CAE externo no puede registrar ni retirar este encargo.");
        panel.TextContent.Should().NotContain("cuentas de Administrador");
    }

    /// <summary>
    /// Retirar el encargo no cambia el acceso de nadie. La autorización del Operador CAE externo la
    /// retira Soporte TALVEG; la frase vale para los dos que leen el diálogo, el Administrador del
    /// Tenant propietario y Soporte TALVEG.
    /// </summary>
    [Fact]
    public async Task El_dialogo_de_retirar_no_promete_perdida_de_acceso_y_dice_quien_la_retira()
    {
        _mediator.Encargos = [Encargo()];
        var cut = Render<EncargoAdministracionPanel>();

        await cut.Find("[data-testid=encargo-retirar]").ClickAsync(new());

        var mensaje = cut.FindComponent<DialogoConfirmacion>().Instance.Mensaje;
        mensaje.Should().Contain($"No cambia el acceso ni el perfil de las personas de {Operador}.")
            .And.Contain($"Soporte TALVEG tiene que retirar la autorización de {Operador} como Operador CAE externo");
        mensaje.Should().NotContain("volverán a entrar").And.NotContain("dejan de ver");
    }

    /// <summary>
    /// Texto entero en los dos idiomas: cualquier redacción que prometa dar, quitar o rebajar acceso
    /// por registrar o retirar el encargo deja de coincidir.
    /// </summary>
    [Theory]
    [InlineData("es-ES", "PanelDescripcion",
        "Deja constancia de la cláusula del contrato por la que el Operador CAE externo administra esta organización. " +
        "No da ni quita acceso, ni cambia el perfil con el que entran las personas del Operador CAE externo.")]
    [InlineData("ca-ES", "PanelDescripcion",
        "Deixa constància de la clàusula del contracte per la qual l'Operador CAE extern administra aquesta organització. " +
        "No dona ni treu accés, ni canvia el perfil amb què entren les persones de l'Operador CAE extern.")]
    [InlineData("es-ES", "RetirarMensaje",
        "Se retira la constancia del encargo. No cambia el acceso ni el perfil de las personas de " + Operador + ". " +
        "Para que dejen de acceder a esta organización, Soporte TALVEG tiene que retirar la autorización de " + Operador +
        " como Operador CAE externo. Se puede registrar otro encargo más adelante.")]
    [InlineData("ca-ES", "RetirarMensaje",
        "Es retira la constància de l'encàrrec. No canvia l'accés ni el perfil de les persones de " + Operador + ". " +
        "Perquè deixin d'accedir a aquesta organització, Suport TALVEG ha de retirar l'autorització de " + Operador +
        " com a Operador CAE extern. Es pot registrar un altre encàrrec més endavant.")]
    [InlineData("es-ES", "DrawerExplicacion",
        "Deja constancia de que " + Operador + " administra esta organización por encargo. Indica la cláusula del " +
        "contrato que lo ampara: queda guardada con el encargo y no se puede cambiar después. Para corregirla se " +
        "retira el encargo y se registra otro.")]
    [InlineData("ca-ES", "DrawerExplicacion",
        "Deixa constància que " + Operador + " administra aquesta organització per encàrrec. Indica la clàusula del " +
        "contracte que l'empara: queda desada amb l'encàrrec i no es pot canviar després. Per corregir-la es retira " +
        "l'encàrrec i se'n registra un altre.")]
    public void Los_textos_del_encargo_dicen_que_deja_constancia_en_los_dos_idiomas(string cultura, string clave, string esperado)
    {
        var anterior = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            System.Globalization.CultureInfo.CurrentUICulture = new System.Globalization.CultureInfo(cultura);

            Services.GetRequiredService<IStringLocalizer<TextosEncargoAdministracion>>()[clave, Operador].Value
                .Should().Be(esperado);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = anterior;
        }
    }

    /// <summary>
    /// Cada origen dice quién registró el encargo. El de la siembra de demostración no lo atribuye a
    /// nadie: si cayera en la rama por defecto diría «Un Administrador de esta organización», que es falso.
    /// </summary>
    [Theory]
    [InlineData(OrigenEncargoAdministracion.AprovisionamientoDePlataforma, "El soporte de TALVEG, en el aprovisionamiento")]
    [InlineData(OrigenEncargoAdministracion.AdministradorPropio, "Un Administrador de esta organización")]
    [InlineData(OrigenEncargoAdministracion.SiembraDeDemostracion, "La siembra de datos de demostración, sin nadie que lo registrara")]
    public void El_panel_dice_quien_registro_el_encargo_segun_su_origen(OrigenEncargoAdministracion origen, string texto)
    {
        _mediator.Encargos = [Encargo(origen: origen)];

        var cut = Render<EncargoAdministracionPanel>();

        cut.Find("[data-testid=encargo-vigente]").TextContent.Should().Contain(texto);
    }

    [Fact]
    public void Sin_nada_que_mostrar_el_panel_no_pinta_nada()
    {
        // Es lo que recibe quien no gobierna el encargo: las dos consultas le devuelven vacío.
        var cut = Render<EncargoAdministracionPanel>(p => p.Add(x => x.PermiteRegistrar, true));

        cut.FindAll("[data-testid=encargo-administracion]").Should().BeEmpty();
        cut.FindAll("button").Should().BeEmpty();
    }

    [Fact]
    public void Sin_PermiteRegistrar_no_se_piden_ni_se_ofrecen_las_operaciones_encargables()
    {
        _mediator.Encargos = [Encargo()];
        _mediator.Encargables = [new OperacionEncargableDto(Guid.NewGuid(), Guid.NewGuid(), "Otro Operador CAE externo")];

        var cut = Render<EncargoAdministracionPanel>();

        cut.FindAll("[data-testid=encargo-registrar]").Should().BeEmpty();
        _mediator.Consultas.Should().NotContain(c => c is ObtenerOperacionesEncargablesQuery);
    }

    [Fact]
    public async Task Retirar_pregunta_antes_y_solo_al_confirmar_envia_el_comando()
    {
        var encargo = Encargo();
        _mediator.Encargos = [encargo];
        var cut = Render<EncargoAdministracionPanel>();

        await cut.Find("[data-testid=encargo-retirar]").ClickAsync(new());

        var dialogo = cut.FindComponent<DialogoConfirmacion>();
        dialogo.Instance.Visible.Should().BeTrue();
        dialogo.Instance.Titulo.Should().Contain(Operador);
        _mediator.Comandos.Should().BeEmpty("retirar pregunta antes: el clic no envía nada");

        _mediator.Encargos = [];
        await cut.InvokeAsync(() => dialogo.Instance.OnConfirmar.InvokeAsync());

        _mediator.Comandos.Should().ContainSingle().Which.Should().Be(new RetirarEncargoAdministracionCommand(encargo.Id));
        cut.FindAll("[data-testid=encargo-vigente]").Should().BeEmpty("tras retirar se vuelve a leer el estado");
        Toasts.Mensajes.Should().Contain(t => t.Tono == TonoToast.Exito);
    }

    [Fact]
    public async Task Descartar_la_pregunta_no_retira_nada()
    {
        _mediator.Encargos = [Encargo()];
        var cut = Render<EncargoAdministracionPanel>();

        await cut.Find("[data-testid=encargo-retirar]").ClickAsync(new());
        var dialogo = cut.FindComponent<DialogoConfirmacion>();
        await cut.InvokeAsync(() => dialogo.Instance.VisibleChanged.InvokeAsync(false));

        _mediator.Comandos.Should().BeEmpty();
        cut.FindComponent<DialogoConfirmacion>().Instance.Visible.Should().BeFalse();
        cut.FindAll("[data-testid=encargo-vigente]").Should().ContainSingle();
    }

    [Fact]
    public async Task El_rechazo_al_retirar_se_avisa_y_el_encargo_sigue_en_pantalla()
    {
        _mediator.Encargos = [Encargo()];
        _mediator.AlRetirar = _ => Result.Fallo(Error.Crear("EncargoAdministracion.SinPermiso", "No puedes retirar este encargo."));
        var cut = Render<EncargoAdministracionPanel>();

        await cut.Find("[data-testid=encargo-retirar]").ClickAsync(new());
        await cut.InvokeAsync(() => cut.FindComponent<DialogoConfirmacion>().Instance.OnConfirmar.InvokeAsync());

        Toasts.Mensajes.Should().Contain(t => t.Tono == TonoToast.Error && t.Mensaje == "No puedes retirar este encargo.");
        cut.FindAll("[data-testid=encargo-vigente]").Should().ContainSingle();
    }

    [Fact]
    public async Task Registrar_exige_la_clausula_y_la_vacia_no_llega_a_enviarse()
    {
        var operacion = new OperacionEncargableDto(Guid.NewGuid(), Guid.NewGuid(), Operador);
        _mediator.Encargables = [operacion];
        var cut = Render<EncargoAdministracionPanel>(p => p.Add(x => x.PermiteRegistrar, true));

        await cut.Find("[data-testid=encargo-registrar]").ClickAsync(new());
        var drawer = cut.FindComponent<DrawerFormulario>();
        drawer.Instance.Visible.Should().BeTrue();

        await cut.InvokeAsync(() => drawer.Instance.OnGuardar.InvokeAsync());

        _mediator.Comandos.Should().BeEmpty("sin cláusula no se envía nada");
        cut.Markup.Should().Contain("Indica la cláusula del contrato que ampara el encargo.");
        cut.FindComponent<DrawerFormulario>().Instance.Visible.Should().BeTrue();

        await cut.InvokeAsync(() => cut.FindComponent<CampoTextarea>().Instance.ValorChanged.InvokeAsync("   "));
        await cut.InvokeAsync(() => drawer.Instance.OnGuardar.InvokeAsync());

        _mediator.Comandos.Should().BeEmpty("unos espacios no son una cláusula");
    }

    [Fact]
    public async Task Con_clausula_registra_el_encargo_sobre_esa_operacion_y_sin_fecha_de_fin()
    {
        var operacion = new OperacionEncargableDto(Guid.NewGuid(), Guid.NewGuid(), Operador);
        _mediator.Encargables = [operacion];
        var cut = Render<EncargoAdministracionPanel>(p => p.Add(x => x.PermiteRegistrar, true));

        await cut.Find("[data-testid=encargo-registrar]").ClickAsync(new());
        await cut.InvokeAsync(() => cut.FindComponent<CampoTextarea>().Instance.ValorChanged.InvokeAsync(Clausula));
        _mediator.Encargos = [Encargo()];
        _mediator.Encargables = [];
        await cut.InvokeAsync(() => cut.FindComponent<DrawerFormulario>().Instance.OnGuardar.InvokeAsync());

        _mediator.Comandos.Should().ContainSingle().Which.Should()
            .Be(new RegistrarEncargoAdministracionCommand(operacion.AsignacionOperacionId, Clausula, null));
        cut.FindComponent<DrawerFormulario>().Instance.Visible.Should().BeFalse();
        cut.FindAll("[data-testid=encargo-vigente]").Should().ContainSingle("tras registrar se vuelve a leer el estado");
        cut.FindAll("[data-testid=encargo-registrar]").Should().BeEmpty();
    }

    [Fact]
    public async Task El_rechazo_al_registrar_se_muestra_en_el_formulario_y_no_lo_cierra()
    {
        _mediator.Encargables = [new OperacionEncargableDto(Guid.NewGuid(), Guid.NewGuid(), Operador)];
        _mediator.AlRegistrar = _ => Result.Fallo<Guid>(Error.Crear("EncargoAdministracion.YaExiste", "Esa operación ya tiene un encargo."));
        var cut = Render<EncargoAdministracionPanel>(p => p.Add(x => x.PermiteRegistrar, true));

        await cut.Find("[data-testid=encargo-registrar]").ClickAsync(new());
        await cut.InvokeAsync(() => cut.FindComponent<CampoTextarea>().Instance.ValorChanged.InvokeAsync(Clausula));
        await cut.InvokeAsync(() => cut.FindComponent<DrawerFormulario>().Instance.OnGuardar.InvokeAsync());

        var drawer = cut.FindComponent<DrawerFormulario>().Instance;
        drawer.Visible.Should().BeTrue();
        drawer.MensajeError.Should().Be("Esa operación ya tiene un encargo.");
    }

    // ------------------------------------------------------------------ aviso

    [Fact]
    public void Quien_administra_por_encargo_lo_ve_escrito()
    {
        ComoUsuario(porEncargo: true);

        var cut = Render<AvisoAdministraPorEncargo>();

        var aviso = cut.Find("[data-testid=aviso-por-encargo]");
        aviso.TextContent.Should().Contain("Por encargo").And.Contain("Administras esta organización por encargo");
        aviso.TextContent.Should().NotContain("es administrador de");
        aviso.TextContent.Should().Contain("Quedan reservados", "con encargo no pleno enumera los actos reservados");
    }

    [Fact]
    public void Con_encargo_pleno_el_aviso_no_dice_que_haya_actos_reservados()
    {
        // Decisión de Chris, 2026-10-15: sin Administrador propio en el Tenant propietario, quien
        // administra por encargo es Administrador pleno; el rótulo no puede contar lo contrario.
        ComoUsuario(porEncargo: true, pleno: true);

        var aviso = Render<AvisoAdministraPorEncargo>().Find("[data-testid=aviso-por-encargo]");

        aviso.TextContent.Should().Contain("Administras esta organización por encargo")
            .And.Contain("como Administrador pleno");
        aviso.TextContent.Should().NotContain("Quedan reservados");
    }

    [Fact]
    public void Quien_no_lleva_el_claim_del_encargo_no_ve_el_aviso()
    {
        ComoUsuario(porEncargo: false);

        Render<AvisoAdministraPorEncargo>().FindAll("[data-testid=aviso-por-encargo]").Should().BeEmpty();
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task El_plazo_mensual_se_guarda_con_los_umbrales_sin_tocar_el_presupuesto_de_IA(bool porEncargo, bool pleno)
    {
        ComoUsuario(porEncargo: porEncargo, pleno: pleno);
        var cut = Render<ParametrosSistemaPanel>();
        var plazo = cut.WaitForElement("input[type=number][name=ToleranciaMensualDias]");
        plazo.GetAttribute("value").Should().Be("7");
        plazo.Input("12");
        await plazo.BlurAsync(new());
        await cut.FindAll("button").First().ClickAsync(new());

        _mediator.Comandos.Should().ContainSingle().Which.Should().BeOfType<ActualizarParametroSistemaCommand>()
            .Which.ToleranciaMensualDias.Should().Be(12);
    }

    // ------------------------------------------------ presupuesto de IA reservado

    private static void ComprobarCamposNumericos(IRenderedComponent<ParametrosSistemaPanel> cut, bool conPresupuesto)
    {
        // El plazo mensual pertenece a los umbrales. Una sustitución de campo conserva el total y debe fallar.
        string[] comunes = ["UmbralAmbarDias", "UmbralRojoDias", "ToleranciaMensualDias", "HorasJornadaMensualGestor", "SegundosInactividadPausa"];
        string[] esperados = conPresupuesto ? [.. comunes, "PresupuestoMensualIaUsd"] : comunes;
        cut.FindAll("input[type=number]").Select(i => i.GetAttribute("name")).Should().Equal(esperados);
        if (conPresupuesto)
            cut.FindAll("[name=PresupuestoMensualIaUsd]").Should().ContainSingle();
        else
            cut.FindAll("[name=PresupuestoMensualIaUsd]").Should().BeEmpty();
    }

    [Fact]
    public void A_quien_administra_por_encargo_no_se_le_ofrece_fijar_el_presupuesto_de_IA()
    {
        ComoUsuario(porEncargo: true);

        var cut = Render<ParametrosSistemaPanel>();

        cut.WaitForAssertion(() => cut.Find("[data-testid=presupuesto-ia-reservado]").TextContent.Should()
            .Contain("no forma parte del Encargo de administración"));
        ComprobarCamposNumericos(cut, conPresupuesto: false);
        cut.FindAll("button").Should().HaveCount(2, "quedan los dos «Guardar» de lo que el encargo sí abre");
    }

    [Fact]
    public async Task Con_encargo_pleno_si_se_le_ofrece_fijar_el_presupuesto_de_IA()
    {
        ComoUsuario(porEncargo: true, pleno: true);

        var cut = Render<ParametrosSistemaPanel>();

        cut.WaitForAssertion(() => ComprobarCamposNumericos(cut, conPresupuesto: true));
        cut.FindAll("[data-testid=presupuesto-ia-reservado]").Should().BeEmpty();
        await cut.FindAll("button").Last().ClickAsync(new());
        _mediator.Comandos.Should().ContainSingle().Which.Should().BeOfType<ActualizarPresupuestoIaCommand>();
    }

    [Fact]
    public async Task Un_Administrador_propio_si_ve_y_guarda_el_presupuesto_de_IA()
    {
        ComoUsuario(porEncargo: false);

        var cut = Render<ParametrosSistemaPanel>();

        cut.WaitForAssertion(() => ComprobarCamposNumericos(cut, conPresupuesto: true));
        cut.FindAll("[data-testid=presupuesto-ia-reservado]").Should().BeEmpty();
        await cut.FindAll("button").Last().ClickAsync(new());
        _mediator.Comandos.Should().ContainSingle().Which.Should().BeOfType<ActualizarPresupuestoIaCommand>();
    }

    /// <summary>
    /// Un campo numérico entrega y admite siempre punto decimal, sea cual sea el idioma de quien lo usa:
    /// el importe se pinta y se lee así también con la cultura es-ES.
    /// </summary>
    [Fact]
    public async Task El_presupuesto_de_IA_con_decimales_se_pinta_y_se_guarda_con_el_formato_del_campo()
    {
        var anterior = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("es-ES");
        try
        {
            ComoUsuario(porEncargo: false);
            _mediator.Presupuesto = 100.5m;
            var cut = Render<ParametrosSistemaPanel>();
            cut.WaitForAssertion(() => ComprobarCamposNumericos(cut, conPresupuesto: true));

            var presupuesto = cut.Find("input[name=PresupuestoMensualIaUsd]");
            presupuesto.GetAttribute("value").Should().Be("100.50");
            presupuesto.Input("250.75");
            await presupuesto.BlurAsync(new());
            await cut.FindAll("button").Last().ClickAsync(new());

            _mediator.Comandos.Should().ContainSingle()
                .Which.Should().BeOfType<ActualizarPresupuestoIaCommand>()
                .Which.PresupuestoMensualIaUsd.Should().Be(250.75m);
        }
        finally
        {
            CultureInfo.CurrentCulture = anterior;
        }
    }

    [Fact]
    public async Task El_rechazo_de_validacion_del_presupuesto_de_IA_se_muestra_con_su_mensaje()
    {
        const string rechazo = "El presupuesto mensual de IA no puede ser negativo.";
        ComoUsuario(porEncargo: false);
        _mediator.RechazoDelPresupuesto = rechazo;
        var cut = Render<ParametrosSistemaPanel>();
        cut.WaitForAssertion(() => ComprobarCamposNumericos(cut, conPresupuesto: true));

        await cut.FindAll("button").Last().ClickAsync(new());

        cut.Markup.Should().Contain(rechazo);
    }

    [Fact]
    public async Task Las_dos_casillas_de_medicion_llegan_marcadas_al_guardar()
    {
        ComoUsuario(porEncargo: true);
        var cut = Render<ParametrosSistemaPanel>();
        cut.WaitForAssertion(() => cut.FindAll("input[type=checkbox]").Should().HaveCount(2));

        await cut.FindAll("input[type=checkbox]")[0].ChangeAsync(new() { Value = true });
        await cut.FindAll("input[type=checkbox]")[1].ChangeAsync(new() { Value = true });
        await cut.FindAll("button").Last().ClickAsync(new());

        var comando = _mediator.Comandos.Should().ContainSingle().Which.Should().BeOfType<ActualizarConfiguracionOperativaCommand>().Subject;
        comando.MedicionTiempoActiva.Should().BeTrue();
        comando.ExcluirFueraDeJornadaEnMetricas.Should().BeTrue();
    }

    // ------------------------------------------------------------------ dobles

    private sealed class Autenticacion(bool porEncargo, bool pleno) : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync()
        {
            var claims = new List<Claim> { new(ClaimTypes.Role, CaeManager.Infrastructure.Identity.Roles.Administrador) };
            var encargo = Guid.NewGuid().ToString();
            if (porEncargo)
                claims.Add(new Claim(RolEfectivoDelWorkspaceMiddleware.TipoClaimEncargoAdministracion, encargo));
            if (pleno)
                claims.Add(new Claim(RolEfectivoDelWorkspaceMiddleware.TipoClaimEncargoPleno, encargo));
            return Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity(claims, "test"))));
        }
    }

    private sealed class MediatorFalso : IMediator
    {
        public IReadOnlyList<EncargoAdministracionDto> Encargos { get; set; } = [];
        public IReadOnlyList<OperacionEncargableDto> Encargables { get; set; } = [];
        public Func<RetirarEncargoAdministracionCommand, Result> AlRetirar { get; set; } = _ => Result.Exito();
        public Func<RegistrarEncargoAdministracionCommand, Result<Guid>> AlRegistrar { get; set; } = _ => Result.Exito(Guid.NewGuid());
        public List<object> Consultas { get; } = [];
        public List<object> Comandos { get; } = [];
        public decimal? Presupuesto { get; set; } = 50m;
        public string? RechazoDelPresupuesto { get; set; }

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            object respuesta;
            switch (request)
            {
                case ObtenerEncargosAdministracionQuery:
                    Consultas.Add(request);
                    respuesta = Encargos;
                    break;
                case ObtenerOperacionesEncargablesQuery:
                    Consultas.Add(request);
                    respuesta = Encargables;
                    break;
                case RetirarEncargoAdministracionCommand retirar:
                    Comandos.Add(request);
                    respuesta = AlRetirar(retirar);
                    break;
                case RegistrarEncargoAdministracionCommand registrar:
                    Comandos.Add(request);
                    respuesta = AlRegistrar(registrar);
                    break;
                case ObtenerParametroSistemaQuery:
                    respuesta = new ParametroSistemaDto(30, 7, new TimeOnly(8, 0), new TimeOnly(17, 0), 160, false, 300, false, Presupuesto);
                    break;
                case ActualizarPresupuestoIaCommand when RechazoDelPresupuesto is not null:
                    throw new FluentValidation.ValidationException(
                        [new FluentValidation.Results.ValidationFailure("PresupuestoMensualIaUsd", RechazoDelPresupuesto)]);
                case ActualizarPresupuestoIaCommand:
                case ActualizarParametroSistemaCommand:
                case ActualizarConfiguracionOperativaCommand:
                    Comandos.Add(request);
                    respuesta = Result.Exito();
                    break;
                default:
                    throw new NotSupportedException($"Petición no prevista en este test: {request.GetType().Name}.");
            }

            return Task.FromResult((TResponse)respuesta);
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            throw new NotSupportedException();

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => Task.CompletedTask;
    }
}
