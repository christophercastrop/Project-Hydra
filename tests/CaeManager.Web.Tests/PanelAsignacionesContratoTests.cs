using Bunit;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.DecidirAsignacionTrabajador;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerAsignacionesContratoAcceso;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Components;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>
/// Las asignaciones del contrato de acceso para la Gestora CAE del Tenant TCE (maqueta «El Gestor CAE confirma o rechaza la
/// asignación», tableros 1 a 3; DECISION_LOG 2026-12-11): qué enseña cada estado, qué pide cada botón y qué hace con cada
/// respuesta. La autoridad, el cupo y la cartera son del Command y de su función (DecidirAsignacionTrabajadorCommandTests y
/// DecisionAsignacionesTceBajoRuntimeTests); aquí se fija que la pantalla no decide en su lugar.
/// </summary>
public class PanelAsignacionesContratoTests : BunitContext
{
    private static readonly Guid ContratoId = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid Raul = Guid.Parse("cccccccc-0000-0000-0000-000000000001");
    private static readonly Guid Marina = Guid.Parse("cccccccc-0000-0000-0000-000000000002");
    private static readonly Guid Daniel = Guid.Parse("cccccccc-0000-0000-0000-000000000003");
    private static readonly Guid Sara = Guid.Parse("cccccccc-0000-0000-0000-000000000004");
    private static readonly Guid Carmen = Guid.Parse("cccccccc-0000-0000-0000-000000000005");
    private static readonly DateTime Asignada = new(2026, 12, 9, 9, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Decidida = new(2026, 12, 3, 9, 0, 0, DateTimeKind.Utc);

    private readonly MediadorDePrueba _mediador = new();
    private int _decididas;

    public PanelAsignacionesContratoTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddScoped<IMediator>(_ => _mediador);
        Services.AddScoped<ToastService>();
    }

    private static AsignacionContratoAccesoDto Pendiente(Guid id, string nombre, string apellidos) =>
        new(id, Guid.NewGuid(), nombre, apellidos, null, EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar, Guid.NewGuid(), Asignada, null);

    private static AsignacionContratoAccesoDto Confirmada(Guid id, string nombre, string apellidos, string dni) =>
        new(id, Guid.NewGuid(), nombre, apellidos, dni, EstadoAsignacionTrabajadorContrato.Confirmada, Guid.NewGuid(), Asignada.AddDays(-7), Decidida);

    private static AsignacionContratoAccesoDto Rechazada(Guid id, string nombre, string apellidos) =>
        new(id, Guid.NewGuid(), nombre, apellidos, null, EstadoAsignacionTrabajadorContrato.Rechazada, Guid.NewGuid(), Asignada.AddDays(-8), Decidida.AddDays(2));

    /// <summary>Tres por decidir, una Confirmada y una Rechazada, como el tablero 1.</summary>
    private static List<AsignacionContratoAccesoDto> Lista() =>
    [
        Pendiente(Raul, "Raúl", "Beltrán Nogués"),
        Pendiente(Marina, "Marina", "Español Cabrera"),
        Pendiente(Daniel, "Daniel", "Ortín Sanz"),
        Confirmada(Sara, "Sara", "Lahoz Pérez", "12345678Z"),
        Rechazada(Carmen, "Carmen", "Viñas Lahoz"),
    ];

    private IRenderedComponent<PanelAsignacionesContrato> Panel(int? cupo = 20)
    {
        var cut = Render<PanelAsignacionesContrato>(p => p
            .Add(c => c.ContratoId, ContratoId)
            .Add(c => c.Empresa, "Montajes Moncayo S.L.")
            .Add(c => c.Contrato, "Plataforma Zaragoza Norte")
            .Add(c => c.Cupo, cupo)
            .Add(c => c.OnDecidido, () => _decididas++));
        cut.WaitForState(() => !cut.Markup.Contains("esqueleto-lista"), TimeSpan.FromSeconds(5));
        return cut;
    }

    private static AngleSharp.Dom.IElement FilaDe(IRenderedComponent<PanelAsignacionesContrato> cut, Guid asignacion) =>
        cut.Find($"tr[data-asignacion='{asignacion}']");

