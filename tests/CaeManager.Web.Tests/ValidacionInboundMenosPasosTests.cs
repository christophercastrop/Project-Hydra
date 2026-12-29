using Bunit;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Inbound.Validacion;
using CaeManager.Web.Features.Inbound.Validacion.Components;
using CaeManager.Web.Features.Inbound.Validacion.Pages;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

internal sealed class PersonaEnCentroFalsa : IPersonaEnCentroPorValidar
{
    public PersonaEnCentro? Respuesta { get; set; } = PersonaEnCentro.Desconocida;
    public List<(string? Centro, string? Trabajador)> Peticiones { get; } = [];

    public TaskCompletionSource? Espera { get; set; }

    public async Task<PersonaEnCentro?> ResolverAsync(string? centro, string? trabajador, CancellationToken cancellationToken = default)
    {
        Peticiones.Add((centro, trabajador));
        if (Espera is { } espera) await espera.Task.WaitAsync(cancellationToken);
        return Respuesta;
    }
}

/// <summary>Rechazar y validar con menos pasos, y la cola reducida a una persona en un Centro.</summary>
public partial class ValidacionInboundTests
{
    private IRenderedComponent<ValidacionDocumento> Detalle(DocumentoAValidar? documento = null)
    {
        _servicio.Documento = RespuestaValidacion<DocumentoAValidar>.Correcta(documento ?? SinSugerencia());
        _servicio.Veredicto = RespuestaValidacion<VeredictoRegistrado>.Correcta(
            new VeredictoRegistrado(Guid.NewGuid(), VeredictoValidacion.Rechazado));
        return RenderDetalle(IdA);
    }

    private static DocumentoAValidar SinSugerencia() => Documento(IdA) with
    {
        MotivoRechazoSugerido = string.Empty,
        FaltaSugerida = string.Empty,
        ExplicacionSugerida = string.Empty,
    };

    private static Task Atajo(IRenderedComponent<ValidacionDocumento> cut, string tecla) =>
        cut.InvokeAsync(() => cut.FindComponent<AtajosValidacion>().Instance.RecibirAtajo(tecla));

    private static AngleSharp.Dom.IElement Boton(IRenderedComponent<ValidacionDocumento> cut, string texto) =>
        cut.FindAll("button").Single(b => b.TextContent.Trim() == texto);

    private static string Explicacion(IRenderedComponent<ValidacionDocumento> cut) =>
        cut.Find("#vd-explicacion-rechazo").GetAttribute("value") ?? string.Empty;

    private static string[] Elegidos(IRenderedComponent<ValidacionDocumento> cut) =>
        cut.FindAll("[data-motivo][aria-pressed=true]").Select(b => b.GetAttribute("data-motivo")!).ToArray();

    [Theory]
    [InlineData("")]
    [InlineData("Un motivo que no está en la lista")]
    public async Task Sin_motivo_sugerido_valido_no_hay_ninguno_elegido_y_no_se_envia(string sugerido)
    {
        var cut = Detalle(SinSugerencia() with { MotivoRechazoSugerido = sugerido });

        await Pulsar(cut, "Rechazar documento");

        Elegidos(cut).Should().BeEmpty();
        Explicacion(cut).Should().BeEmpty();
        Boton(cut, "Rechazar documento").HasAttribute("disabled").Should().BeTrue();

        // Ni por atajo ni por Ctrl+Intro, aun con explicación escrita.
        cut.Find("#vd-explicacion-rechazo").Input("Falta algo.");
        await Atajo(cut, "r");
        await cut.Find("#vd-explicacion-rechazo").KeyDownAsync(new KeyboardEventArgs { Key = "Enter", CtrlKey = true });

        _servicio.Llamadas.Should().BeEmpty();
    }

