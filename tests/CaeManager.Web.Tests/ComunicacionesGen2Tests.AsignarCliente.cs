using System.Reflection;
using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.Commands.AsignarClienteConversacion;
using CaeManager.Application.Comunicaciones.Queries.ObtenerConversacionPorId;
using CaeManager.Application.Comunicaciones.Queries.ObtenerMacros;
using CaeManager.Domain.Common;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Comunicaciones.Components;
using CaeManager.Web.Features.Comunicaciones.Pages;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>«Asignar» el Cliente empresarial viaja con la versión de la conversación que se veía al elegirlo, y con otra deja de valer.</summary>
public partial class ComunicacionesGen2Tests
{
    /// <summary>
    /// Un hilo sin Cliente empresarial cuya versión guardada avanza al llamar a <c>Cambiar</c> sin que la pantalla se entere, y que
    /// responde a «Asignar» como el Command real: conflicto si la versión que llega no es la guardada.
    /// </summary>
    private (Escenario Escenario, Func<Guid> Guardada, Action Cambiar) HiloSinClienteEmpresarial()
    {
        var escenario = new Escenario();
        var conversacion = Conversacion("Sin identificar");
        escenario.Conversaciones.Add(conversacion);
        var detalle = DetalleDe(conversacion);
        escenario.Interceptar = p => p switch
        {
            ObtenerConversacionPorIdQuery => Task.FromResult<object?>(detalle),
            AsignarClienteConversacionCommand c => Task.FromResult<object?>(
                c.VersionVista == detalle.Version ? Result.Exito() : Result.Fallo(ConcurrenciaOptimista.Conflicto("esta conversación"))),
            _ => null
        };
        return (escenario, () => detalle.Version, () => detalle = detalle with { Version = Guid.NewGuid() });
    }

    private static AngleSharp.Dom.IElement SelectorDeClienteEmpresarial(IRenderedComponent<Bandeja> cut) =>
        cut.FindAll(".bandeja-centro-acciones select").Single(s => s.TextContent.Contains("Asignar Cliente empresarial…"));

    private static Task ElegirClienteEmpresarialAsync(IRenderedComponent<Bandeja> cut) =>
        SelectorDeClienteEmpresarial(cut).ChangeAsync(new ChangeEventArgs { Value = ValorDeLaOpcionPintada(cut) });

    /// <summary>El valor que tiene hoy en el navegador la opción de Ebro: el que viajaría al elegirla.</summary>
    private static string ValorDeLaOpcionPintada(IRenderedComponent<Bandeja> cut) =>
        SelectorDeClienteEmpresarial(cut).QuerySelectorAll("option").Select(o => o.GetAttribute("value")!).Single(v => v.EndsWith(ClienteEbroId.ToString()));

    private static Task PulsarAsignarAsync(IRenderedComponent<Bandeja> cut) =>
        Boton(cut, ".bandeja-centro-acciones button", "Asignar").ClickAsync(new());

    private static List<Guid> VersionesEnviadas(MediadorControlado mediador) =>
        [.. mediador.Enviados.OfType<AsignarClienteConversacionCommand>().Select(c => c.VersionVista)];

    private static Guid VersionPintada(IRenderedComponent<Bandeja> cut) =>
        cut.FindComponent<CabeceraConversacion>().Instance.Detalle.Version;

    private const string AvisoConversacionCambiada = "La conversación ha cambiado. Revísala antes de asignar";

    private int AvisosDeConversacionCambiada() =>
        Services.GetRequiredService<ToastService>().Mensajes.Count(m => m.Mensaje.StartsWith(AvisoConversacionCambiada));

    private static EleccionClienteEmpresarial? Eleccion(IRenderedComponent<Bandeja> cut) => (EleccionClienteEmpresarial?)Campo(cut, "_eleccionDeCliente");