    private static Task PulsarAsync(IRenderedComponent<PanelAsignacionesContrato> cut, string texto) =>
        cut.FindAll("button").Last(b => b.TextContent.Trim() == texto).ClickAsync(new MouseEventArgs());

    private static Task PulsarEnFilaAsync(AngleSharp.Dom.IElement fila, string texto) =>
        fila.QuerySelectorAll("button").Single(b => b.TextContent.Trim() == texto).ClickAsync(new MouseEventArgs());

    private static void Marcar(IRenderedComponent<PanelAsignacionesContrato> cut, Guid asignacion) =>
        FilaDe(cut, asignacion).QuerySelector("input[type=checkbox]")!.Change(true);

    private List<DecidirAsignacionTrabajadorCommand> Decisiones => _mediador.Enviadas.OfType<DecidirAsignacionTrabajadorCommand>().ToList();

    private string Toasts => string.Join(" | ", Services.GetRequiredService<ToastService>().Mensajes.Select(m => m.Mensaje));

    // ------------------------------------------------------------ Tablero 1: la ficha

    [Fact]
    public void Cada_fila_dice_su_estado_y_el_DNI_solo_sale_enmascarado_de_una_confirmada()
    {
        _mediador.Lectura = Lista();

        var cut = Panel();

        cut.Find("[data-pieza=asignaciones-por-decidir]").TextContent.Should()
            .Contain("Tienes 3 asignaciones por decidir.").And.Contain("Una asignación pendiente no ocupa el máximo del contrato.");
        cut.Find("[data-pieza=asignaciones-metricas]").TextContent.Should()
            .Contain("Asignaciones confirmadas").And.Contain("1 de 20").And.Contain("Asignadas por Montajes Moncayo S.L.");

        var raul = FilaDe(cut, Raul);
        raul.TextContent.Should().Contain("Raúl Beltrán Nogués").And.Contain("Se muestra al confirmar").And.Contain("Pendiente de confirmar")
            .And.Contain("Asignada el 09/12/2026");
        raul.QuerySelectorAll("button").Select(b => b.TextContent.Trim()).Should().Equal("Confirmar asignación", "Rechazar asignación");
        raul.QuerySelector("input[type=checkbox]").Should().NotBeNull();

        var sara = FilaDe(cut, Sara);
        sara.TextContent.Should().Contain("DNI ****678Z").And.NotContain("12345678Z").And.Contain("Confirmada el 03/12/2026");
        sara.QuerySelector("input[type=checkbox]").Should().BeNull("solo se seleccionan las que están por decidir");
        sara.QuerySelector("button[aria-haspopup=menu]")!.GetAttribute("aria-label").Should().Be("Más acciones de la asignación de Sara Lahoz Pérez");

        var carmen = FilaDe(cut, Carmen);
        carmen.TextContent.Should().Contain("Rechazada").And.Contain("No se muestra").And.Contain("Montajes Moncayo S.L. tiene que volver a asignarla");
        carmen.QuerySelectorAll("button").Should().BeEmpty("una rechazada no se vuelve a confirmar");

        cut.Find(".lista-pie").TextContent.Should().Contain("5 de 5 Trabajadores");
        cut.Markup.Should().NotContain("Asignar Trabajadores", "la Gestora CAE no asigna: solo decide");
        _mediador.Enviadas.OfType<ObtenerAsignacionesContratoAccesoQuery>().Should().ContainSingle().Which.ContratoAccesoId.Should().Be(ContratoId);
    }

    [Fact]
    public async Task La_franja_filtra_por_estado_sin_volver_a_leer()
    {
        _mediador.Lectura = Lista();
        var cut = Panel();

        await cut.Find("button[data-estado=Confirmada]").ClickAsync(new MouseEventArgs());

        cut.FindAll("tr[data-asignacion]").Select(t => t.GetAttribute("data-asignacion")).Should().Equal(Sara.ToString());
        cut.Find(".lista-pie").TextContent.Should().Contain("1 de 5 Trabajadores");
        _mediador.Enviadas.OfType<ObtenerAsignacionesContratoAccesoQuery>().Should().ContainSingle();
    }