    [Fact]
    public async Task El_motivo_sugerido_valido_llega_elegido()
    {
        var cut = Detalle(SinSugerencia() with { MotivoRechazoSugerido = "Datos erróneos" });

        await Pulsar(cut, "Rechazar documento");

        Elegidos(cut).Should().Equal("Datos erróneos");
        Boton(cut, "Rechazar documento").HasAttribute("disabled").Should().BeFalse();
        Explicacion(cut).Should().Be("Los datos no coinciden con la ficha. Revisa el nombre y el DNI o el CIF.");
    }

    [Theory]
    [InlineData(1, "Documento ilegible", "No se lee bien. Sube una copia completa y nítida.")]
    [InlineData(2, "Documento equivocado", "Este archivo no es Aptitud médica. Sube el que se pide.")]
    [InlineData(3, "Datos erróneos", "Los datos no coinciden con la ficha. Revisa el nombre y el DNI o el CIF.")]
    [InlineData(4, "Fuera de vigencia", "El documento está vencido. Sube uno en vigor.")]
    [InlineData(5, "Firma o sello ausente", "Falta la firma o el sello. Sube el documento firmado.")]
    [InlineData(6, "Formato no admitido", "Sube el documento en PDF.")]
    [InlineData(7, "Otro", "")]
    public async Task Elegir_un_motivo_por_su_numero_rellena_la_explicacion_y_lleva_el_foco_al_texto(int numero, string motivo, string texto)
    {
        var modulo = JSInterop.SetupModule("./js/atajos-validacion-inbound.js");
        modulo.Mode = JSRuntimeMode.Loose;
        var cut = Detalle();
        await Pulsar(cut, "Rechazar documento");

        await Atajo(cut, numero.ToString());

        Elegidos(cut).Should().Equal(motivo);
        Explicacion(cut).Should().Be(texto);
        cut.Find($"[data-motivo='{motivo}']").QuerySelector("kbd")!.TextContent.Should().Be(numero.ToString());
        modulo.Invocations.Should().Contain(i => i.Identifier == "enfocarAlFinal" && (string)i.Arguments[0]! == "vd-explicacion-rechazo");
        cut.FindAll("[data-motivo]").Should().OnlyContain(b => b.HasAttribute("data-lleva-al-texto"),
            "hasta que llega el foco, el navegador guarda lo que se teclea en vez de tomarlo por atajos");
        _servicio.Llamadas.Should().BeEmpty("elegir el motivo no rechaza");
    }

    [Fact]
    public async Task Cambiar_de_motivo_sustituye_el_texto_propuesto_y_no_pisa_el_retocado()
    {
        var cut = Detalle();
        await Pulsar(cut, "Rechazar documento");
        await cut.Find("[data-motivo='Documento ilegible']").ClickAsync(new());

        await cut.Find("[data-motivo='Formato no admitido']").ClickAsync(new());
        Explicacion(cut).Should().Be("Sube el documento en PDF.");

        cut.Find("#vd-explicacion-rechazo").Input("Sube el PDF original, no una foto.");
        await cut.Find("[data-motivo='Fuera de vigencia']").ClickAsync(new());

        Explicacion(cut).Should().Be("Sube el PDF original, no una foto.");
        Elegidos(cut).Should().Equal("Fuera de vigencia");
    }