    private static object? Campo(IRenderedComponent<Bandeja> cut, string nombre) =>
        typeof(Bandeja).GetField(nombre, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(cut.Instance);

    [Fact]
    public async Task Sin_cambios_Asignar_envia_la_version_mostrada_y_no_avisa_de_ninguno()
    {
        var (escenario, guardada, _) = HiloSinClienteEmpresarial();
        var (cut, mediador) = Renderizar(escenario);
        await SeleccionarFila(cut, "Sin identificar");
        await ElegirClienteEmpresarialAsync(cut);
        SelectorDeClienteEmpresarial(cut).GetAttribute("value").Should().Be(ValorDeLaOpcionPintada(cut), "el selector muestra lo elegido");

        await PulsarAsignarAsync(cut);

        VersionesEnviadas(mediador).Should().Equal(guardada());
        mediador.Enviados.OfType<AsignarClienteConversacionCommand>().Single().ClienteId.Should().Be(ClienteEbroId);
        HayToast(this, "Conversación asignada al Cliente.").Should().BeTrue();
        AvisosDeConversacionCambiada().Should().Be(0);
    }

    /// <summary>El segundo clic de un doble clic llega cuando el conflicto ya recargó: no puede asignar sobre lo recién leído.</summary>
    [Fact]
    public async Task Tras_un_conflicto_se_recarga_la_eleccion_se_retira_y_otro_clic_no_asigna()
    {
        var (escenario, guardada, cambiar) = HiloSinClienteEmpresarial();
        var (cut, mediador) = Renderizar(escenario);
        await SeleccionarFila(cut, "Sin identificar");
        await ElegirClienteEmpresarialAsync(cut);
        var mostrada = guardada();
        cambiar();

        await PulsarAsignarAsync(cut);

        VersionesEnviadas(mediador).Should().Equal(mostrada);
        HayToast(this, "Otra persona modificó esta conversación").Should().BeTrue();
        AvisosDeConversacionCambiada().Should().Be(0, "el conflicto ya lo dice");
        cut.WaitForAssertion(() => VersionPintada(cut).Should().Be(guardada(), "el conflicto recarga el hilo abierto"));
        Eleccion(cut).Should().BeNull();
        SelectorDeClienteEmpresarial(cut).GetAttribute("value").Should().BeNullOrEmpty();
        Boton(cut, ".bandeja-centro-acciones button", "Asignar").HasAttribute("disabled").Should().BeTrue();

        // El clic que salió antes de que el navegador pintara el botón deshabilitado.
        await InvocarPrivado(cut, "AsignarClienteTriageAsync");

        VersionesEnviadas(mediador).Should().Equal(mostrada);
        AvisosDeConversacionCambiada().Should().Be(1);

        // Volver a elegir sobre lo recargado es una decisión nueva.
        await ElegirClienteEmpresarialAsync(cut);
        await PulsarAsignarAsync(cut);

        VersionesEnviadas(mediador).Should().Equal(mostrada, guardada());
        HayToast(this, "Conversación asignada al Cliente.").Should().BeTrue();
    }

    [Fact]
    public async Task Un_doble_clic_con_la_asignacion_en_vuelo_la_envia_una_vez()
    {
        var (escenario, _, _) = HiloSinClienteEmpresarial();
        var (cut, mediador) = Renderizar(escenario);
        await SeleccionarFila(cut, "Sin identificar");
        await ElegirClienteEmpresarialAsync(cut);
        var retenida = Retenida();
        var anterior = escenario.Interceptar;
        escenario.Interceptar = p => p is AsignarClienteConversacionCommand ? retenida.Task : anterior(p);

        var primero = PulsarAsignarAsync(cut);
        await InvocarPrivado(cut, "AsignarClienteTriageAsync");
        await cut.InvokeAsync(() => retenida.SetResult(Result.Exito()));
        await primero;

        VersionesEnviadas(mediador).Should().ContainSingle();
        AvisosDeConversacionCambiada().Should().Be(0);
    }

    [Fact]
    public async Task Una_recarga_con_otra_version_retira_la_eleccion_y_avisa()
    {
        var (escenario, guardada, cambiar) = HiloSinClienteEmpresarial();
        var (cut, mediador) = Renderizar(escenario);
        await SeleccionarFila(cut, "Sin identificar");
        await ElegirClienteEmpresarialAsync(cut);
        cambiar();

        await RecibirMensajeAsync(cut, Guid.NewGuid());

        VersionPintada(cut).Should().Be(guardada());
        Eleccion(cut).Should().BeNull();
        SelectorDeClienteEmpresarial(cut).GetAttribute("value").Should().BeNullOrEmpty();
        AvisosDeConversacionCambiada().Should().Be(1);

        await InvocarPrivado(cut, "AsignarClienteTriageAsync");

        VersionesEnviadas(mediador).Should().BeEmpty("la elección se hizo sobre lo que ya no se ve");
    }

    [Fact]
    public async Task Una_recarga_con_la_misma_version_conserva_la_eleccion()
    {
        var (escenario, guardada, _) = HiloSinClienteEmpresarial();
        var (cut, mediador) = Renderizar(escenario);
        await SeleccionarFila(cut, "Sin identificar");
        await ElegirClienteEmpresarialAsync(cut);

        await InvocarPrivado(cut, "CargarDetalleAsync");
        await PulsarAsignarAsync(cut);

        VersionesEnviadas(mediador).Should().Equal(guardada());
        AvisosDeConversacionCambiada().Should().Be(0);
    }

    /// <summary>
    /// La página ya leyó el detalle nuevo y el navegador todavía enseña el anterior, con «Asignar» habilitado. El clic que llega en ese
    /// hueco no asigna: ni sobre la versión nueva, que nadie ha visto, ni con la elección anterior.
    /// </summary>
    [Fact]
    public async Task Un_clic_entre_leer_el_detalle_nuevo_y_pintarlo_no_asigna_y_avisa()
    {
        var (escenario, guardada, cambiar) = HiloSinClienteEmpresarial();
        var (cut, mediador) = Renderizar(escenario);
        await SeleccionarFila(cut, "Sin identificar");
        await ElegirClienteEmpresarialAsync(cut);
        var mostrada = guardada();
        cambiar();
        var retenida = Retenida();
        var anterior = escenario.Interceptar;
        escenario.Interceptar = p => p is ObtenerMacrosQuery ? retenida.Task : anterior(p);
        var recarga = RecibirMensajeAsync(cut, Guid.NewGuid());
        cut.WaitForState(() => ((ConversacionDetalleDto)Campo(cut, "_detalle")!).Version == guardada());
        VersionPintada(cut).Should().Be(mostrada, "la prueba necesita el hueco entre leer y pintar");
        Boton(cut, ".bandeja-centro-acciones button", "Asignar").HasAttribute("disabled").Should().BeFalse("el navegador aún ofrece asignar");

        await PulsarAsignarAsync(cut);

        VersionesEnviadas(mediador).Should().BeEmpty();
        AvisosDeConversacionCambiada().Should().BePositive();
        escenario.Interceptar = anterior;
        await cut.InvokeAsync(() => retenida.SetResult(new List<MacroListaDto>()));
        await recarga;
        VersionesEnviadas(mediador).Should().BeEmpty();
    }

    /// <summary>
    /// El servidor ya pintó el detalle nuevo y el navegador no lo ha recibido: la opción que se elige lleva la versión anterior. Leer la
    /// versión al atender el cambio la daría por vista.
    /// </summary>
    [Fact]
    public async Task Una_opcion_elegida_en_el_navegador_con_la_version_anterior_no_vale_y_avisa()
    {
        var (escenario, guardada, cambiar) = HiloSinClienteEmpresarial();
        var (cut, mediador) = Renderizar(escenario);
        await SeleccionarFila(cut, "Sin identificar");
        var opcionAnterior = ValorDeLaOpcionPintada(cut);
        cambiar();
        await RecibirMensajeAsync(cut, Guid.NewGuid());
        VersionPintada(cut).Should().Be(guardada());
        AvisosDeConversacionCambiada().Should().Be(0, "sin nada elegido no hay de qué avisar");

        await SelectorDeClienteEmpresarial(cut).ChangeAsync(new ChangeEventArgs { Value = opcionAnterior });
        await InvocarPrivado(cut, "AsignarClienteTriageAsync");

        Eleccion(cut).Should().BeNull();
        AvisosDeConversacionCambiada().Should().Be(2, "avisan la elección y el clic");
        VersionesEnviadas(mediador).Should().BeEmpty();
    }

    /// <summary>
    /// Lo elegido en una conversación no pasa a la siguiente ni espera a que se vuelva a ella, y tampoco avisa de un cambio que nadie
    /// ha hecho: ni al abrir la otra, ni si el navegador manda tarde una opción de la primera.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Elegir_en_una_conversacion_y_abrir_otra_retira_la_eleccion_sin_avisar(bool llegaTardeOtraEleccion)
    {
        var (primera, segunda) = (Conversacion("Primera sin identificar"), Conversacion("Segunda sin identificar"));
        var detalles = new[] { primera, segunda }.ToDictionary(c => c.Id, DetalleDe);
        var escenario = new Escenario();
        escenario.Conversaciones.AddRange([primera, segunda]);
        var retenida = Retenida();
        var retener = false;
        escenario.Interceptar = p => p is ObtenerConversacionPorIdQuery q
            ? retener && q.Id == segunda.Id ? retenida.Task : Task.FromResult<object?>(detalles[q.Id])
            : null;
        var (cut, mediador) = Renderizar(escenario);
        await SeleccionarFila(cut, primera.Asunto);
        await ElegirClienteEmpresarialAsync(cut);
        var elegida = Eleccion(cut)!.Value;
        elegida.Conversacion.Should().Be(primera.Id);
        retener = true;

        var apertura = InvocarPrivado(cut, "SeleccionarConversacionAsync", segunda.Id);
        cut.WaitForState(() => (Guid?)Campo(cut, "_conversacionSeleccionadaId") == segunda.Id);
        Eleccion(cut).Should().BeNull("se retira al abrir la otra, sin esperar a su detalle");
        if (llegaTardeOtraEleccion)
        {
            await cut.InvokeAsync(() => typeof(Bandeja).GetMethod("ElegirClienteTriage", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(cut.Instance, [elegida.Valor]));
            Eleccion(cut).Should().BeNull("era de la conversación que ya no está abierta");
        }

        await cut.InvokeAsync(() => retenida.SetResult(detalles[segunda.Id]));
        await apertura;

        cut.WaitForAssertion(() => VersionPintada(cut).Should().Be(detalles[segunda.Id].Version));
        AvisosDeConversacionCambiada().Should().Be(0);
        Boton(cut, ".bandeja-centro-acciones button", "Asignar").HasAttribute("disabled").Should().BeTrue();
        await SeleccionarFila(cut, primera.Asunto);
        cut.WaitForAssertion(() => VersionPintada(cut).Should().Be(elegida.VersionVista));
        Eleccion(cut).Should().BeNull("volver a la primera empieza sin nada elegido");
        AvisosDeConversacionCambiada().Should().Be(0);
        VersionesEnviadas(mediador).Should().BeEmpty();
    }

    /// <summary>Elegir otro Cliente empresarial con la asignación en vuelo no avisa de un cambio que es el suyo propio.</summary>
    [Fact]
    public async Task Una_eleccion_que_llega_con_la_asignacion_en_vuelo_no_avisa_de_un_cambio_ajeno()
    {
        var (escenario, guardada, cambiar) = HiloSinClienteEmpresarial();
        var (cut, mediador) = Renderizar(escenario);
        await SeleccionarFila(cut, "Sin identificar");
        await ElegirClienteEmpresarialAsync(cut);
        var enviada = guardada();
        var retenida = Retenida();
        var anterior = escenario.Interceptar;
        escenario.Interceptar = p => p is AsignarClienteConversacionCommand ? retenida.Task : anterior(p);

        var asignacion = PulsarAsignarAsync(cut);
        SelectorDeClienteEmpresarial(cut).HasAttribute("disabled").Should().BeTrue();
        // La opción que salió del navegador antes de que se pintara el selector deshabilitado.
        await cut.InvokeAsync(() => typeof(Bandeja).GetMethod("ElegirClienteTriage", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(cut.Instance, [(Eleccion(cut)!.Value with { Cliente = Guid.NewGuid() }).Valor]));
        cambiar();
        await cut.InvokeAsync(() => retenida.SetResult(Result.Exito()));
        await asignacion;

        VersionesEnviadas(mediador).Should().Equal(enviada);
        Eleccion(cut).Should().BeNull();
        HayToast(this, "Conversación asignada al Cliente.").Should().BeTrue();
        AvisosDeConversacionCambiada().Should().Be(0);
    }

    /// <summary>
    /// Si otra persona llevó la conversación a un Cliente empresarial fuera de la cartera de quien asigna, el Command no responde el
    /// conflicto sino que no la encuentra; y si a esa persona se le revocó la cartera, lo que no encuentra es el Cliente empresarial.
    /// En los dos el hilo se cierra, como con cualquier otra denegación, en vez de quedarse a la vista.
    /// </summary>
    [Theory]
    [InlineData("Conversacion.NoEncontrada")]
    [InlineData("Cliente.NoEncontrado")]
    public async Task Si_al_asignar_ya_no_se_tiene_acceso_a_la_conversacion_se_cierra(string codigo)
    {
        var (escenario, _, _) = HiloSinClienteEmpresarial();
        var (cut, mediador) = Renderizar(escenario);
        await SeleccionarFila(cut, "Sin identificar");
        await ElegirClienteEmpresarialAsync(cut);
        escenario.Interceptar = p => p switch
        {
            ObtenerConversacionPorIdQuery => Task.FromResult<object?>(null),
            AsignarClienteConversacionCommand => Task.FromResult<object?>(
                Result.Fallo(Error.Crear(codigo, "Ya no está a tu alcance."))),
            _ => null
        };

        await PulsarAsignarAsync(cut);

        VersionesEnviadas(mediador).Should().ContainSingle();
        HayToast(this, "Ya no está a tu alcance.").Should().BeTrue();
        cut.FindAll(".bandeja-centro-titulo h2").Should().BeEmpty();
        cut.FindComponents<CabeceraConversacion>().Should().BeEmpty();
        // Con el Cliente empresarial no encontrado la elección se conserva; abrir cualquier conversación la vacía.
        if (codigo == "Conversacion.NoEncontrada") Eleccion(cut).Should().BeNull();
        AvisosDeConversacionCambiada().Should().Be(0);
    }

    /// <summary>Un fallo que no es de versión no cambia lo que se veía: la elección sigue valiendo y se puede reintentar.</summary>
    [Fact]
    public async Task Un_fallo_que_no_es_de_version_conserva_la_eleccion()
    {
        var (escenario, _, _) = HiloSinClienteEmpresarial();
        var anterior = escenario.Interceptar;
        escenario.Interceptar = p => p is AsignarClienteConversacionCommand
            ? Task.FromResult<object?>(Result.Fallo(Error.Crear("Cliente.NoEncontrado", "No encontramos este Cliente.")))
            : anterior(p);
        var (cut, mediador) = Renderizar(escenario);
        await SeleccionarFila(cut, "Sin identificar");
        await ElegirClienteEmpresarialAsync(cut);
        var lecturas = mediador.Enviados.OfType<ObtenerConversacionPorIdQuery>().Count();

        await PulsarAsignarAsync(cut);

        mediador.Enviados.OfType<ObtenerConversacionPorIdQuery>().Should().HaveCount(lecturas + 1, "se comprueba si el hilo sigue a la vista");
        cut.FindComponents<CabeceraConversacion>().Should().ContainSingle();
        Eleccion(cut)!.Value.Cliente.Should().Be(ClienteEbroId);
        AvisosDeConversacionCambiada().Should().Be(0);
    }
}