    [Fact]
    public void Sin_asignaciones_lo_dice_y_sin_lectura_no_pinta_nada()
    {
        _mediador.Lectura = [];
        Panel().Find("[data-pieza=asignaciones-vacio]").TextContent.Should().Contain("Montajes Moncayo S.L. aún no ha asignado Trabajadores");

        _mediador.Lectura = null;
        var sinLectura = Panel();
        sinLectura.FindAll("table").Should().BeEmpty();
        sinLectura.Markup.Trim().Should().BeEmpty("la Query no dice si falta el permiso o el contrato no se ve");
    }

    [Fact]
    public void Con_todas_decididas_no_hay_seleccion_y_lo_dice()
    {
        _mediador.Lectura = [Confirmada(Sara, "Sara", "Lahoz Pérez", "12345678Z"), Rechazada(Carmen, "Carmen", "Viñas Lahoz")];

        var cut = Panel();

        cut.Find("[data-pieza=asignaciones-decididas]").TextContent.Should().Contain("No tienes asignaciones por decidir en este contrato.");
        cut.FindAll("input[type=checkbox]").Should().BeEmpty();
    }

    // ------------------------------------------------------------ Confirmar y rechazar, una a una

    [Fact]
    public async Task Confirmar_una_que_cabe_no_pide_dialogo_ni_supera_el_maximo()
    {
        _mediador.Lectura = Lista();
        _mediador.TrasDecidir = d => _mediador.Lectura = _mediador.Lectura!
            .Select(a => a.AsignacionId == d.AsignacionId ? a with { Estado = EstadoAsignacionTrabajadorContrato.Confirmada, Dni = "11111111H", DecididaEnUtc = Decidida } : a)
            .ToList();
        var cut = Panel();

        await PulsarEnFilaAsync(FilaDe(cut, Raul), "Confirmar asignación");

        cut.FindAll("[role=dialog]").Should().BeEmpty();
        Decisiones.Should().ContainSingle().Which.Should().Be(
            new DecidirAsignacionTrabajadorCommand(ContratoId, Raul, DecisionAsignacionTrabajador.Confirmar, SuperarCupo: false));
        Toasts.Should().Contain("Has confirmado la asignación de Raúl Beltrán Nogués. Ya ves su DNI y sus documentos.");
        FilaDe(cut, Raul).TextContent.Should().Contain("DNI ****111H");
        _decididas.Should().Be(1, "la ficha relee las credenciales tras una decisión que cambió algo");
    }

    [Fact]
    public async Task Confirmar_con_el_maximo_lleno_pide_confirmacion_expresa_antes_de_enviar()
    {
        _mediador.Lectura = Lista();
        var cut = Panel(cupo: 1);

        await PulsarEnFilaAsync(FilaDe(cut, Raul), "Confirmar asignación");

        Decisiones.Should().BeEmpty("con la lista llena no se envía sin la confirmación expresa");
        var dialogo = cut.Find("[role=dialog]");
        dialogo.TextContent.Should().Contain("¿Confirmar la asignación de Raúl Beltrán Nogués?").And.Contain("Supera el máximo del contrato")
            .And.Contain("Hoy hay 1 de 1 asignaciones confirmadas; con esta serían 2 de 1.").And.Contain("Plataforma Zaragoza Norte");

        await PulsarAsync(cut, "Confirmar y superar el máximo");

        Decisiones.Should().ContainSingle().Which.SuperarCupo.Should().BeTrue();
    }

    [Fact]
    public async Task Si_la_funcion_dice_que_no_cabe_aunque_la_lista_dijera_que_si_abre_el_dialogo_de_superar()
    {
        _mediador.Lectura = Lista();
        _mediador.Respuesta = d => d.SuperarCupo
            ? Result.Exito(ResultadoDecisionAsignacionTrabajador.Confirmada)
            : Result.Fallo<ResultadoDecisionAsignacionTrabajador>(DecisionAsignacionTrabajadorErrores.SuperaCupo);
        var cut = Panel();

        await PulsarEnFilaAsync(FilaDe(cut, Raul), "Confirmar asignación");

        cut.Find("[role=dialog]").TextContent.Should().Contain("Confirmarla supera el máximo de Trabajadores del contrato.");
        Toasts.Should().BeEmpty();
        _decididas.Should().Be(0);
    }