    [Fact]
    public async Task Los_numeros_no_eligen_nada_fuera_del_rechazo()
    {
        var cut = Detalle();

        await Atajo(cut, "1");

        cut.FindAll("[data-motivo], textarea").Should().BeEmpty();
        _servicio.Llamadas.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true, false, false, false, 1)]
    [InlineData(false, true, false, false, 1)]
    [InlineData(true, false, true, false, 0)]
    [InlineData(true, false, false, true, 0)]
    [InlineData(false, false, false, false, 0)]
    public async Task Ctrl_Intro_envia_el_rechazo_una_sola_vez_y_nunca_por_repeticion_ni_al_componer_un_caracter(
        bool ctrl, bool meta, bool repetida, bool componiendo, int envios)
    {
        var cut = Detalle();
        await Pulsar(cut, "Rechazar documento");
        await Atajo(cut, "5");

        await cut.Find("#vd-explicacion-rechazo").KeyDownAsync(
            new KeyboardEventArgs { Key = "Enter", CtrlKey = ctrl, MetaKey = meta, Repeat = repetida, IsComposing = componiendo });

        _servicio.Llamadas.Should().HaveCount(envios);
        _servicio.Rechazos.Select(r => (r.Id, r.Motivo, r.Explicacion)).Should().Equal(Enumerable.Repeat(
            (IdA, "Firma o sello ausente", "Falta la firma o el sello. Sube el documento firmado."), envios));
    }

    [Theory]
    [InlineData("descartar")]
    [InlineData("pendientes")]
    [InlineData("ayuda")]
    [InlineData("salir")]
    public async Task Ctrl_Intro_no_envia_nada_con_otra_cosa_abierta(string abierto)
    {
        var cut = Detalle();
        await Pulsar(cut, "Rechazar documento");
        await Atajo(cut, "5");
        cut.Find("#vd-explicacion-rechazo").Input("Falta la firma de la segunda página.");
        var tecla = new KeyboardEventArgs { Key = "Enter", CtrlKey = true };
        switch (abierto)
        {
            case "descartar": await Atajo(cut, "Escape"); break;
            case "pendientes": await cut.Find(".vd-pendientes-boton").ClickAsync(new()); break;
            case "ayuda": await Atajo(cut, "?"); break;
            case "salir": await cut.InvokeAsync(() => Services.GetRequiredService<NavigationManager>().NavigateTo("/inbound/validacion")); break;
        }

        // El foco sigue en el texto hasta que lo abierto lo reciba.
        await cut.Find("#vd-explicacion-rechazo").KeyDownAsync(tecla);

        _servicio.Llamadas.Should().BeEmpty();
        cut.Find("#vd-explicacion-rechazo").GetAttribute("value").Should().Be("Falta la firma de la segunda página.");
    }

    [Theory]
    [InlineData("Rechazar documento")]
    [InlineData("Marcar documento incompleto")]
    public async Task Esc_con_texto_escrito_pregunta_antes_de_descartar(string accion)
    {
        var cut = Detalle();
        await Pulsar(cut, accion);
        cut.Find("textarea").Input("Falta la segunda página.");

        await Atajo(cut, "Escape");

        cut.Markup.Should().Contain("¿Descartar cambios?");
        cut.Find("textarea").GetAttribute("value").Should().Be("Falta la segunda página.");
        await Pulsar(cut, "Seguir editando");
        cut.Markup.Should().NotContain("¿Descartar cambios?");
        cut.Find("textarea").GetAttribute("value").Should().Be("Falta la segunda página.");

        await Atajo(cut, "Escape");
        await Pulsar(cut, "Descartar cambios");

        cut.FindAll("textarea").Should().BeEmpty();
        _servicio.Llamadas.Should().BeEmpty();
    }

    [Fact]
    public async Task Esc_con_el_texto_propuesto_intacto_cierra_sin_preguntar()
    {
        var cut = Detalle();
        await Pulsar(cut, "Rechazar documento");
        await Atajo(cut, "1");

        await Atajo(cut, "Escape");

        cut.Markup.Should().NotContain("¿Descartar cambios?");
        cut.FindAll("textarea").Should().BeEmpty();
    }

    [Theory]
    [InlineData(false, "Validar documento", "Intro para validar, Esc para cancelar.")]
    [InlineData(true, "Cancelar", "Esc para cancelar.")]
    public async Task El_dialogo_de_validar_abre_con_el_foco_segun_se_pueda_deshacer(bool certificado, string conFoco, string ayuda)
    {
        var documento = Documento(IdA, ResultadoLectura.ConError) with { SoloConclusionAptitud = certificado };
        var cut = Detalle(documento);
        if (certificado) ElegirConclusion(cut, "Apto");

        await Pulsar(cut, "Validar documento");

        var dialogo = cut.Find("[role=dialog]");
        dialogo.QuerySelectorAll("[data-foco-inicial]").Should().ContainSingle().Which.TextContent.Trim().Should().Be(conFoco);
        dialogo.QuerySelectorAll("[data-confirma]").Should().ContainSingle("Espacio no lo pulsa")
            .Which.TextContent.Trim().Should().Be("Validar documento");
        var texto = dialogo.QuerySelector("p.vd-mut")!.TextContent.Trim();
        if (certificado) texto.Should().Be("Pulsa «Validar documento» para confirmar o Esc para cancelar.");
        else texto.Should().Be(ayuda);
    }

    [Fact]
    public async Task El_certificado_ofrece_las_tres_conclusiones_sin_ninguna_elegida_y_V_reabre_el_dialogo()
    {
        var cut = Detalle(Documento(IdA) with { SoloConclusionAptitud = true });

        var opciones = cut.FindAll("#vd-conclusion input[type=radio]");
        opciones.Select(o => o.GetAttribute("value")).Should().Equal("Apto", "AptoConRestricciones", "NoApto");
        cut.FindAll("#vd-conclusion input[checked]").Should().BeEmpty();
        cut.FindAll("#vd-conclusion label").Select(l => l.TextContent.Trim()).Should().Equal("Apto", "Apto con restricciones", "No apto");
        Boton(cut, "Validar documento").HasAttribute("disabled").Should().BeTrue();

        ElegirConclusion(cut, "AptoConRestricciones");
        await Atajo(cut, "v");
        cut.FindAll("[role=dialog]").Should().ContainSingle();
        await Atajo(cut, "Escape");
        cut.FindAll("[role=dialog]").Should().BeEmpty();
        await Atajo(cut, "v");

        cut.FindAll("[role=dialog]").Should().ContainSingle();
        _servicio.Llamadas.Should().BeEmpty();
    }

    // ---------------------------------------------------------------- de una persona a sus documentos

    private static readonly Guid Persona = Guid.Parse("00000000-0000-0000-0000-0000000000f1");
    private static readonly Guid OtraPersona = Guid.Parse("00000000-0000-0000-0000-0000000000f2");
    private static readonly Guid CentroPedido = Guid.Parse("00000000-0000-0000-0000-0000000000e1");
    private static readonly Guid ContratoAqui = Guid.Parse("00000000-0000-0000-0000-0000000000c1");
    private static readonly Guid ContratoFuera = Guid.Parse("00000000-0000-0000-0000-0000000000c2");

    private static FiltroPersonaEnCentro Filtro(bool conEmpresa) => new(Persona, new HashSet<Guid> { ContratoAqui },
        conEmpresa ? new HashSet<Guid> { ContratoAqui } : new HashSet<Guid>());

    private PersonaEnCentroFalsa Personas => (PersonaEnCentroFalsa)Services.GetRequiredService<IPersonaEnCentroPorValidar>();

    private IRenderedComponent<DocumentosPorValidar> ColaDeLaPersona(params DocumentoPorValidar[] documentos)
    {
        _servicio.Cola = RespuestaValidacion<ColaValidacion>.Correcta(Cola(documentos));
        Services.GetRequiredService<NavigationManager>().NavigateTo($"inbound/validacion?centro={CentroPedido}&trabajador={Persona}");
        return Render<DocumentosPorValidar>();
    }

    private static DocumentoPorValidar DeTrabajador(Guid id, string nombre, Guid trabajador, Guid contrato) =>
        Fila(id, "Aptitud médica", nombre, "Montajes Ebro", ResultadoLectura.Correcto) with
        {
            TrabajadorId = trabajador,
            ContratoAccesoId = contrato,
        };

    private static DocumentoPorValidar DeEmpresa(Guid id, Guid contrato) =>
        Fila(id, "Seguro de responsabilidad civil", "Instalaciones Cinca", "Instalaciones Cinca", ResultadoLectura.Correcto) with
        {
            ContratoAccesoId = contrato,
        };

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 2)]
    public void La_cola_de_una_persona_deja_sus_documentos_del_Centro_y_los_de_su_Empresa_solo_si_bloquea(bool conEmpresa, int filas)
    {
        Personas.Respuesta = new PersonaEnCentro(Filtro(conEmpresa), "Ana Pérez", "Planta Norte", conEmpresa ? "Instalaciones Cinca" : null);

        var cut = ColaDeLaPersona(
            DeTrabajador(IdA, "Ana Pérez", Persona, ContratoAqui),
            DeTrabajador(IdB, "Ana Pérez fuera", Persona, ContratoFuera),
            DeTrabajador(IdC, "Luis Gil", OtraPersona, ContratoAqui),
            DeEmpresa(Guid.NewGuid(), ContratoAqui),
            DeEmpresa(Guid.NewGuid(), ContratoFuera));

        cut.FindAll("tbody tr input[type=checkbox]").Should().HaveCount(filas);
        cut.Markup.Should().NotContain("Luis Gil").And.NotContain("Ana Pérez fuera");
        var aviso = cut.Find("[data-filtro-persona]").TextContent;
        aviso.Should().Contain("Ana Pérez").And.Contain("Planta Norte");
        Personas.Peticiones.Should().Equal((CentroPedido.ToString(), Persona.ToString()));
        if (conEmpresa) aviso.Should().Contain("Instalaciones Cinca");
        else aviso.Should().NotContain("Instalaciones Cinca");
    }

    [Fact]
    public void Sin_documentos_de_esa_persona_el_texto_es_neutro()
    {
        Personas.Respuesta = new PersonaEnCentro(Filtro(false), "Ana Pérez", "Planta Norte");

        var cut = ColaDeLaPersona(DeTrabajador(IdC, "Luis Gil", OtraPersona, ContratoAqui));

        cut.Markup.Should().Contain("Ana Pérez no tiene documentos por validar en Planta Norte.");
        cut.Markup.Should().NotContain("Luis Gil");
        cut.Find(".estado-vacio").TextContent.Trim().Should().Be("Ana Pérez no tiene documentos por validar en Planta Norte.");
        cut.FindAll("table").Should().BeEmpty();
    }

    [Fact]
    public async Task Quitar_el_filtro_vuelve_a_la_cola_entera()
    {
        Personas.Respuesta = new PersonaEnCentro(Filtro(false), "Ana Pérez", "Planta Norte");
        var cut = ColaDeLaPersona(
            DeTrabajador(IdA, "Ana Pérez", Persona, ContratoAqui), DeTrabajador(IdC, "Luis Gil", OtraPersona, ContratoAqui));

        await cut.Find("[data-filtro-persona] button").ClickAsync(new());

        Services.GetRequiredService<NavigationManager>().Uri.Should().EndWith("/inbound/validacion");
        cut.Markup.Should().Contain("Luis Gil");
        cut.FindAll("[data-filtro-persona]").Should().BeEmpty();
    }

    [Fact]
    public async Task Quitar_el_filtro_conserva_el_resto_de_la_direccion()
    {
        Personas.Respuesta = new PersonaEnCentro(Filtro(false), "Ana Pérez", "Planta Norte");
        var cut = ColaDeLaPersona(DeTrabajador(IdA, "Ana Pérez", Persona, ContratoAqui));
        var navegacion = Services.GetRequiredService<NavigationManager>();
        navegacion.NavigateTo(navegacion.GetUriWithQueryParameter("otro", "1"));

        await cut.Find("[data-filtro-persona] button").ClickAsync(new());

        navegacion.Uri.Should().EndWith("/inbound/validacion?otro=1");
    }

    [Fact]
    public async Task Buscar_mientras_se_averigua_de_quien_se_trata_no_deja_la_cola_entera()
    {
        Personas.Respuesta = new PersonaEnCentro(Filtro(false), "Ana Pérez", "Planta Norte");
        var cut = ColaDeLaPersona(
            DeTrabajador(IdA, "Ana Pérez", Persona, ContratoAqui), DeTrabajador(IdC, "Ana Ruiz", OtraPersona, ContratoAqui));
        var navegacion = Services.GetRequiredService<NavigationManager>();
        var direccion = navegacion.Uri;
        await cut.Find("[data-filtro-persona] button").ClickAsync(new());
        cut.Markup.Should().Contain("Ana Ruiz");
        Personas.Espera = new();
        var busqueda = cut.FindComponent<BarraFiltros>().Instance.BusquedaChanged;
        await cut.InvokeAsync(() => navegacion.NavigateTo(direccion));
        Personas.Peticiones.Should().HaveCount(2, "se ha vuelto a la dirección de la persona");

        // Lo tecleado llega cuando la lista anterior ya se ha retirado.
        var buscar = cut.InvokeAsync(() => busqueda.InvokeAsync("ana"));
        Personas.Espera.SetResult();
        await buscar;

        cut.Markup.Should().Contain("Ana Pérez").And.NotContain("Ana Ruiz");
        cut.FindAll("[data-filtro-persona]").Should().ContainSingle();
        cut.FindComponent<BarraFiltros>().Instance.Busqueda.Should().Be("ana");
    }

    [Fact]
    public void Un_identificador_que_no_es_de_nadie_da_la_cola_vacia()
    {
        var cut = ColaDeLaPersona(DeTrabajador(IdA, "Ana Pérez", Persona, ContratoAqui), DeEmpresa(IdB, ContratoAqui));

        cut.Markup.Should().NotContain("Ana Pérez").And.NotContain("Instalaciones Cinca");
        cut.FindAll("table").Should().BeEmpty();
        cut.FindAll("[data-filtro-persona] button").Should().ContainSingle();
    }

    [Fact]
    public async Task Si_no_se_puede_leer_de_quien_se_trata_se_dice_como_error_y_se_puede_reintentar()
    {
        Personas.Respuesta = null;

        var cut = ColaDeLaPersona(DeTrabajador(IdA, "Ana Pérez", Persona, ContratoAqui));

        cut.Markup.Should().NotContain("Ana Pérez").And.NotContain("no tiene documentos por validar");
        cut.FindAll("table").Should().BeEmpty();
        cut.Find(".estado-vacio").TextContent.Should().Contain("No se pudo cargar la cola").And.Contain("Inténtalo de nuevo");

        Personas.Respuesta = new PersonaEnCentro(Filtro(false), "Ana Pérez", "Planta Norte");
        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Reintentar").ClickAsync(new());

        cut.FindAll("tbody tr input[type=checkbox]").Should().ContainSingle();
        cut.Find("[data-filtro-persona]").TextContent.Should().Contain("Ana Pérez");
    }

    [Fact]
    public async Task Al_cambiar_de_persona_la_lista_anterior_se_retira_y_la_nueva_llega_con_su_filtro()
    {
        Personas.Respuesta = new PersonaEnCentro(Filtro(false), "Ana Pérez", "Planta Norte");
        var cut = ColaDeLaPersona(
            DeTrabajador(IdA, "Ana Pérez", Persona, ContratoAqui), DeTrabajador(IdC, "Luis Gil", OtraPersona, ContratoAqui));
        await cut.Find("tbody tr input[type=checkbox]").ChangeAsync(new ChangeEventArgs { Value = true });
        cut.Markup.Should().Contain("dpv-fila-marcada");
        var empezar = Empezar(cut);
        var alEmpezar = cut.FindComponents<Boton>().First(b => b.Find("button").TextContent == empezar.TextContent).Instance.OnClick;
        var navegacion = Services.GetRequiredService<NavigationManager>();
        var otra = navegacion.ToAbsoluteUri($"/inbound/validacion?centro={Guid.NewGuid()}&trabajador={OtraPersona}").AbsoluteUri;
        Personas.Respuesta = new PersonaEnCentro(Filtro(false) with { TrabajadorId = OtraPersona }, "Luis Gil", "Planta Norte");
        Personas.Espera = new();

        await cut.InvokeAsync(() => navegacion.NavigateTo(otra));

        cut.FindAll("table").Should().BeEmpty();
        cut.FindAll("[data-filtro-persona]").Should().BeEmpty();
        cut.Markup.Should().NotContain("Ana Pérez");
        Empezar(cut).HasAttribute("disabled").Should().BeTrue();
        Services.GetRequiredService<FilasPorValidarEnPantalla>().Fila(IdA).Should().BeNull("la Vista rápida tampoco la ofrece");
        await cut.InvokeAsync(() => alEmpezar.InvokeAsync());
        navegacion.Uri.Should().Be(otra, "un clic que ya venía de camino no abre la lista retirada");

        await cut.InvokeAsync(() => Personas.Espera.SetResult());

        cut.WaitForAssertion(() => cut.FindAll("tbody tr input[type=checkbox]").Should().ContainSingle());
        cut.Markup.Should().Contain("Luis Gil").And.NotContain("Ana Pérez").And.NotContain("dpv-fila-marcada");
        cut.Find("[data-filtro-persona]").TextContent.Should().Contain("Luis Gil");
    }

    private static AngleSharp.Dom.IElement Empezar(IRenderedComponent<DocumentosPorValidar> cut) =>
        cut.FindAll("button").First(b => b.TextContent.Trim().StartsWith("Empezar", StringComparison.Ordinal));

    [Fact]
    public async Task Actualizar_la_lista_vuelve_a_averiguar_la_persona_y_lo_publica_todo_junto()
    {
        Personas.Respuesta = new PersonaEnCentro(Filtro(false), "Ana Pérez", "Planta Norte");
        var cut = ColaDeLaPersona(
            DeTrabajador(IdA, "Ana Pérez", Persona, ContratoAqui), DeTrabajador(IdB, "Ana Pérez", Persona, ContratoFuera),
            DeEmpresa(IdC, ContratoAqui));
        cut.FindAll("tbody tr input[type=checkbox]").Should().ContainSingle();
        // Mientras tanto se le ha añadido un contrato de acceso y ahora le bloquea su Empresa contratista.
        Personas.Respuesta = new PersonaEnCentro(
            new(Persona, new HashSet<Guid> { ContratoAqui, ContratoFuera }, new HashSet<Guid> { ContratoAqui }),
            "Ana Pérez", "Planta Norte", "Instalaciones Cinca");
        Personas.Espera = new();

        var actualizar = cut.FindAll("button").Single(b => b.TextContent.Trim() == "Actualizar la lista").ClickAsync(new());

        cut.FindAll("tbody tr input[type=checkbox]").Should().ContainSingle("lo anterior sigue a la vista hasta tener las dos cosas");
        cut.Find("[data-filtro-persona]").TextContent.Should().NotContain("Instalaciones Cinca");
        Personas.Espera.SetResult();
        await actualizar;

        Personas.Peticiones.Should().HaveCount(2);
        cut.FindAll("tbody tr input[type=checkbox]").Should().HaveCount(3);
        cut.Find("[data-filtro-persona]").TextContent.Should().Contain("Instalaciones Cinca");
    }

    /// <summary>Leer la cola aplica los veredictos vencidos: uno de ellos puede levantar lo que impedía entrar a la persona.</summary>
    [Fact]
    public void Lo_que_cambia_al_leer_la_cola_cuenta_ya_en_la_primera_carga()
    {
        Personas.Respuesta = new PersonaEnCentro(Filtro(true), "Ana Pérez", "Planta Norte", "Instalaciones Cinca");
        _servicio.AlLeerCola = () => Personas.Respuesta = new PersonaEnCentro(Filtro(false), "Ana Pérez", "Planta Norte");

        var cut = ColaDeLaPersona(DeTrabajador(IdA, "Ana Pérez", Persona, ContratoAqui), DeEmpresa(IdB, ContratoAqui));

        cut.FindAll("tbody tr input[type=checkbox]").Should().ContainSingle();
        cut.Markup.Should().NotContain("Instalaciones Cinca");
        Empezar(cut).TextContent.Should().Contain("1").And.NotContain("2");
    }

    [Fact]
    public void Con_la_validacion_desactivada_no_se_averigua_la_persona()
    {
        Services.GetRequiredService<NavigationManager>().NavigateTo($"inbound/validacion?centro={CentroPedido}&trabajador={Persona}");

        var cut = Render<DocumentosPorValidar>();

        cut.FindAll("table, [data-filtro-persona]").Should().BeEmpty();
        Personas.Peticiones.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_clic_que_ya_venia_de_camino_no_abre_una_fila_ni_un_grupo_de_la_lista_retirada()
    {
        Personas.Respuesta = new PersonaEnCentro(Filtro(false), "Ana Pérez", "Planta Norte");
        var cut = ColaDeLaPersona(
            DeTrabajador(IdA, "Ana Pérez", Persona, ContratoAqui), DeTrabajador(IdC, "Luis Gil", OtraPersona, ContratoAqui));
        // bUnit no deja pulsar lo que ya no está pintado: el manejador de la fila se llama como lo llamaría el clic atrasado.
        var alAbrirFila = typeof(DocumentosPorValidar)
            .GetMethod("AbrirAsync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .CreateDelegate<Func<Guid, Task>>(cut.Instance);
        var alEmpezarGrupo = cut.FindComponents<Boton>().Single(b => b.Markup.Contains("Empezar con este grupo")).Instance.OnClick;
        var navegacion = Services.GetRequiredService<NavigationManager>();
        var otra = navegacion.ToAbsoluteUri($"/inbound/validacion?centro={CentroPedido}&trabajador={OtraPersona}").AbsoluteUri;
        Personas.Respuesta = new PersonaEnCentro(Filtro(false) with { TrabajadorId = OtraPersona }, "Luis Gil", "Planta Norte");
        Personas.Espera = new();

        await cut.InvokeAsync(async () =>
        {
            navegacion.NavigateTo(otra);
            await alAbrirFila(IdA);
            await alEmpezarGrupo.InvokeAsync();
        });

        navegacion.Uri.Should().Be(otra);
        await cut.InvokeAsync(() => Personas.Espera.SetResult());
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Luis Gil"));
        await cut.InvokeAsync(() => alAbrirFila(IdA));
        navegacion.Uri.Should().Be(otra, "esa fila no está en la lista nueva");
    }

    /// <summary>Entre una página y otra puede cambiar el día o la participación: la persona y sus documentos son de la misma lectura.</summary>
    [Fact]
    public async Task Cambiar_de_pagina_vuelve_a_averiguar_la_persona()
    {
        Personas.Respuesta = new PersonaEnCentro(Filtro(false), "Ana Pérez", "Planta Norte");
        var cut = ColaDeLaPersona([.. Enumerable.Range(0, 25).Select(_ => DeTrabajador(Guid.NewGuid(), "Ana Pérez", Persona, ContratoAqui))]);

        var paginador = cut.FindComponent<PaginadorSimple>().Instance.PaginaActualChanged;
        await cut.InvokeAsync(() => paginador.InvokeAsync(2));

        cut.FindAll("tbody tr input[type=checkbox]").Should().HaveCount(5);
        Personas.Peticiones.Should().HaveCount(2);

        Personas.Respuesta = PersonaEnCentro.Desconocida;
        await cut.InvokeAsync(() => paginador.InvokeAsync(1));

        cut.Markup.Should().NotContain("Ana Pérez", "ya no participa en el Centro");
        cut.FindAll("table").Should().BeEmpty();
    }
}