    [Fact]
    public async Task Rechazar_una_pendiente_pide_dialogo_destructivo_sin_motivo()
    {
        _mediador.Lectura = Lista();
        _mediador.Respuesta = _ => Result.Exito(ResultadoDecisionAsignacionTrabajador.Rechazada);
        var cut = Panel();

        await PulsarEnFilaAsync(FilaDe(cut, Marina), "Rechazar asignación");

        Decisiones.Should().BeEmpty();
        var dialogo = cut.Find("[role=dialog]");
        dialogo.TextContent.Should().Contain("¿Rechazar la asignación de Marina Español Cabrera?").And.Contain("No se puede confirmar después")
            .And.Contain("No se le indica ningún motivo.");
        dialogo.QuerySelectorAll("textarea, input, select").Should().BeEmpty("el rechazo no lleva motivo");

        await PulsarAsync(cut, "Rechazar asignación");

        Decisiones.Should().ContainSingle().Which.Should().Be(
            new DecidirAsignacionTrabajadorCommand(ContratoId, Marina, DecisionAsignacionTrabajador.Rechazar, SuperarCupo: false));
        Toasts.Should().Contain("Has rechazado la asignación de Marina Español Cabrera.");
    }

    [Fact]
    public async Task Una_confirmada_se_rechaza_desde_el_menu_de_su_fila()
    {
        _mediador.Lectura = Lista();
        _mediador.Respuesta = _ => Result.Exito(ResultadoDecisionAsignacionTrabajador.Rechazada);
        var cut = Panel();

        await FilaDe(cut, Sara).QuerySelector("button[aria-haspopup=menu]")!.ClickAsync(new MouseEventArgs());
        var menu = cut.Find("[role=menu]");
        menu.QuerySelectorAll("[role=menuitem]").Select(i => i.TextContent.Trim()).Should().Equal("Rechazar asignación");
        await menu.QuerySelector("[role=menuitem]")!.ClickAsync(new MouseEventArgs());

        cut.Find("[role=dialog]").TextContent.Should().Contain("Dejarás de ver sus documentos por este contrato.")
            .And.Contain("Pasarían de 1 de 20 a 0 de 20");
        await PulsarAsync(cut, "Rechazar asignación");

        Decisiones.Should().ContainSingle().Which.Should().Be(
            new DecidirAsignacionTrabajadorCommand(ContratoId, Sara, DecisionAsignacionTrabajador.Rechazar, SuperarCupo: false));
    }

    /// <summary>
    /// Una asignación de otro Tenant, de otro contrato o fuera de la cartera de la Gestora CAE: el Command responde lo mismo y la
    /// pantalla enseña un único mensaje, sin decir cuál de las tres es ni pintar éxito.
    /// </summary>
    [Fact]
    public async Task Otro_Tenant_o_fuera_de_cartera_da_el_mismo_mensaje_sin_oraculo_y_sin_toast()
    {
        _mediador.Lectura = Lista();
        _mediador.Respuesta = _ => Result.Fallo<ResultadoDecisionAsignacionTrabajador>(DecisionAsignacionTrabajadorErrores.NoEncontrada);
        var cut = Panel();

        await PulsarEnFilaAsync(FilaDe(cut, Raul), "Confirmar asignación");

        cut.Markup.Should().Contain("No encontramos esta asignación entre las de tus contratos de acceso.").And.Contain("Actualiza la lista.");
        Toasts.Should().BeEmpty();
        _decididas.Should().Be(0);
        _mediador.Enviadas.OfType<ObtenerAsignacionesContratoAccesoQuery>().Should().HaveCount(2, "tras el error se relee la lista");
    }

    [Fact]
    public async Task En_nombre_de_otro_o_sin_capacidad_la_pantalla_pasa_a_solo_lectura_con_el_motivo()
    {
        _mediador.Lectura = Lista();
        _mediador.Respuesta = _ => Result.Fallo<ResultadoDecisionAsignacionTrabajador>(DecisionAsignacionTrabajadorErrores.SinActuarEnNombreDeOtro);
        var cut = Panel();

        await PulsarEnFilaAsync(FilaDe(cut, Raul), "Confirmar asignación");

        cut.Find("[data-pieza=asignaciones-solo-lectura]").TextContent.Should()
            .Contain("no en nombre de otra ni desde un acceso de soporte").And.Contain("Puedes ver las asignaciones, pero no decidirlas.");
        FilaDe(cut, Raul).QuerySelectorAll("button").Should().OnlyContain(b => b.HasAttribute("disabled"), "se deshabilitan, no desaparecen");
        cut.FindAll("input[type=checkbox]").Should().BeEmpty();
        FilaDe(cut, Sara).QuerySelector("button[aria-haspopup=menu]").Should().BeNull();
    }

    // ------------------------------------------------------------ Confirmar en bloque

    [Fact]
    public async Task En_bloque_si_caben_todas_confirma_sin_dialogo_una_por_una_y_nunca_supera_el_maximo()
    {
        _mediador.Lectura = Lista();
        var cut = Panel();
        Marcar(cut, Marina);
        Marcar(cut, Daniel);

        cut.Find("[data-pieza=asignaciones-lote]").TextContent.Should().Contain("2 asignaciones seleccionadas")
            .And.Contain("Solo se pueden seleccionar las que están por decidir.");
        await PulsarAsync(cut, "Confirmar 2 asignaciones");

        cut.FindAll("[role=dialog]").Should().BeEmpty();
        Decisiones.Select(d => (d.AsignacionId, d.Decision, d.SuperarCupo)).Should().Equal(
            (Marina, DecisionAsignacionTrabajador.Confirmar, false), (Daniel, DecisionAsignacionTrabajador.Confirmar, false));
        Toasts.Should().Contain("Has confirmado 2 asignaciones.");
        cut.FindAll("[data-pieza=asignaciones-lote]").Should().BeEmpty("la selección se suelta tras decidir");
    }

    [Fact]
    public async Task En_bloque_si_no_caben_todas_el_dialogo_dice_cuales_y_solo_envia_las_que_caben()
    {
        _mediador.Lectura = Lista();
        var cut = Panel(cupo: 2);
        Marcar(cut, Raul);
        Marcar(cut, Marina);
        Marcar(cut, Daniel);

        await PulsarAsync(cut, "Confirmar 3 asignaciones");

        Decisiones.Should().BeEmpty();
        var dialogo = cut.Find("[role=dialog]");
        dialogo.TextContent.Should().Contain("¿Confirmar solo la asignación que cabe?").And.Contain("Solo cabe 1 de las 3 seleccionadas.")
            .And.Contain("Hay 1 de 2 asignaciones confirmadas.");
        dialogo.QuerySelectorAll("[data-pieza=bloque-asignaciones] li").Select(l => l.GetAttribute("data-entra")).Should().Equal("si", "no", "no");

        await PulsarAsync(cut, "Confirmar 1 asignación");

        Decisiones.Should().ContainSingle().Which.Should().Be(
            new DecidirAsignacionTrabajadorCommand(ContratoId, Raul, DecisionAsignacionTrabajador.Confirmar, SuperarCupo: false));
    }

    [Fact]
    public async Task En_bloque_cada_decision_es_independiente_y_el_aviso_dice_cual_no_se_confirmo()
    {
        _mediador.Lectura = Lista();
        _mediador.Respuesta = d => d.AsignacionId == Daniel
            ? Result.Fallo<ResultadoDecisionAsignacionTrabajador>(DecisionAsignacionTrabajadorErrores.Retirada)
            : Result.Exito(ResultadoDecisionAsignacionTrabajador.Confirmada);
        var cut = Panel();
        Marcar(cut, Marina);
        Marcar(cut, Daniel);

        await PulsarAsync(cut, "Confirmar 2 asignaciones");

        Decisiones.Should().HaveCount(2);
        Toasts.Should().Contain("Has confirmado 1 de 2 asignaciones.").And.Contain("La de Daniel Ortín Sanz ya la había retirado la Empresa contratista.");
        _decididas.Should().Be(1);
    }

    [Fact]
    public async Task En_bloque_una_negativa_de_autoridad_corta_el_bloque_y_deja_solo_lectura()
    {
        _mediador.Lectura = Lista();
        _mediador.Respuesta = _ => Result.Fallo<ResultadoDecisionAsignacionTrabajador>(AutorizacionInboundErrores.SinCapacidad);
        var cut = Panel();
        Marcar(cut, Marina);
        Marcar(cut, Daniel);

        await PulsarAsync(cut, "Confirmar 2 asignaciones");

        Decisiones.Should().ContainSingle("las siguientes tendrían la misma respuesta");
        cut.Find("[data-pieza=asignaciones-solo-lectura]").Should().NotBeNull();
        Toasts.Should().BeEmpty();
    }

    /// <summary>
    /// La lista decía que cabían todas, pero la función responde que la segunda ya no cabe: queda pendiente, el bloque no la
    /// reenvía con SuperarCupo ni abre el diálogo de superar el máximo, y el aviso lo dice.
    /// </summary>
    [Fact]
    public async Task En_bloque_si_la_funcion_dice_que_una_no_cabe_queda_pendiente_sin_superar_el_maximo()
    {
        _mediador.Lectura = Lista();
        _mediador.Respuesta = d => d.AsignacionId == Daniel
            ? Result.Fallo<ResultadoDecisionAsignacionTrabajador>(DecisionAsignacionTrabajadorErrores.SuperaCupo)
            : Result.Exito(ResultadoDecisionAsignacionTrabajador.Confirmada);
        var cut = Panel();
        Marcar(cut, Marina);
        Marcar(cut, Daniel);

        await PulsarAsync(cut, "Confirmar 2 asignaciones");

        Decisiones.Should().HaveCount(2).And.OnlyContain(d => !d.SuperarCupo);
        cut.FindAll("[role=dialog]").Should().BeEmpty();
        Toasts.Should().Contain("Has confirmado 1 de 2 asignaciones.").And.Contain("La de Daniel Ortín Sanz queda pendiente: no cabe en el máximo del contrato.");
    }

    [Fact]
    public async Task En_bloque_con_el_maximo_lleno_no_cabe_ninguna_y_solo_se_puede_cancelar()
    {
        _mediador.Lectura = Lista();
        var cut = Panel(cupo: 1);
        Marcar(cut, Marina);
        Marcar(cut, Daniel);

        await PulsarAsync(cut, "Confirmar 2 asignaciones");

        var dialogo = cut.Find("[role=dialog]");
        dialogo.TextContent.Should().Contain("No cabe ninguna de las 2 asignaciones seleccionadas").And.NotContain("caben 0");
        dialogo.QuerySelectorAll("button").Select(b => b.TextContent.Trim()).Should().NotContain(t => t.StartsWith("Confirmar", StringComparison.Ordinal));
        Decisiones.Should().BeEmpty();
    }

    /// <summary>Una excepción a mitad de bloque no oculta lo ya confirmado: se sigue, se relee y el aviso dice qué cambió.</summary>
    [Fact]
    public async Task En_bloque_una_excepcion_en_una_no_dice_que_no_cambio_nada()
    {
        _mediador.Lectura = Lista();
        _mediador.Respuesta = d => d.AsignacionId == Daniel
            ? throw new InvalidOperationException("se cortó la conexión")
            : Result.Exito(ResultadoDecisionAsignacionTrabajador.Confirmada);
        var cut = Panel();
        Marcar(cut, Marina);
        Marcar(cut, Daniel);

        await PulsarAsync(cut, "Confirmar 2 asignaciones");

        Toasts.Should().Contain("Has confirmado 1 de 2 asignaciones.").And.Contain("La de Daniel Ortín Sanz no se ha podido confirmar.");
        cut.Markup.Should().NotContain("No se ha cambiado nada.");
        _decididas.Should().Be(1);
        _mediador.Enviadas.OfType<ObtenerAsignacionesContratoAccesoQuery>().Should().HaveCount(2);
    }

    [Fact]
    public async Task Con_una_decision_en_vuelo_un_segundo_clic_no_envia_otra()
    {
        _mediador.Lectura = Lista();
        _mediador.Puerta = new TaskCompletionSource();
        var cut = Panel();

        var primero = PulsarEnFilaAsync(FilaDe(cut, Raul), "Confirmar asignación");
        cut.WaitForAssertion(() => Decisiones.Should().ContainSingle(), TimeSpan.FromSeconds(5));
        await PulsarEnFilaAsync(FilaDe(cut, Marina), "Confirmar asignación");
        _mediador.Puerta.SetResult();
        await primero;

        Decisiones.Should().ContainSingle().Which.AsignacionId.Should().Be(Raul);
    }

    [Fact]
    public async Task Al_filtrar_la_seleccion_se_queda_con_lo_que_se_ve()
    {
        _mediador.Lectura = Lista();
        var cut = Panel();
        Marcar(cut, Marina);

        await cut.Find("button[data-estado=Confirmada]").ClickAsync(new MouseEventArgs());

        cut.FindAll("[data-pieza=asignaciones-lote]").Should().BeEmpty("la barra no confirma filas que no se ven");
    }

    // ------------------------------------------------------------ La ficha del contrato

    /// <summary>
    /// La pestaña «Trabajadores» de la ficha monta el panel con el máximo del contrato, y ninguna pantalla del Gestor CAE en
    /// ContratosAcceso ofrece «Asignar Trabajadores»: asigna solo el Administrador de la Empresa contratista (n.º 11).
    /// </summary>
    [Fact]
    public void La_ficha_monta_el_panel_en_Trabajadores_y_el_Gestor_CAE_no_ve_Asignar_Trabajadores()
    {
        var raiz = new DirectoryInfo(AppContext.BaseDirectory);
        while (raiz is not null && !File.Exists(Path.Combine(raiz.FullName, "CaeManager.slnx")))
            raiz = raiz.Parent;
        raiz.Should().NotBeNull();
        var carpeta = Path.Combine(raiz!.FullName, "src", "CaeManager.Web", "Features", "Inbound", "ContratosAcceso");

        var ficha = File.ReadAllText(Path.Combine(carpeta, "Pages", "ContratoAccesoDetalle.razor"));
        var trabajadores = ficha[ficha.IndexOf("_pestanaActiva == PestanaTrabajadores", StringComparison.Ordinal)..];
        trabajadores.Should().Contain("<PanelAsignacionesContrato ContratoId=\"@contrato.Id\"").And.Contain("Cupo=\"@contrato.CupoTrabajadores\"");

        var fuentes = Directory.EnumerateFiles(carpeta, "*.*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".razor", StringComparison.Ordinal) || f.EndsWith(".resx", StringComparison.Ordinal));
        fuentes.Should().NotBeEmpty();
        fuentes.Where(f => File.ReadAllText(f).Contains("Asignar Trabajadores", StringComparison.OrdinalIgnoreCase)).Should().BeEmpty();
    }

    private sealed class MediadorDePrueba : IMediator
    {
        public IReadOnlyList<AsignacionContratoAccesoDto>? Lectura { get; set; }

        public Func<DecidirAsignacionTrabajadorCommand, Result<ResultadoDecisionAsignacionTrabajador>> Respuesta { get; set; } =
            d => Result.Exito(d.Decision == DecisionAsignacionTrabajador.Confirmar
                ? ResultadoDecisionAsignacionTrabajador.Confirmada
                : ResultadoDecisionAsignacionTrabajador.Rechazada);

        /// <summary>Tras una decisión con éxito: la lectura que verá la relectura siguiente.</summary>
        public Action<DecidirAsignacionTrabajadorCommand>? TrasDecidir { get; set; }

        /// <summary>Retiene cada decisión hasta que el test la suelta: deja una operación en vuelo.</summary>
        public TaskCompletionSource? Puerta { get; set; }

        public ListaSegura<object> Enviadas { get; } = [];

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Enviadas.Add(request);
            await Task.Yield();
            if (request is DecidirAsignacionTrabajadorCommand && Puerta is { } puerta)
                await puerta.Task;
            object? respuesta = request switch
            {
                ObtenerAsignacionesContratoAccesoQuery => Lectura,
                DecidirAsignacionTrabajadorCommand d => Decidir(d),
                _ => throw new NotSupportedException($"Petición no prevista en este test: {request.GetType().Name}."),
            };
            return (TResponse)respuesta!;
        }

        private Result<ResultadoDecisionAsignacionTrabajador> Decidir(DecidirAsignacionTrabajadorCommand d)
        {
            var resultado = Respuesta(d);
            if (resultado.EsExitoso)
                TrasDecidir?.Invoke(d);
            return resultado;
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            Task.CompletedTask;

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => Task.FromResult<object?>(null);

        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => Task.CompletedTask;

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
