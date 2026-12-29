using System.Globalization;
using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.EditarNoAplicaRequisito;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.MarcarNoAplicaRequisito;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerAsignacionesContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerRequisitosNoAplicaContrato;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerRespaldosNoAplicaContrato;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Inbound.Configuracion.Components;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>
/// La pestaña «Requerimientos» del contrato de acceso con «No aplica» dentro de la fila del requisito (tarjetas 3 y 11; DL
/// 2026-11-13), sobre el backend real: la lectura (B-11), los respaldos elegibles (D-23, DL 2026-12-10) y Marcar y Editar
/// (B-16). El mediador es falso y responde lo que el servidor respondería; los datos son ficticios.
/// </summary>
public class PanelRequerimientosContratoTests : BunitContext
{
    private static readonly Guid ContratoId = Guid.Parse("00000000-0000-0000-0000-0000000000c1");
    private static readonly DateOnly Hoy = new(2026, 11, 17);

    private readonly MediatorFalso _mediador = new();
    private readonly RelojDelPanel _reloj = new();
    private readonly RespaldoNoAplicaDto _acta = new(Guid.NewGuid(), "Acta de autorización", new DateOnly(2026, 11, 10), null, 1);

    public PanelRequerimientosContratoTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddScoped<ToastService>();
        Services.AddScoped<IMediator>(_ => _mediador);
        Services.AddSingleton<TimeProvider>(_reloj);
        _mediador.Respaldos = [_acta];
    }

    private static RequisitoNoAplicaContratoDto Requisito(
        string nombre, bool admite = true, EntidadRequisito entidad = EntidadRequisito.Empresa, params NoAplicaVigenteDto[] noAplica) =>
        new(Guid.NewGuid(), Guid.NewGuid(), TipoPlantillaRequisitos.DeCentro, Guid.NewGuid(), nombre, entidad, TiposContratacion.Todos,
            admite ? OrigenRequisito.Convenio : OrigenRequisito.LegalN1, admite ? NivelExigencia.N2 : NivelExigencia.N1,
            BloqueaAcceso: true, admite, noAplica);

    private static NoAplicaVigenteDto NoAplica(Guid respaldo, Guid? sujeto = null, DateOnly? hasta = null) =>
        new(Guid.NewGuid(), Guid.NewGuid(), sujeto, "Cubierta por la póliza del grupo", "Ricardo Ainsa Bel", "Director de operaciones",
            respaldo, new DateOnly(2026, 11, 1), hasta, "Acta de autorización");

    private void Contrato(bool cerrado = false, params RequisitoNoAplicaContratoDto[] requisitos) =>
        _mediador.Lectura = new RequisitosNoAplicaContratoDto(ContratoId, cerrado, Hoy, requisitos);

    private IRenderedComponent<PanelRequerimientosContrato> Panel(string rol = Roles.GestorCae, bool soloLectura = false, DateOnly? fin = null)
    {
        this.ConRolDeEscritura(rol);
        return Render<PanelRequerimientosContrato>(p => p
            .Add(c => c.ContratoId, ContratoId).Add(c => c.FechaFin, fin)
            .Add(c => c.SoloLectura, soloLectura).Add(c => c.Empresa, "Montajes Moncayo S.L."));
    }

    private static AngleSharp.Dom.IElement Boton<T>(IRenderedComponent<T> cut, string accion) where T : Microsoft.AspNetCore.Components.IComponent =>
        cut.Find($"[data-accion={accion}]");

    /// <summary>
    /// CampoTexto retrasa ValorChanged 300 ms mientras se escribe y lo entrega al perder el foco. El blur cancela ese
    /// <c>Task.Delay</c>, y su continuación vuelve al Dispatcher con un salto de hilo real (ver CampoTexto.ManejarBlurAsync):
    /// mientras no corre, el Dispatcher está ocupado y un <c>Input()</c>, <c>Change()</c> o <c>Click()</c> síncrono de bUnit
    /// solo encola el evento y vuelve sin procesarlo, así que la aserción siguiente lee el estado de antes. Con el pool cargado
    /// (CI, preflight) esa ventana se abre de verdad. Por eso aquí se espera a que termine el propio tecleo, cuya tarea acaba
    /// cuando ha corrido esa continuación: al volver, el Dispatcher queda libre y lo escrito ya está en el formulario.
    /// </summary>
    private static async Task EscribirAsync(IRenderedComponent<PanelRequerimientosContrato> cut, string placeholder, string texto)
    {
        // El tecleo no se espera antes del blur: su tarea solo acaba cuando vence o se cancela el debounce.
        var tecleo = cut.Find($"input[placeholder='{placeholder}']").InputAsync(new ChangeEventArgs { Value = texto });
        await cut.Find($"input[placeholder='{placeholder}']").BlurAsync(new FocusEventArgs());
        await tecleo;
    }

    private static async Task RellenarAsync(IRenderedComponent<PanelRequerimientosContrato> cut, Guid respaldo)
    {
        await cut.Find("textarea").InputAsync(new ChangeEventArgs { Value = "  La póliza del grupo ya cubre este Centro " });
        var catalan = CultureInfo.CurrentUICulture.Name == "ca-ES";
        await EscribirAsync(cut, catalan ? "Nom i cognoms" : "Nombre y apellidos", "Ana Ruiz");
        await EscribirAsync(cut, catalan ? "Càrrec de qui autoritza" : "Cargo de quien autoriza", "Directora de PRL");
        await cut.Find("[data-pieza=respaldo] select").ChangeAsync(new ChangeEventArgs { Value = respaldo.ToString() });
    }

    // ── Lectura ──────────────────────────────────────────────────────────────────────

    [Fact]
    public void Pinta_las_filas_del_servidor_con_su_No_aplica_vigente_y_el_N1_sale_sin_la_opcion()
    {
        var n1 = Requisito("Certificado de estar al corriente con la TGSS", admite: false);
        var conNoAplica = Requisito("Póliza de responsabilidad civil", noAplica: NoAplica(_acta.DocumentoId, hasta: new DateOnly(2026, 12, 31)));
        var libre = Requisito("Formación en trabajos en altura", entidad: EntidadRequisito.Trabajador);
        Contrato(requisitos: [n1, conNoAplica, libre]);

        var cut = Panel();

        var filas = cut.FindAll("tbody tr");
        filas.Should().HaveCount(3);
        filas[0].TextContent.Should().Contain("Se exige");
        var marcarN1 = filas[0].QuerySelector("button")!;
        marcarN1.HasAttribute("disabled").Should().BeTrue("AdmiteNoAplica falso (N1) es la única regla, y la da el servidor");
        marcarN1.GetAttribute("title").Should().Be("Requisito legal: siempre se exige");
        marcarN1.Click();
        cut.FindAll("[data-pieza=fila-no-aplica]").Should().BeEmpty();

        filas[1].TextContent.Should().Contain("No exigido en este contrato")
            .And.Contain("Se aplica a: todo el contrato de acceso · hasta el 31/12/2026 · Autorizado por Ricardo Ainsa Bel, Director de operaciones · Respaldo: Acta de autorización");
        filas[1].QuerySelectorAll("button").Select(b => b.TextContent.Trim()).Should().Equal("Editar excepción");
        filas[2].TextContent.Should().Contain("Formación en trabajos en altura").And.Contain("Trabajador").And.Contain("Centro");
        filas[2].QuerySelector("button")!.TextContent.Trim().Should().Be("Dejar de exigir requisito");
        _mediador.Enviados.OfType<ObtenerRequisitosNoAplicaContratoQuery>().Single().ContratoAccesoId.Should().Be(ContratoId);
    }

    [Fact]
    public void Un_No_aplica_de_un_solo_Trabajador_no_cambia_el_estado_y_deja_marcar_el_de_todo_el_contrato()
    {
        Contrato(requisitos: Requisito("Aptitud médica", entidad: EntidadRequisito.Trabajador,
            noAplica: NoAplica(_acta.DocumentoId, sujeto: Guid.NewGuid())));

        var cut = Panel();

        var fila = cut.Find("tbody tr");
        fila.TextContent.Should().Contain("Se exige").And.Contain("Se aplica a: un Trabajador concreto · permanente");
        fila.QuerySelectorAll("button").Select(b => b.TextContent.Trim()).Should().Equal("Dejar de exigir requisito", "Editar excepción");
        Boton(cut, "editar").GetAttribute("aria-label").Should().Be("Editar excepción de un Trabajador concreto · Aptitud médica · Centro");
    }

    [Fact]
    public void Con_varias_excepciones_en_la_fila_cada_Editar_dice_a_cual_se_refiere()
    {
        var primera = NoAplica(_acta.DocumentoId, sujeto: Guid.NewGuid());
        var segunda = NoAplica(_acta.DocumentoId, sujeto: Guid.NewGuid()) with
        {
            VigenteDesde = new DateOnly(2026, 11, 12),
            Motivo = "Trabaja solo en la oficina del Centro y no entra en la planta de producción",
        };
        // Mismo alcance, mismo inicio y mismo motivo que la primera: solo el número las separa.
        var gemela = NoAplica(_acta.DocumentoId, sujeto: Guid.NewGuid());
        Contrato(requisitos: Requisito("Aptitud médica", entidad: EntidadRequisito.Trabajador, noAplica: [primera, segunda, gemela]));

        var etiquetas = Panel().FindAll("[data-accion=editar]").Select(b => b.GetAttribute("aria-label")).ToList();

        etiquetas.Should().Equal(
            "Editar excepción de un Trabajador concreto, desde el 01/11/2026: Cubierta por la póliza del grupo (1) · Aptitud médica · Centro",
            "Editar excepción de un Trabajador concreto, desde el 12/11/2026: Trabaja solo en la oficina del Centro y… · Aptitud médica · Centro",
            "Editar excepción de un Trabajador concreto, desde el 01/11/2026: Cubierta por la póliza del grupo (2) · Aptitud médica · Centro");
    }

    [Theory]
    [InlineData(TipoPlantillaRequisitos.PorActividad, "Actividad")]
    [InlineData(TipoPlantillaRequisitos.PorRiesgo, "Riesgo")]
    public async Task Dos_filas_del_mismo_tipo_se_distinguen_por_su_nombre_y_se_marca_la_elegida(TipoPlantillaRequisitos capa, string texto)
    {
        var soldadura = Requisito("Formación específica", entidad: EntidadRequisito.Empresa) with
        {
            Capa = capa,
            CapaNombre = "Soldadura",
            NivelHoy = NivelHoy,
        };
        var montaje = soldadura with { RequisitoId = Guid.NewGuid(), PlantillaId = Guid.NewGuid(), CapaNombre = "Montaje" };
        Contrato(requisitos: [soldadura, montaje]);
        var cut = Panel();

        // Solo con lo que se ve y con el nombre accesible, sin atributos internos.
        cut.FindAll("tbody tr").Select(f => f.QuerySelectorAll("td")[2].TextContent.Trim())
            .Should().Equal($"{texto} · Soldadura", $"{texto} · Montaje");
        await cut.Find($"button[aria-label='Dejar de exigir requisito · Formación específica · {texto} · Montaje']").ClickAsync(new MouseEventArgs());
        cut.Find("[role=group][aria-label^='Excepción para']").GetAttribute("aria-label")
            .Should().Be($"Excepción para «Formación específica» · {texto} · Montaje");
        cut.Find("[role=group][aria-label^='Excepción para']").TextContent.Should().Contain($"solo afecta a la plantilla N2 ({texto} · Montaje)");
        await RellenarAsync(cut, _acta.DocumentoId);
        await Boton(cut, "registrar").ClickAsync(new MouseEventArgs());

        _mediador.Enviados.OfType<MarcarNoAplicaRequisitoCommand>().Should().ContainSingle()
            .Which.RequisitoId.Should().Be(montaje.RequisitoId);
        Services.GetRequiredService<ToastService>().Mensajes.Should().ContainSingle()
            .Which.Mensaje.Should().Contain($"en la plantilla N2 ({texto} · Montaje)");
    }

    [Fact]
    public void Sin_requisitos_o_sin_lectura_enseña_el_estado_vacio_y_ninguna_fila()
    {
        Contrato();
        Panel().Markup.Should().Contain("Este contrato no tiene requerimientos");

        _mediador.Lectura = null;
        Render<PanelRequerimientosContrato>(p => p.Add(c => c.ContratoId, ContratoId)).FindAll("table").Should().BeEmpty();
    }

    [Theory]
    [InlineData(15, 31)]
    [InlineData(31, 15)]
    [InlineData(15, null)]
    [InlineData(null, 15)]
    public async Task Solo_un_cambio_del_fin_relee_el_mismo_contrato_y_conserva_el_borrador(int? diaAnterior, int? diaNuevo)
    {
        static DateOnly? Fin(int? dia) => dia is { } d ? new DateOnly(2026, 12, d) : null;
        var requisito = Requisito("Póliza de responsabilidad civil");
        Contrato(requisitos: requisito);
        var cut = Panel(fin: Fin(diaAnterior));
        Boton(cut, "marcar").Click();
        await RellenarAsync(cut, _acta.DocumentoId);

        cut.Render(p => p.Add(c => c.FechaFin, Fin(diaAnterior)));
        _mediador.Enviados.OfType<ObtenerRequisitosNoAplicaContratoQuery>().Should().ContainSingle();

        Contrato(requisitos: requisito with { TipoDocumentoNombre = "Póliza actualizada" });
        cut.Render(p => p.Add(c => c.FechaFin, Fin(diaNuevo)));
        cut.Find("table").TextContent.Should().Contain("Póliza actualizada");
        _mediador.Enviados.OfType<ObtenerRequisitosNoAplicaContratoQuery>().Should().HaveCount(2);
        await Boton(cut, "registrar").ClickAsync(new MouseEventArgs());
        _mediador.Enviados.OfType<MarcarNoAplicaRequisitoCommand>().Should().ContainSingle().Which.Motivo
            .Should().Be("La póliza del grupo ya cubre este Centro");
    }

    [Fact]
    public async Task La_respuesta_lenta_de_A_no_sustituye_los_respaldos_de_B_que_responde_de_inmediato()
    {
        Contrato(requisitos: Requisito("Requisito de A"));
        var respaldosA = _mediador.RetenerSiguiente<IReadOnlyList<RespaldoNoAplicaDto>?>();
        var cut = Panel();
        var otro = Guid.NewGuid();
        _mediador.Lectura = new(otro, false, Hoy, [Requisito("Requisito de B")]);
        cut.Render(p => p.Add(c => c.ContratoId, otro));
        var renders = cut.RenderCount;

        respaldosA.SetResult(null);

        // Esperar al render de la respuesta retenida evita comprobar B antes de que A haya vuelto.
        await cut.WaitForAssertionAsync(() =>
        {
            cut.RenderCount.Should().BeGreaterThan(renders);
            cut.Find("table").TextContent.Should().Contain("Requisito de B").And.NotContain("Requisito de A");
            cut.FindAll("[data-accion=marcar]").Should().ContainSingle();
        });
        await Boton(cut, "marcar").ClickAsync(new MouseEventArgs());
        cut.Find("[data-pieza=respaldo] select").TextContent.Should().Contain(_acta.TipoDocumentoNombre);
    }

    [Fact]
    public async Task Cambiar_de_contrato_entre_consultas_descarta_A_sin_pedir_respaldos_de_B_ni_quitar_su_esqueleto()
    {
        var requisitosA = _mediador.RetenerSiguiente<RequisitosNoAplicaContratoDto?>();
        var cut = Panel();
        var otro = Guid.NewGuid();
        var requisitosB = _mediador.RetenerSiguiente<RequisitosNoAplicaContratoDto?>();
        cut.Render(p => p.Add(c => c.ContratoId, otro));
        var renders = cut.RenderCount;

        requisitosA.SetResult(new(ContratoId, false, Hoy, [Requisito("Requisito de A")]));
        await cut.WaitForStateAsync(() => cut.RenderCount > renders);
        cut.Markup.Should().Contain("esqueleto-lista").And.NotContain("Requisito de A");

        requisitosB.SetResult(new(otro, false, Hoy, [Requisito("Requisito de B")]));
        await cut.WaitForAssertionAsync(() => cut.Find("table").TextContent.Should().Contain("Requisito de B"));
        _mediador.Enviados.OfType<ObtenerRespaldosNoAplicaContratoQuery>().Should().ContainSingle()
            .Which.ContratoAccesoId.Should().Be(otro);
    }

    [Fact]
    public async Task El_error_tardio_de_A_no_tapa_B()
    {
        var requisitosA = _mediador.RetenerSiguiente<RequisitosNoAplicaContratoDto?>();
        var cut = Panel();
        var otro = Guid.NewGuid();
        _mediador.Lectura = new(otro, false, Hoy, [Requisito("Requisito de B")]);
        cut.Render(p => p.Add(c => c.ContratoId, otro));
        var renders = cut.RenderCount;

        requisitosA.SetException(new InvalidOperationException("fallo de A"));

        await cut.WaitForAssertionAsync(() =>
        {
            cut.RenderCount.Should().BeGreaterThan(renders);
            cut.Find("table").TextContent.Should().Contain("Requisito de B");
            cut.Markup.Should().NotContain("Reintentar");
        });
    }

    [Fact]
    public async Task Dos_cambios_de_fin_se_leen_en_serie_sin_publicar_el_intermedio_ni_perder_el_borrador()
    {
        var requisito = Requisito("Póliza inicial");
        Contrato(requisitos: requisito);
        var cut = Panel();
        Boton(cut, "marcar").Click();
        await RellenarAsync(cut, _acta.DocumentoId);

        Contrato(requisitos: requisito with { TipoDocumentoNombre = "Póliza intermedia" });
        var primera = _mediador.RetenerSiguiente<IReadOnlyList<RespaldoNoAplicaDto>?>();
        cut.Render(p => p.Add(c => c.FechaFin, Hoy.AddDays(1)));
        var segunda = _mediador.RetenerSiguiente<RequisitosNoAplicaContratoDto?>();
        cut.Render(p => p.Add(c => c.FechaFin, Hoy.AddDays(2)));
        _mediador.Enviados.OfType<ObtenerRequisitosNoAplicaContratoQuery>().Should().HaveCount(2);
        cut.Find("table").TextContent.Should().NotContain("Póliza intermedia", "todavía faltan sus respaldos");
        var renders = cut.RenderCount;

        primera.SetResult([_acta]);
        await cut.WaitForStateAsync(() => cut.RenderCount > renders);
        cut.Find("table").TextContent.Should().Contain("Póliza inicial").And.NotContain("Póliza intermedia");

        segunda.SetResult(new(ContratoId, false, Hoy, [requisito with { TipoDocumentoNombre = "Póliza final" }]));
        await cut.WaitForAssertionAsync(() => cut.Find("table").TextContent.Should().Contain("Póliza final"));
        _mediador.Enviados.OfType<ObtenerRequisitosNoAplicaContratoQuery>().Should().HaveCount(3);
        await Boton(cut, "registrar").ClickAsync(new MouseEventArgs());
        _mediador.Enviados.OfType<MarcarNoAplicaRequisitoCommand>().Should().ContainSingle().Which.Motivo
            .Should().Be("La póliza del grupo ya cubre este Centro");
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task Salir_durante_el_guardado_o_su_relectura_no_relee_B_ni_anuncia_el_guardado_de_A(
        bool duranteElComando, bool duplicado)
    {
        Contrato(requisitos: Requisito("Requisito de A"));
        var cut = Panel();
        Boton(cut, "marcar").Click();
        await RellenarAsync(cut, _acta.DocumentoId);
        var comando = duranteElComando ? _mediador.RetenerSiguiente<Result<Guid>>() : null;
        var relectura = duranteElComando ? null : _mediador.RetenerSiguiente<RequisitosNoAplicaContratoDto?>();
        var guardado = Boton(cut, "registrar").ClickAsync(new MouseEventArgs());
        await cut.WaitForAssertionAsync(() => _mediador.Enviados.OfType<MarcarNoAplicaRequisitoCommand>()
            .Should().ContainSingle().Which.ContratoAccesoId.Should().Be(ContratoId));
        guardado.IsCompleted.Should().BeFalse();
        var otro = Guid.NewGuid();
        _mediador.Lectura = new(otro, false, Hoy, [Requisito("Requisito de B")]);
        cut.Render(p => p.Add(c => c.ContratoId, otro));

        comando?.SetResult(duplicado ? Result.Fallo<Guid>(NoAplicaRequisitoErrores.Duplicado) : Result.Exito(Guid.NewGuid()));
        relectura?.SetResult(null);
        await guardado;

        await cut.WaitForAssertionAsync(() => cut.Find("table").TextContent.Should().Contain("Requisito de B"));
        _mediador.Enviados.OfType<ObtenerRequisitosNoAplicaContratoQuery>().Should().ContainSingle(q => q.ContratoAccesoId == otro);
        Services.GetRequiredService<ToastService>().Mensajes.Should().BeEmpty();
    }

    // ── Marcar ───────────────────────────────────────────────────────────────────────

    private static AsignacionContratoAccesoDto Asignacion(string nombre, EstadoAsignacionTrabajadorContrato estado) =>
        new(Guid.NewGuid(), Guid.NewGuid(), nombre, "Ruiz", null, estado, Guid.NewGuid(), DateTime.UtcNow, null);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task El_selector_espera_la_relectura_del_fin_y_solo_pide_asignaciones_si_sigue_abierto_el_mismo_formulario(bool reabrir)
    {
        Contrato(requisitos: Requisito("Aptitud médica", entidad: EntidadRequisito.Trabajador));
        _mediador.Asignaciones = [Asignacion("Ana", EstadoAsignacionTrabajadorContrato.Confirmada)];
        var cut = Panel();
        Boton(cut, "marcar").Click();
        var respaldos = _mediador.RetenerSiguiente<IReadOnlyList<RespaldoNoAplicaDto>?>();
        cut.Render(p => p.Add(c => c.FechaFin, Hoy.AddDays(1)));
        _mediador.Enviados.OfType<ObtenerRespaldosNoAplicaContratoQuery>().Should().HaveCount(2);

        var apertura = Boton(cut, "individual").ClickAsync(new MouseEventArgs());
        await cut.WaitForAssertionAsync(() => Boton(cut, "individual").GetAttribute("aria-pressed").Should().Be("true"));
        _mediador.Enviados.OfType<ObtenerAsignacionesContratoAccesoQuery>().Should().BeEmpty();
        if (reabrir) Boton(cut, "marcar").Click();

        respaldos.SetResult([_acta]);
        await apertura;
        var consultas = _mediador.Enviados.OfType<ObtenerAsignacionesContratoAccesoQuery>();
        if (reabrir)
        {
            consultas.Should().BeEmpty();
            Boton(cut, "todo-contrato").GetAttribute("aria-pressed").Should().Be("true");
            return;
        }

        consultas.Should().ContainSingle().Which.ContratoAccesoId.Should().Be(ContratoId);
        cut.Find("[data-pieza=trabajador] select").TextContent.Should().Contain("Ana Ruiz");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Al_desmontar_el_panel_no_se_consultan_mas_respaldos_ni_asignaciones(bool duranteLosRespaldos)
    {
        Contrato(requisitos: Requisito("Aptitud médica", entidad: EntidadRequisito.Trabajador));
        var cut = Panel();
        Boton(cut, "marcar").Click();
        var requisitos = duranteLosRespaldos ? null : _mediador.RetenerSiguiente<RequisitosNoAplicaContratoDto?>();
        var respaldos = duranteLosRespaldos ? _mediador.RetenerSiguiente<IReadOnlyList<RespaldoNoAplicaDto>?>() : null;
        cut.Render(p => p.Add(c => c.FechaFin, Hoy.AddDays(1)));
        _mediador.Enviados.OfType<ObtenerRequisitosNoAplicaContratoQuery>().Should().HaveCount(2);
        _mediador.Enviados.OfType<ObtenerRespaldosNoAplicaContratoQuery>().Should().HaveCount(duranteLosRespaldos ? 2 : 1);

        var apertura = Boton(cut, "individual").ClickAsync(new MouseEventArgs());
        await cut.WaitForAssertionAsync(() => Boton(cut, "individual").GetAttribute("aria-pressed").Should().Be("true"));
        apertura.IsCompleted.Should().BeFalse();
        await CierreDePagina.CerrarPaginaAsync(cut, this);
        requisitos?.SetResult(_mediador.Lectura);
        respaldos?.SetResult([_acta]);
        await apertura;

        _mediador.Enviados.OfType<ObtenerRespaldosNoAplicaContratoQuery>().Should().HaveCount(duranteLosRespaldos ? 2 : 1);
        _mediador.Enviados.OfType<ObtenerAsignacionesContratoAccesoQuery>().Should().BeEmpty();
        Renderer.UnhandledException.IsCompleted.Should().BeFalse();
    }

    [Fact]
    public async Task Cambiar_de_contrato_espera_la_lectura_de_asignaciones_y_descarta_el_selector_anterior()
    {
        Contrato(requisitos: Requisito("Aptitud médica", entidad: EntidadRequisito.Trabajador));
        var cut = Panel();
        Boton(cut, "marcar").Click();
        var asignaciones = _mediador.RetenerSiguiente<IReadOnlyList<AsignacionContratoAccesoDto>?>();
        var apertura = Boton(cut, "individual").ClickAsync(new MouseEventArgs());
        await cut.WaitForAssertionAsync(() => _mediador.Enviados.OfType<ObtenerAsignacionesContratoAccesoQuery>()
            .Should().ContainSingle().Which.ContratoAccesoId.Should().Be(ContratoId));

        var otro = Guid.NewGuid();
        _mediador.Lectura = new(otro, false, Hoy, [Requisito("Requisito de B")]);
        cut.Render(p => p.Add(c => c.ContratoId, otro));
        _mediador.Enviados.OfType<ObtenerRequisitosNoAplicaContratoQuery>().Should().ContainSingle();

        asignaciones.SetResult([Asignacion("Ana", EstadoAsignacionTrabajadorContrato.Confirmada)]);
        await apertura;
        await cut.WaitForAssertionAsync(() => cut.Find("table").TextContent.Should().Contain("Requisito de B"));
        cut.FindAll("[data-pieza=trabajador]").Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Solo_lee_al_abrir_el_selector_y_envia_el_Trabajador_elegido_o_vuelve_a_todo_el_contrato(bool individual)
    {
        var pendiente = Asignacion("Ana", EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar);
        var confirmada = Asignacion("Eva", EstadoAsignacionTrabajadorContrato.Confirmada);
        var rechazada = Asignacion("Luis", EstadoAsignacionTrabajadorContrato.Rechazada);
        _mediador.Asignaciones = [pendiente, confirmada, rechazada];
        Contrato(requisitos: Requisito("Aptitud médica", entidad: EntidadRequisito.Trabajador));
        var cut = Panel();
        Boton(cut, "marcar").Click();
        await RellenarAsync(cut, _acta.DocumentoId);
        _mediador.Enviados.OfType<ObtenerAsignacionesContratoAccesoQuery>().Should().BeEmpty();

        Boton(cut, "individual").Click();
        Boton(cut, "individual").GetAttribute("aria-pressed").Should().Be("true");
        Boton(cut, "registrar").HasAttribute("disabled").Should().BeTrue();
        var selector = cut.Find("[data-pieza=trabajador] select");
        selector.QuerySelectorAll("option").Select(o => o.TextContent).Should().Equal("Elige un Trabajador", "Ana Ruiz", "Eva Ruiz");
        selector.Change(rechazada.TrabajadorId.ToString());
        Boton(cut, "registrar").HasAttribute("disabled").Should().BeTrue();
        selector.Change(pendiente.TrabajadorId.ToString());
        if (!individual) Boton(cut, "todo-contrato").Click();
        Boton(cut, "registrar").Click();

        _mediador.Enviados.OfType<MarcarNoAplicaRequisitoCommand>().Single().SujetoId.Should().Be(individual ? pendiente.TrabajadorId : null);
        _mediador.Enviados.OfType<ObtenerAsignacionesContratoAccesoQuery>().Single().ContratoAccesoId.Should().Be(ContratoId);
    }

    [Theory]
    [InlineData(EntidadRequisito.VehiculoOMaquina, "No bloquea el acceso")]
    [InlineData(EntidadRequisito.Empresa, "Bloquea el acceso")]
    public void Una_inclusion_prevista_de_un_vehiculo_no_dice_que_vaya_a_bloquear(EntidadRequisito entidad, string texto)
    {
        ContratoConInclusion(Requisito("Inspección de la plataforma", entidad: entidad), TiposContratacion.Todos, vigente: false);

        Panel().Find("[data-ajuste]").TextContent.Should().Contain($" {texto}");
    }

    [Fact]
    public void Un_requisito_de_una_actividad_que_hoy_no_cuenta_lo_dice_y_no_promete_que_se_exija()
    {
        var fila = Requisito("Póliza de responsabilidad civil") with { SinActividadHoy = true };
        Contrato(requisitos: [fila, Requisito("Certificado fiscal") with { NivelHoy = NivelHoy }]);

        var cut = Panel();

        var deActividad = cut.Find($"[data-requisito='{fila.RequisitoId}']");
        deActividad.TextContent.Should().Contain("Hoy no se exige: su actividad no está vigente");
        deActividad.QuerySelectorAll("[data-pieza=nivel-hoy]").Should().BeEmpty();
        deActividad.QuerySelector("[data-accion=marcar]")!.HasAttribute("disabled").Should().BeFalse("se puede preparar aunque hoy no se exija");
        cut.FindAll("[data-pieza=nivel-hoy]").Should().ContainSingle("control positivo: la otra sí se exige hoy");
    }

    private static readonly NivelContratoDto NivelHoy = new([new VigenciaNivel(ModoVigenciaRequisito.LaPoneElDocumento, null)], 0, true, null, null);
    private const string SigueExigiendo = "La inclusión contractual N3 sigue exigiendo el documento.";
    private const string SegunContratacion = "La inclusión contractual N3 puede exigir el documento según el tipo de contratación.";
    private const string OtraPlantilla = "Otra plantilla sigue exigiendo el documento.";
    private const string OtraPlantillaParcial = "Otra plantilla puede seguir exigiendo el documento según el tipo de contratación.";

    private static InclusionContratoDto Inclusion(RequisitoNoAplicaContratoDto fila, TiposContratacion? tipos, bool vigente = true)
    {
        var atributos = tipos is { } mascara
            ? new AtributosInclusionRequisito(ModoVigenciaRequisito.LaPoneElDocumento, null, null,
                true, mascara, false, null, AmbitoDocumentoRequisito.GeneralTec)
            : null;
        var ajuste = new AjusteContratoDto(Guid.NewGuid(), Guid.NewGuid(), vigente ? Hoy : Hoy.AddDays(1), null, "Exigencia local", null, atributos);
        return new InclusionContratoDto(fila.TipoDocumentoId, fila.TipoDocumentoNombre, fila.Entidad, ajuste)
        { NivelHoy = vigente ? NivelHoy : null };
    }

    private void ContratoConInclusion(RequisitoNoAplicaContratoDto fila, TiposContratacion? tipos, bool vigente = true) =>
        _mediador.Lectura = new RequisitosNoAplicaContratoDto(ContratoId, false, Hoy, [fila])
        { Inclusiones = [Inclusion(fila, tipos, vigente)] };

    private async Task<(string Pie, string Confirmacion)> GuardarYLeerAsync(IRenderedComponent<PanelRequerimientosContrato> cut)
    {
        var pie = cut.Find(".na-pie .na-ayuda").TextContent;
        await RellenarAsync(cut, _acta.DocumentoId);
        var avisos = Services.GetRequiredService<ToastService>();
        Boton(cut, "registrar").Click();
        await cut.WaitForAssertionAsync(() => avisos.Mensajes.Should().ContainSingle());
        return (pie, avisos.Mensajes.Single().Mensaje);
    }

    [Theory]
    [InlineData("es-ES", TiposContratacion.Todos, true, SigueExigiendo)]
    [InlineData("ca-ES", TiposContratacion.Todos, true, "La inclusió contractual N3 continua exigint el document.")]
    [InlineData("es-ES", TiposContratacion.Autonomo, true, SegunContratacion)]
    [InlineData("es-ES", null, true, SegunContratacion)]
    [InlineData("es-ES", TiposContratacion.Todos, false, null)]
    public async Task El_pie_y_la_confirmacion_limitan_la_excepcion_al_Trabajador_y_la_plantilla_y_avisan_de_la_inclusion_vigente(
        string idioma, TiposContratacion? tipos, bool vigente, string? aviso)
    {
        var anterior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(idioma);
            var eva = Asignacion("Eva", EstadoAsignacionTrabajadorContrato.Confirmada);
            _mediador.Asignaciones = [eva];
            var fila = Requisito("Formación", entidad: EntidadRequisito.Trabajador) with { NivelHoy = NivelHoy };
            ContratoConInclusion(fila, tipos, vigente);
            var cut = Panel();
            Boton(cut, "marcar").Click();
            Boton(cut, "individual").Click();
            cut.Find("[data-pieza=trabajador] select").Change(eva.TrabajadorId.ToString());
            var (pie, confirmacion) = await GuardarYLeerAsync(cut);
            foreach (var texto in new[] { pie, confirmacion })
            {
                texto.Should().Contain("Formación").And.Contain("Eva Ruiz").And.Contain(idioma == "ca-ES" ? "N2 (Centre)" : "N2 (Centro)")
                    .And.NotContain("No exigido en este contrato").And.NotContain("No exigit en aquest contracte")
                    .And.NotContain("Otra plantilla");
                if (aviso is null) texto.Should().NotContain("N3");
                else texto.Should().Contain(aviso);
            }
        }
        finally { CultureInfo.CurrentUICulture = anterior; }
    }

    [Fact]
    public async Task Al_editar_la_excepcion_de_una_Actividad_el_aviso_dice_cual_se_ha_guardado()
    {
        var soldadura = Requisito("Formación", noAplica: NoAplica(_acta.DocumentoId)) with
        {
            Capa = TipoPlantillaRequisitos.PorActividad,
            CapaNombre = "Soldadura",
        };
        var montaje = soldadura with { RequisitoId = Guid.NewGuid(), CapaNombre = "Montaje", NoAplica = [NoAplica(_acta.DocumentoId)] };
        Contrato(requisitos: [soldadura, montaje]);
        var cut = Panel();
        cut.Find("button[aria-label$='Formación · Actividad · Montaje']").Click();

        var (_, confirmacion) = await GuardarYLeerAsync(cut);

        confirmacion.Should().Be("Guardado: «Formación · Actividad · Montaje».");
        _mediador.Enviados.OfType<EditarNoAplicaRequisitoCommand>().Single().ExcepcionId.Should().Be(montaje.NoAplica[0].ExcepcionId);
    }

    [Theory]
    [InlineData(EntidadRequisito.Trabajador, "un Trabajador concreto", SegunContratacion)]
    [InlineData(EntidadRequisito.VehiculoOMaquina, "un vehículo o máquina concreto", SigueExigiendo)]
    public async Task La_edicion_individual_conserva_el_sujeto_y_solo_condiciona_la_inclusion_para_Trabajadores(
        EntidadRequisito entidad, string sujeto, string aviso)
    {
        var excepcion = NoAplica(_acta.DocumentoId, Guid.NewGuid());
        var fila = Requisito("Certificado", entidad: entidad, noAplica: excepcion) with { NivelHoy = NivelHoy };
        ContratoConInclusion(fila, TiposContratacion.Autonomo);
        var cut = Panel();
        Boton(cut, "editar").Click();

        var (pie, confirmacion) = await GuardarYLeerAsync(cut);
        pie.Should().Be($"Solo la plantilla N2 (Centro) dejará de exigir «Certificado» a {sujeto}. {aviso}");
        confirmacion.Should().Be($"Se ha guardado la excepción de «Certificado» solo para {sujeto} en la plantilla N2 (Centro). {aviso}");
        _mediador.Enviados.OfType<EditarNoAplicaRequisitoCommand>().Single().ExcepcionId.Should().Be(excepcion.ExcepcionId);
    }

    [Theory]
    [InlineData("es-ES", TiposContratacion.CuentaAjena, OtraPlantillaParcial)]
    [InlineData("ca-ES", TiposContratacion.CuentaAjena, "Una altra plantilla pot continuar exigint el document segons el tipus de contractació.")]
    [InlineData("es-ES", TiposContratacion.Todos, OtraPlantilla)]
    public async Task Seleccionar_al_Trabajador_no_revela_si_otra_plantilla_parcial_le_exige_el_documento(
        string idioma, TiposContratacion tipos, string aviso)
    {
        var anterior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(idioma);
            var eva = Asignacion("Eva", EstadoAsignacionTrabajadorContrato.Confirmada);
            _mediador.Asignaciones = [eva];
            var fila = Requisito("Formación", entidad: EntidadRequisito.Trabajador) with { NivelHoy = NivelHoy };
            var otra = fila with
            {
                RequisitoId = Guid.NewGuid(),
                PlantillaId = Guid.NewGuid(),
                Capa = TipoPlantillaRequisitos.PorActividad,
                TiposContratacion = tipos,
            };
            Contrato(requisitos: [fila, otra]);
            var cut = Panel();
            Boton(cut, "marcar").Click();
            Boton(cut, "individual").Click();
            cut.Find("[data-pieza=trabajador] select").Change(eva.TrabajadorId.ToString());

            var (pie, confirmacion) = await GuardarYLeerAsync(cut);
            foreach (var texto in new[] { pie, confirmacion })
                texto.Should().Contain("Eva Ruiz").And.EndWith(aviso);
        }
        finally { CultureInfo.CurrentUICulture = anterior; }
    }

    [Theory]
    [InlineData(TiposContratacion.CuentaAjena, null, null, OtraPlantillaParcial)]
    [InlineData(TiposContratacion.CuentaAjena, TiposContratacion.Todos, TiposContratacion.Autonomo, OtraPlantilla)]
    [InlineData(TiposContratacion.Todos, TiposContratacion.CuentaAjena, TiposContratacion.Autonomo, OtraPlantilla)]
    [InlineData(TiposContratacion.CuentaAjena, null, TiposContratacion.Todos, SigueExigiendo)]
    public async Task Para_todo_el_contrato_prevalece_la_exigencia_segura_de_cualquier_plantilla_o_inclusion(
        TiposContratacion primera, TiposContratacion? segunda, TiposContratacion? inclusion, string aviso)
    {
        var fila = Requisito("Formación", entidad: EntidadRequisito.Trabajador) with { NivelHoy = NivelHoy };
        var otra = fila with
        {
            RequisitoId = Guid.NewGuid(),
            PlantillaId = Guid.NewGuid(),
            Capa = TipoPlantillaRequisitos.PorActividad,
            TiposContratacion = primera,
        };
        var filas = new List<RequisitoNoAplicaContratoDto> { fila, otra };
        if (segunda is { } tipos)
            filas.Add(fila with
            {
                RequisitoId = Guid.NewGuid(),
                PlantillaId = Guid.NewGuid(),
                Capa = TipoPlantillaRequisitos.PorRiesgo,
                TiposContratacion = tipos,
            });
        _mediador.Lectura = new RequisitosNoAplicaContratoDto(ContratoId, false, Hoy, filas)
        { Inclusiones = inclusion is null ? [] : [Inclusion(fila, inclusion)] };
        var cut = Panel();
        Boton(cut, "marcar").Click();

        var (pie, confirmacion) = await GuardarYLeerAsync(cut);
        foreach (var texto in new[] { pie, confirmacion })
            texto.Should().Contain("todo el contrato de acceso").And.EndWith(aviso);
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    public async Task Otra_plantilla_solo_avisa_si_exige_hoy_y_no_tiene_excepcion_para_el_mismo_Trabajador(
        bool vigente, bool mismoSujeto, bool avisa)
    {
        var sujeto = Guid.NewGuid();
        var fila = Requisito("Formación", entidad: EntidadRequisito.Trabajador,
            noAplica: NoAplica(_acta.DocumentoId, sujeto)) with
        { NivelHoy = NivelHoy };
        var otra = Requisito("Formación", entidad: EntidadRequisito.Trabajador,
            noAplica: NoAplica(_acta.DocumentoId, mismoSujeto ? sujeto : Guid.NewGuid())) with
        {
            Capa = TipoPlantillaRequisitos.PorActividad,
            TipoDocumentoId = fila.TipoDocumentoId,
            NivelHoy = vigente ? NivelHoy : null,
        };
        Contrato(requisitos: [fila, otra]);
        var cut = Panel();
        Boton(cut, "editar").Click();

        var (pie, confirmacion) = await GuardarYLeerAsync(cut);
        foreach (var texto in new[] { pie, confirmacion })
        {
            texto.Should().Contain("un Trabajador concreto").And.NotContain("N3");
            if (avisa) texto.Should().EndWith(OtraPlantilla);
            else texto.Should().NotContain("Otra plantilla");
        }
    }

    [Theory]
    [InlineData(-1, null, false)]
    [InlineData(-1, 0, false)]
    [InlineData(0, 1, false)]
    [InlineData(-2, -1, true)]
    [InlineData(1, 2, true)]
    public async Task El_No_aplica_de_todo_el_contrato_en_otra_plantilla_cubre_al_Trabajador_solo_mientras_esta_vigente(
        int desde, int? hasta, bool avisa)
    {
        var fila = Requisito("Formación", entidad: EntidadRequisito.Trabajador,
            noAplica: NoAplica(_acta.DocumentoId, Guid.NewGuid())) with
        { NivelHoy = NivelHoy };
        var deContrato = NoAplica(_acta.DocumentoId, hasta: hasta is int fin ? Hoy.AddDays(fin) : null)
            with
        { VigenteDesde = Hoy.AddDays(desde) };
        // Defensa en profundidad: forzamos NivelHoy aunque la consulta lo deja nulo con un «No aplica» de contrato vigente.
        var otra = fila with { RequisitoId = Guid.NewGuid(), PlantillaId = Guid.NewGuid(), NoAplica = [deContrato] };
        Contrato(requisitos: [fila, otra]);
        var cut = Panel();
        Boton(cut, "editar").Click();

        var (pie, confirmacion) = await GuardarYLeerAsync(cut);
        foreach (var texto in new[] { pie, confirmacion })
        {
            texto.Should().Contain("un Trabajador concreto");
            if (avisa) texto.Should().EndWith(OtraPlantilla);
            else texto.Should().NotContain("Otra plantilla");
        }
    }

    [Theory]
    [InlineData(TiposContratacion.Autonomo, TiposContratacion.Todos)]
    [InlineData(TiposContratacion.Todos, TiposContratacion.Autonomo)]
    public async Task La_inclusion_para_Todos_prevalece_en_cualquier_orden(TiposContratacion primera, TiposContratacion segunda)
    {
        var fila = Requisito("Formación", entidad: EntidadRequisito.Trabajador) with { NivelHoy = NivelHoy };
        _mediador.Lectura = new RequisitosNoAplicaContratoDto(ContratoId, false, Hoy, [fila])
        { Inclusiones = [Inclusion(fila, primera), Inclusion(fila, segunda)] };
        var cut = Panel();
        Boton(cut, "marcar").Click();

        var (pie, confirmacion) = await GuardarYLeerAsync(cut);
        foreach (var texto in new[] { pie, confirmacion })
            texto.Should().EndWith(SigueExigiendo).And.NotContain(SegunContratacion);
    }

    [Theory]
    [InlineData("es-ES", OtraPlantilla)]
    [InlineData("ca-ES", "Una altra plantilla continua exigint el document.")]
    public async Task Otra_plantilla_que_exige_el_documento_prevalece_sobre_una_inclusion_parcial(string idioma, string aviso)
    {
        var anterior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(idioma);
            var fila = Requisito("Formación", entidad: EntidadRequisito.Trabajador) with { NivelHoy = NivelHoy };
            var otra = fila with { RequisitoId = Guid.NewGuid(), PlantillaId = Guid.NewGuid(), Capa = TipoPlantillaRequisitos.PorActividad };
            _mediador.Lectura = new RequisitosNoAplicaContratoDto(ContratoId, false, Hoy, [fila, otra])
            { Inclusiones = [Inclusion(fila, TiposContratacion.Autonomo)] };
            var cut = Panel();
            Boton(cut, "marcar").Click();

            var (pie, confirmacion) = await GuardarYLeerAsync(cut);
            foreach (var texto in new[] { pie, confirmacion })
            {
                texto.Should().EndWith(aviso).And.NotContain("N3");
                if (idioma == "ca-ES")
                    texto.Should().Contain("dins de la plantilla N2 (Centre)").And.NotContain("contracte d'accés a la plantilla");
            }
        }
        finally { CultureInfo.CurrentUICulture = anterior; }
    }

    [Theory]
    [InlineData("es-ES", false, TiposContratacion.Todos, SigueExigiendo)]
    [InlineData("es-ES", true, TiposContratacion.Autonomo, SegunContratacion)]
    [InlineData("ca-ES", true, TiposContratacion.Todos, "La inclusió contractual N3 continua exigint el document.")]
    public async Task Todo_el_contrato_solo_quita_el_nivel_de_plantilla_y_conserva_la_inclusion_en_alta_y_edicion(
        string idioma, bool editar, TiposContratacion tipos, string aviso)
    {
        var anterior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(idioma);
            var fila = Requisito("Formación", entidad: EntidadRequisito.Trabajador) with
            {
                NoAplica = editar ? [NoAplica(_acta.DocumentoId)] : [],
                NivelHoy = editar ? null : NivelHoy,
            };
            ContratoConInclusion(fila, tipos);
            var cut = Panel();
            Boton(cut, editar ? "editar" : "marcar").Click();

            var (pie, confirmacion) = await GuardarYLeerAsync(cut);
            var catalan = idioma == "ca-ES";
            pie.Should().StartWith(catalan ? "L'excepció de" : "La excepción de");
            confirmacion.Should().StartWith(catalan ? "S'ha desat l'excepció de" : "Se ha guardado la excepción de");
            foreach (var texto in new[] { pie, confirmacion })
            {
                texto.Should().Contain("Formación").And.Contain(catalan ? "tot el contracte d'accés" : "todo el contrato de acceso")
                    .And.Contain(catalan ? "N2 (Centre)" : "N2 (Centro)").And.EndWith(aviso)
                    .And.NotContain("No exigido en este contrato").And.NotContain("No exigit en aquest contracte");
            }
        }
        finally { CultureInfo.CurrentUICulture = anterior; }
    }

    [Fact]
    public async Task Sin_visibilidad_no_se_puede_registrar_una_excepcion_individual_ni_se_convierte_en_global()
    {
        _mediador.Asignaciones = null;
        Contrato(requisitos: Requisito("Aptitud médica", entidad: EntidadRequisito.Trabajador));
        var cut = Panel();
        Boton(cut, "marcar").Click();
        await RellenarAsync(cut, _acta.DocumentoId);
        Boton(cut, "individual").Click();

        cut.Find("[data-pieza=trabajador] [role=status]").TextContent.Should()
            .Contain("No se muestran Trabajadores").And.Contain("contrato esté vigente");
        Boton(cut, "registrar").HasAttribute("disabled").Should().BeTrue();
        _mediador.Enviados.OfType<MarcarNoAplicaRequisitoCommand>().Should().BeEmpty();
    }

    [Fact]
    public async Task Si_falla_la_carga_de_asignaciones_lo_dice_y_permite_reintentar_sin_registrar_para_todos()
    {
        _mediador.ErrorAlLeerAsignaciones = new InvalidOperationException("fallo de red");
        Contrato(requisitos: Requisito("Aptitud médica", entidad: EntidadRequisito.Trabajador));
        var cut = Panel();
        Boton(cut, "marcar").Click();
        await RellenarAsync(cut, _acta.DocumentoId);
        Boton(cut, "individual").Click();

        cut.Find("[data-pieza=trabajador] [role=status]").TextContent.Should()
            .Be("No se han podido cargar las asignaciones. Pulsa «Reintentar».");
        Boton(cut, "registrar").HasAttribute("disabled").Should().BeTrue();
        Boton(cut, "reabrir-selector").HasAttribute("disabled").Should().BeFalse();
        _mediador.Enviados.OfType<ObtenerAsignacionesContratoAccesoQuery>().Should().ContainSingle();

        _mediador.ErrorAlLeerAsignaciones = null;
        _mediador.Asignaciones = [Asignacion("Ana", EstadoAsignacionTrabajadorContrato.Confirmada)];
        Boton(cut, "reabrir-selector").Click();
        _mediador.Enviados.OfType<ObtenerAsignacionesContratoAccesoQuery>().Should().HaveCount(2);
        cut.FindAll("[data-pieza=trabajador] [role=status]").Should().BeEmpty();
        cut.Find("[data-pieza=trabajador] select").TextContent.Should().Contain("Ana Ruiz");
        Boton(cut, "registrar").HasAttribute("disabled").Should().BeTrue();
        _mediador.Enviados.OfType<MarcarNoAplicaRequisitoCommand>().Should().BeEmpty();
    }

    private async Task<IRenderedComponent<PanelRequerimientosContrato>> RechazarPorTrabajadorNoAsignadoAsync(
        AsignacionContratoAccesoDto asignacion, bool cerradoAlReleer = false)
    {
        _mediador.Asignaciones = [asignacion];
        _mediador.RespuestaMarcar = Result.Fallo<Guid>(NoAplicaRequisitoErrores.TrabajadorNoAsignado);
        var requisito = Requisito("Aptitud médica", entidad: EntidadRequisito.Trabajador);
        Contrato(requisitos: requisito);
        var cut = Panel();
        Boton(cut, "marcar").Click();
        Boton(cut, "individual").Click();
        cut.Find("[data-pieza=trabajador] select").Change(asignacion.TrabajadorId.ToString());
        await RellenarAsync(cut, _acta.DocumentoId);
        Contrato(cerradoAlReleer, requisito);
        await Boton(cut, "registrar").ClickAsync(new MouseEventArgs());
        return cut;
    }

    [Fact]
    public async Task Si_el_contrato_se_cierra_al_releer_no_invita_a_reintentar_ni_habilita_el_boton()
    {
        var ana = Asignacion("Ana", EstadoAsignacionTrabajadorContrato.Confirmada);
        var cut = await RechazarPorTrabajadorNoAsignadoAsync(ana, cerradoAlReleer: true);

        cut.Find("[data-pieza=error-no-aplica]").TextContent.Should().Be("El contrato de acceso ya no admite cambios");
        cut.FindAll("[data-pieza=trabajador] [role=status]").Should().BeEmpty();
        Boton(cut, "reabrir-selector").HasAttribute("disabled").Should().BeTrue();
        Boton(cut, "registrar").HasAttribute("disabled").Should().BeTrue();
        _mediador.Enviados.OfType<ObtenerAsignacionesContratoAccesoQuery>().Should().ContainSingle();
    }

    [Fact]
    public async Task Al_cambiar_el_motivo_el_selector_explica_la_seleccion_descartada_sin_repetir_el_error()
    {
        var ana = Asignacion("Ana", EstadoAsignacionTrabajadorContrato.Confirmada);
        var cut = await RechazarPorTrabajadorNoAsignadoAsync(ana);
        cut.FindAll("[data-pieza=trabajador] [role=status]").Should().BeEmpty();

        await cut.Find("textarea").InputAsync(new ChangeEventArgs { Value = "Motivo corregido" });

        cut.FindAll("[role=alert]").Should().BeEmpty();
        cut.Find("[data-pieza=trabajador] [role=status]").TextContent.Should()
            .Contain("Se ha descartado la selección").And.Contain("«Reintentar»");
        Boton(cut, "reabrir-selector").HasAttribute("disabled").Should().BeFalse();
        Boton(cut, "registrar").HasAttribute("disabled").Should().BeTrue();
        _mediador.Enviados.OfType<ObtenerAsignacionesContratoAccesoQuery>().Should().ContainSingle();
    }

    [Fact]
    public async Task Si_se_retira_tras_elegirlo_descarta_la_seleccion_sin_pedir_otra_lectura_ni_marcar_para_todos()
    {
        var ana = Asignacion("Ana", EstadoAsignacionTrabajadorContrato.Confirmada);
        var cut = await RechazarPorTrabajadorNoAsignadoAsync(ana);

        await cut.WaitForAssertionAsync(() => cut.Find("[role=alert]").TextContent.Should()
            .Contain("No se ha podido confirmar la asignación").And.Contain("contrato esté vigente")
            .And.Contain($"«{Boton(cut, "reabrir-selector").TextContent.Trim()}»"));
        cut.FindAll("[data-pieza=trabajador] [role=status]").Should().BeEmpty();
        Boton(cut, "registrar").HasAttribute("disabled").Should().BeTrue();
        cut.FindAll("[data-pieza=trabajador] select").Should().BeEmpty();
        _mediador.Enviados.OfType<ObtenerAsignacionesContratoAccesoQuery>().Should().ContainSingle();
        _mediador.Enviados.OfType<MarcarNoAplicaRequisitoCommand>().Single().SujetoId.Should().Be(ana.TrabajadorId);

        _mediador.Asignaciones = [Asignacion("Eva", EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar)];
        Boton(cut, "reabrir-selector").Click();
        cut.FindAll("[role=alert]").Should().BeEmpty();
        _mediador.Enviados.OfType<ObtenerAsignacionesContratoAccesoQuery>().Should().HaveCount(2);
        cut.Find("[data-pieza=trabajador] select").TextContent.Should().Contain("Eva Ruiz").And.NotContain("Ana Ruiz");
        Boton(cut, "registrar").HasAttribute("disabled").Should().BeTrue();
    }

    [Fact]
    public async Task Un_duplicado_individual_abre_la_edicion_del_mismo_Trabajador_aunque_haya_una_excepcion_global()
    {
        var ana = Asignacion("Ana", EstadoAsignacionTrabajadorContrato.Confirmada);
        _mediador.Asignaciones = [ana];
        _mediador.RespuestaMarcar = Result.Fallo<Guid>(NoAplicaRequisitoErrores.Duplicado);
        var requisito = Requisito("Aptitud médica", entidad: EntidadRequisito.Trabajador);
        Contrato(requisitos: requisito);
        var cut = Panel();
        Boton(cut, "marcar").Click();
        Boton(cut, "individual").Click();
        cut.Find("[data-pieza=trabajador] select").Change(ana.TrabajadorId.ToString());
        await RellenarAsync(cut, _acta.DocumentoId);
        var individual = NoAplica(_acta.DocumentoId, ana.TrabajadorId) with { Motivo = "Solo trabaja en la oficina" };
        Contrato(requisitos: requisito with { NoAplica = [NoAplica(_acta.DocumentoId), individual] });

        Boton(cut, "registrar").Click();

        await cut.WaitForAssertionAsync(() => cut.Find("textarea").TextContent.Should().Contain(individual.Motivo));
        cut.Find("[data-pieza=alcance]").TextContent.Should().Be("un Trabajador concreto");
        _mediador.Enviados.OfType<ObtenerAsignacionesContratoAccesoQuery>().Should().ContainSingle();
    }

    [Fact]
    public void La_edicion_individual_conserva_el_destinatario_sin_leer_asignaciones()
    {
        Contrato(requisitos: Requisito("Aptitud médica", entidad: EntidadRequisito.Trabajador,
            noAplica: NoAplica(_acta.DocumentoId, sujeto: Guid.NewGuid())));
        var cut = Panel();
        Boton(cut, "editar").Click();

        cut.FindAll("[data-accion=individual]").Should().BeEmpty();
        _mediador.Enviados.OfType<ObtenerAsignacionesContratoAccesoQuery>().Should().BeEmpty();
    }

    [Fact]
    public async Task Marcar_pide_motivo_quien_autoriza_y_respaldo_y_envia_el_Command_de_todo_el_contrato()
    {
        var requisito = Requisito("Permiso de trabajos en caliente");
        Contrato(requisitos: requisito);
        var cut = Panel();

        Boton(cut, "marcar").Click();

        var form = cut.Find("[data-pieza=fila-no-aplica]");
        form.TextContent.Should().Contain("A quién se aplica").And.Contain("Todo el contrato de acceso").And.Contain("Duración")
            .And.Contain("Documento de respaldo de la autorización").And.Contain("Montajes Moncayo S.L. lo verá como «No exigido en este contrato».");
        Boton(cut, "registrar").GetAttribute("title").Should().Be("Falta el motivo.");
        cut.Find("textarea").Input("La póliza del grupo ya cubre este Centro");
        Boton(cut, "registrar").GetAttribute("title").Should().Be("Falta quién lo autoriza.");
        await EscribirAsync(cut, "Nombre y apellidos", "Ana Ruiz");
        Boton(cut, "registrar").GetAttribute("title").Should().Be("Falta el cargo de quien autoriza.");
        await EscribirAsync(cut, "Cargo de quien autoriza", "Directora de PRL");
        Boton(cut, "registrar").GetAttribute("title").Should().Be("Falta el documento de respaldo.");
        // EscribirAsync deja el Dispatcher libre: el cambio del select se procesa antes de que ChangeAsync vuelva.
        await cut.Find("[data-pieza=respaldo] select").ChangeAsync(new ChangeEventArgs { Value = _acta.DocumentoId.ToString() });
        Boton(cut, "registrar").HasAttribute("disabled").Should().BeFalse();

        Boton(cut, "registrar").Click();

        await cut.WaitForAssertionAsync(() => cut.FindAll("[data-pieza=fila-no-aplica]").Should().BeEmpty());
        _mediador.Enviados.OfType<MarcarNoAplicaRequisitoCommand>().Should().ContainSingle().Which.Should().Be(
            new MarcarNoAplicaRequisitoCommand(ContratoId, requisito.RequisitoId, null, "La póliza del grupo ya cubre este Centro",
                "Ana Ruiz", "Directora de PRL", _acta.DocumentoId, null, Hoy));
        _mediador.Enviados.OfType<ObtenerRequisitosNoAplicaContratoQuery>().Should().HaveCount(2, "tras guardar se vuelve a leer");
    }

    [Fact]
    public async Task Con_vigencia_vale_desde_hoy_pide_el_fin_y_lo_envia()
    {
        Contrato(requisitos: Requisito("Permiso de trabajos en caliente"));
        var cut = Panel();
        Boton(cut, "marcar").Click();
        await RellenarAsync(cut, _acta.DocumentoId);

        cut.FindAll("[data-pieza=fila-no-aplica] .na-segmentos button").Single(b => b.TextContent == "Con vigencia").Click();

        cut.Find("[data-pieza=fila-no-aplica]").TextContent.Should().Contain("Desde el 17/11/2026").And.Contain("Al vencer, el requisito vuelve a exigirse.");
        Boton(cut, "registrar").GetAttribute("title").Should().Be("Falta la fecha de fin.");
        var fecha = cut.Find("[data-pieza=fila-no-aplica] input[inputmode=numeric]");
        fecha.Input("31/03/2027");
        fecha.Blur();
        Boton(cut, "registrar").HasAttribute("disabled").Should().BeFalse(Boton(cut, "registrar").GetAttribute("title"));

        Boton(cut, "registrar").Click();

        await cut.WaitForAssertionAsync(() =>
            _mediador.Enviados.OfType<MarcarNoAplicaRequisitoCommand>().Single().VigenteHasta.Should().Be(new DateOnly(2027, 3, 31)));
        _mediador.Enviados.OfType<MarcarNoAplicaRequisitoCommand>().Single().Motivo.Should().Be("La póliza del grupo ya cubre este Centro");
    }

    [Fact]
    public async Task Marcar_con_la_fila_abierta_desde_ayer_no_guarda_conserva_lo_escrito_y_muestra_el_dia_nuevo()
    {
        Contrato(requisitos: Requisito("Póliza de responsabilidad civil"));
        var cut = Panel();
        Boton(cut, "marcar").Click();
        await RellenarAsync(cut, _acta.DocumentoId);
        cut.FindAll("[data-pieza=fila-no-aplica] .na-segmentos button").Single(b => b.TextContent == "Con vigencia").Click();
        var fecha = cut.Find("[data-pieza=fila-no-aplica] input[inputmode=numeric]");
        fecha.Input("31/03/2027");
        fecha.Blur();
        cut.Find("[data-pieza=fila-no-aplica]").TextContent.Should().Contain("Desde el 17/11/2026");

        _reloj.Dia = Hoy.AddDays(1);
        _mediador.Lectura = _mediador.Lectura! with { Hoy = Hoy.AddDays(1) };
        await Boton(cut, "registrar").ClickAsync(new MouseEventArgs());

        _mediador.Enviados.OfType<MarcarNoAplicaRequisitoCommand>().Should().BeEmpty("el «Desde» que se veía ya no es el que se guardaría");
        var fila = cut.Find("[data-pieza=fila-no-aplica]");
        fila.TextContent.Should().Contain("Desde el 18/11/2026").And.Contain("Ha cambiado el día y no se ha guardado.");

        await Boton(cut, "registrar").ClickAsync(new MouseEventArgs());

        var enviado = _mediador.Enviados.OfType<MarcarNoAplicaRequisitoCommand>().Should().ContainSingle().Subject;
        enviado.Motivo.Should().Be("La póliza del grupo ya cubre este Centro", "lo escrito se conserva");
        enviado.VigenteHasta.Should().Be(new DateOnly(2027, 3, 31));
    }

    [Fact]
    public async Task Sin_ningun_Documento_elegible_lo_dice_y_no_deja_registrar()
    {
        _mediador.Respaldos = [];
        Contrato(requisitos: Requisito("Permiso de trabajos en caliente"));
        var cut = Panel();
        Boton(cut, "marcar").Click();

        cut.Find("[data-pieza=sin-respaldos]").TextContent.Should().Be("No hay ningún documento que pueda servir de respaldo.");
        cut.Find("textarea").Input("Motivo");
        await EscribirAsync(cut, "Nombre y apellidos", "Ana Ruiz");
        await EscribirAsync(cut, "Cargo de quien autoriza", "Directora de PRL");
        Boton(cut, "registrar").HasAttribute("disabled").Should().BeTrue();
        Boton(cut, "registrar").GetAttribute("title").Should().Be("Falta el documento de respaldo.");
    }

    [Fact]
    public void Dos_Documentos_del_mismo_tipo_y_la_misma_emision_se_distinguen_por_la_version_de_su_archivo()
    {
        var emision = new DateOnly(2026, 11, 10);
        var primera = new RespaldoNoAplicaDto(Guid.NewGuid(), "Acta de autorización", emision, null, 1);
        var segunda = new RespaldoNoAplicaDto(Guid.NewGuid(), "Acta de autorización", emision, new DateOnly(2027, 11, 10), 2);
        // La versión 1 de la póliza se sustituyó y ya no es elegible: quedan la 2 y la 3, con el número de su archivo (_v2, _v3).
        var polizaV2 = new RespaldoNoAplicaDto(Guid.NewGuid(), "Póliza de responsabilidad civil", emision, null, 2);
        var polizaV3 = new RespaldoNoAplicaDto(Guid.NewGuid(), "Póliza de responsabilidad civil", emision, null, 3);
        var unico = new RespaldoNoAplicaDto(Guid.NewGuid(), "Certificado de la mutua", new DateOnly(2026, 10, 1), null, 1);
        _mediador.Respaldos = [primera, segunda, polizaV2, polizaV3, unico];
        Contrato(requisitos: Requisito("Permiso de trabajos en caliente"));
        var cut = Panel();
        Boton(cut, "marcar").Click();

        var opciones = cut.FindAll("[data-pieza=respaldo] select option").Skip(1).Select(o => o.TextContent).ToList();

        opciones.Should().Equal(
            "Acta de autorización · emitido el 10/11/2026 · versión 1",
            "Acta de autorización · emitido el 10/11/2026 · versión 2",
            "Póliza de responsabilidad civil · emitido el 10/11/2026 · versión 2",
            "Póliza de responsabilidad civil · emitido el 10/11/2026 · versión 3",
            "Certificado de la mutua · emitido el 01/10/2026");
        opciones.Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void Un_requisito_de_riesgo_y_origen_legal_que_el_servidor_deja_marcar_ofrece_la_opcion()
    {
        // La pantalla ya no veta por origen ni por capa (antes vetaba «legal» y «preventivo»): solo cuenta AdmiteNoAplica.
        var deRiesgo = new RequisitoNoAplicaContratoDto(Guid.NewGuid(), Guid.NewGuid(), TipoPlantillaRequisitos.PorRiesgo, Guid.NewGuid(),
            "Formación en espacios confinados", EntidadRequisito.Trabajador, TiposContratacion.Todos, OrigenRequisito.LegalN1, NivelExigencia.N2,
            BloqueaAcceso: true, AdmiteNoAplica: true, NoAplica: []);
        Contrato(requisitos: deRiesgo);
        var cut = Panel();

        var marcar = Boton(cut, "marcar");
        marcar.HasAttribute("disabled").Should().BeFalse("AdmiteNoAplica verdadero, aunque la capa sea de riesgo y el origen legal");
        marcar.Click();

        cut.FindAll("[data-pieza=fila-no-aplica]").Should().ContainSingle();
    }

    // ── Editar ───────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Editar_precarga_lo_que_tiene_y_envia_la_Version_leida_sin_cambiar_el_inicio()
    {
        var vigente = NoAplica(_acta.DocumentoId, hasta: new DateOnly(2026, 12, 31));
        Contrato(requisitos: Requisito("Póliza de responsabilidad civil", noAplica: vigente));
        var cut = Panel();

        Boton(cut, "editar").Click();

        cut.Find("textarea").TextContent.Should().Contain("Cubierta por la póliza del grupo");
        cut.Find("input[placeholder='Nombre y apellidos']").GetAttribute("value").Should().Be("Ricardo Ainsa Bel");
        cut.Find("input[placeholder='Cargo de quien autoriza']").GetAttribute("value").Should().Be("Director de operaciones");
        cut.Find("[data-pieza=fila-no-aplica]").TextContent.Should().Contain("Desde el 01/11/2026", "vale desde que se marcó (Q11)");
        cut.Find("textarea").Input("Cubierta por la póliza del grupo hasta su renovación");

        Boton(cut, "registrar").Click();

        await cut.WaitForAssertionAsync(() => _mediador.Enviados.OfType<EditarNoAplicaRequisitoCommand>().Should().ContainSingle());
        _mediador.Enviados.OfType<EditarNoAplicaRequisitoCommand>().Single().Should().Be(new EditarNoAplicaRequisitoCommand(
            vigente.ExcepcionId, vigente.Version, "Cubierta por la póliza del grupo hasta su renovación", "Ricardo Ainsa Bel",
            "Director de operaciones", _acta.DocumentoId, new DateOnly(2026, 12, 31)));
        _mediador.Enviados.OfType<MarcarNoAplicaRequisitoCommand>().Should().BeEmpty();
    }

    [Fact]
    public void Editar_conserva_como_opcion_el_respaldo_que_ya_tenia_aunque_ya_no_sea_elegible()
    {
        var sustituido = Guid.NewGuid();
        Contrato(requisitos: Requisito("Póliza de responsabilidad civil", noAplica: NoAplica(sustituido)));
        var cut = Panel();

        Boton(cut, "editar").Click();

        var select = cut.Find("[data-pieza=respaldo] select");
        select.QuerySelectorAll("option").Select(o => o.TextContent).Should().Contain("El documento que ya tenía");
        cut.Find("textarea").Input("La póliza del grupo sigue cubriéndolo");
        Boton(cut, "registrar").HasAttribute("disabled").Should().BeFalse("el respaldo anterior se conserva sin volver a elegirlo");
    }

    [Fact]
    public void Editar_sin_cambiar_nada_no_deja_registrar()
    {
        Contrato(requisitos: Requisito("Póliza de responsabilidad civil", noAplica: NoAplica(_acta.DocumentoId, hasta: new DateOnly(2026, 12, 31))));
        var cut = Panel();

        Boton(cut, "editar").Click();

        Boton(cut, "registrar").HasAttribute("disabled").Should().BeTrue();
        Boton(cut, "registrar").GetAttribute("title").Should().Be("No hay cambios que registrar.");
        cut.Find("textarea").Input("Otro motivo");
        Boton(cut, "registrar").HasAttribute("disabled").Should().BeFalse();
    }

    [Fact]
    public async Task Un_motivo_mas_largo_de_lo_que_admite_el_servidor_se_dice_antes_de_enviar()
    {
        Contrato(requisitos: Requisito("Permiso de trabajos en caliente"));
        var cut = Panel();
        Boton(cut, "marcar").Click();
        await RellenarAsync(cut, _acta.DocumentoId);

        cut.Find("textarea").Input(new string('a', ExcepcionRequisito.LongitudMaximaMotivo + 1));

        Boton(cut, "registrar").GetAttribute("title").Should().Be($"El motivo no puede pasar de {ExcepcionRequisito.LongitudMaximaMotivo} caracteres.");
        cut.Find("textarea").Input(new string('a', ExcepcionRequisito.LongitudMaximaMotivo));
        Boton(cut, "registrar").HasAttribute("disabled").Should().BeFalse("el límite es el del servidor, inclusive");
    }

    [Fact]
    public async Task Un_conflicto_de_Version_se_dice_en_la_fila_bloquea_registrar_y_reabrir_toma_la_Version_vigente()
    {
        const string mensajeDelServidor = "Otra persona modificó este «No aplica» mientras lo editabas.";
        const string conflicto = "Otra persona ha cambiado esta excepción mientras la editabas. Vuelve a abrirla para ver los cambios.";
        var leida = NoAplica(_acta.DocumentoId);
        var requisito = Requisito("Póliza de responsabilidad civil", noAplica: leida);
        Contrato(requisitos: requisito);
        _mediador.RespuestaEditar = Result.Fallo(Error.Crear(ConcurrenciaOptimista.CodigoConflicto, mensajeDelServidor));
        var cut = Panel();
        Boton(cut, "editar").Click();
        cut.Find("textarea").Input("Otro motivo");
        // Otra persona guarda antes: la relectura trae el mismo «No aplica» con otra Version.
        var vigente = leida with { Version = Guid.NewGuid(), Motivo = "Motivo de la otra persona" };
        _mediador.Lectura = _mediador.Lectura! with { Requisitos = [requisito with { NoAplica = [vigente] }] };

        Boton(cut, "registrar").Click();

        await cut.WaitForAssertionAsync(() => cut.Find("[data-pieza=error-no-aplica]").TextContent.Should().Be(conflicto));
        cut.Markup.Should().NotContain(mensajeDelServidor, "el fallo se traduce por su código, no se enseña el mensaje del Command");
        cut.FindAll("[data-pieza=fila-no-aplica]").Should().ContainSingle("la fila sigue abierta con lo escrito");
        _mediador.Enviados.OfType<EditarNoAplicaRequisitoCommand>().Single().Should().Match<EditarNoAplicaRequisitoCommand>(
            c => c.Version == leida.Version && c.Motivo == "Otro motivo");
        Boton(cut, "registrar").HasAttribute("disabled").Should().BeTrue("guardar otra vez enviaría la Version que ya no vale");
        cut.Find("textarea").Input("Otro motivo más");
        Boton(cut, "registrar").HasAttribute("disabled").Should().BeTrue("cambiar un campo no resuelve el conflicto");

        Boton(cut, "editar").Click();
        _mediador.RespuestaEditar = Result.Exito();
        cut.Find("textarea").Input("Motivo acordado");
        Boton(cut, "registrar").Click();

        await cut.WaitForAssertionAsync(() => _mediador.Enviados.OfType<EditarNoAplicaRequisitoCommand>().Should().HaveCount(2));
        _mediador.Enviados.OfType<EditarNoAplicaRequisitoCommand>().Last().Version.Should().Be(vigente.Version);
    }

    // ── Errores ──────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Un_error_al_guardar_se_dice_en_la_fila_y_no_se_cierra()
    {
        Contrato(requisitos: Requisito("Permiso de trabajos en caliente"));
        _mediador.ErrorAlMarcar = new InvalidOperationException("fallo de red");
        var cut = Panel();
        Boton(cut, "marcar").Click();
        await RellenarAsync(cut, _acta.DocumentoId);

        Boton(cut, "registrar").Click();

        await cut.WaitForAssertionAsync(() =>
            cut.Find("[data-pieza=error-no-aplica]").TextContent.Should().Be("No se pudo guardar. Inténtalo de nuevo."));
        cut.Markup.Should().NotContain("fallo de red");
        cut.FindAll("[data-pieza=fila-no-aplica]").Should().ContainSingle();
    }

    [Fact]
    public async Task Si_otra_persona_marco_antes_la_fila_pasa_a_editar_lo_que_registro_con_su_Version()
    {
        var requisito = Requisito("Permiso de trabajos en caliente");
        Contrato(requisitos: requisito);
        _mediador.RespuestaMarcar = Result.Fallo<Guid>(NoAplicaRequisitoErrores.Duplicado);
        var cut = Panel();
        Boton(cut, "marcar").Click();
        await RellenarAsync(cut, _acta.DocumentoId);
        // Otra persona registra antes el «No aplica» de todo el contrato: la relectura lo trae.
        var registrado = NoAplica(_acta.DocumentoId);
        _mediador.Lectura = _mediador.Lectura! with { Requisitos = [requisito with { NoAplica = [registrado] }] };

        Boton(cut, "registrar").Click();

        await cut.WaitForAssertionAsync(() => cut.Find("[data-pieza=error-no-aplica]").TextContent.Should().Be(
            "Otra persona ya ha registrado esta excepción. Aquí tienes lo que registró por si quieres editarlo."));
        cut.Find("textarea").TextContent.Should().Contain("Cubierta por la póliza del grupo", "se enseña lo que registró la otra persona");
        Boton(cut, "editar").GetAttribute("aria-expanded").Should().Be("true");
        cut.FindAll("[data-accion=marcar]").Should().BeEmpty("ya no se puede volver a marcar encima");
        Boton(cut, "registrar").HasAttribute("disabled").Should().BeTrue("sin cambios sobre lo registrado no hay nada que guardar");

        cut.Find("textarea").Input("Motivo acordado");
        Boton(cut, "registrar").Click();

        await cut.WaitForAssertionAsync(() => _mediador.Enviados.OfType<EditarNoAplicaRequisitoCommand>().Should().ContainSingle());
        _mediador.Enviados.OfType<EditarNoAplicaRequisitoCommand>().Single().Version.Should().Be(registrado.Version);
        _mediador.Enviados.OfType<MarcarNoAplicaRequisitoCommand>().Should().ContainSingle("no se vuelve a marcar");
    }

    [Fact]
    public async Task Una_denegacion_al_marcar_no_pasa_a_editar_aunque_la_relectura_traiga_lo_registrado()
    {
        var requisito = Requisito("Permiso de trabajos en caliente");
        Contrato(requisitos: requisito);
        _mediador.RespuestaMarcar = Result.Fallo<Guid>(AutorizacionInboundErrores.SinCapacidad);
        var cut = Panel();
        Boton(cut, "marcar").Click();
        await RellenarAsync(cut, _acta.DocumentoId);
        // Mientras tanto, otra persona registró el «No aplica» y a quien marca le retiraron el permiso de gestionar.
        _mediador.Lectura = _mediador.Lectura! with { Requisitos = [requisito with { NoAplica = [NoAplica(_acta.DocumentoId)] }] };
        _mediador.Respaldos = null;

        Boton(cut, "registrar").Click();

        await cut.WaitForAssertionAsync(() => cut.Find("[data-pieza=error-no-aplica]").TextContent.Should().Be(
            "No tienes permiso para cambiar los requisitos de este contrato de acceso."));
        // El textarea no refleja lo tecleado (CampoTextarea), pero sí lo que se le precarga: la edición traería lo registrado.
        cut.Find("textarea").TextContent.Should().NotContain("Cubierta por la póliza del grupo", "sigue lo que se escribía, no la edición");
        cut.FindAll("[data-accion=editar][aria-expanded=true]").Should().BeEmpty("una denegación no abre la edición");
        Boton(cut, "registrar").HasAttribute("disabled").Should().BeTrue();
    }

    [Fact]
    public async Task Un_duplicado_sin_permiso_de_gestion_en_la_relectura_no_pasa_a_editar()
    {
        var requisito = Requisito("Permiso de trabajos en caliente");
        Contrato(requisitos: requisito);
        _mediador.RespuestaMarcar = Result.Fallo<Guid>(NoAplicaRequisitoErrores.Duplicado);
        var cut = Panel();
        Boton(cut, "marcar").Click();
        await RellenarAsync(cut, _acta.DocumentoId);
        _mediador.Lectura = _mediador.Lectura! with { Requisitos = [requisito with { NoAplica = [NoAplica(_acta.DocumentoId)] }] };
        _mediador.Respaldos = null;

        Boton(cut, "registrar").Click();

        await cut.WaitForAssertionAsync(() => cut.Find("[data-pieza=error-no-aplica]").TextContent.Should().Be(
            "Otra persona ya ha registrado esta excepción."));
        cut.Find("textarea").TextContent.Should().NotContain("Cubierta por la póliza del grupo", "sin permiso de gestión no se precarga lo registrado");
        cut.FindAll("[data-accion=editar][aria-expanded=true]").Should().BeEmpty("sin permiso de gestión no se abre la edición");
        Boton(cut, "registrar").HasAttribute("disabled").Should().BeTrue();
    }

    [Fact]
    public async Task Un_fallo_distinto_del_duplicado_no_pasa_a_editar_aunque_haya_permiso_y_la_relectura_traiga_lo_registrado()
    {
        // Aísla la condición del código: con permiso de gestión y con el «No aplica» de todo el contrato en la relectura, solo
        // un Duplicado convierte la fila en la edición de lo registrado.
        var requisito = Requisito("Permiso de trabajos en caliente");
        Contrato(requisitos: requisito);
        _mediador.RespuestaMarcar = Result.Fallo<Guid>(NoAplicaRequisitoErrores.RespaldoNoEncontrado);
        var cut = Panel();
        Boton(cut, "marcar").Click();
        await RellenarAsync(cut, _acta.DocumentoId);
        _mediador.Lectura = _mediador.Lectura! with { Requisitos = [requisito with { NoAplica = [NoAplica(_acta.DocumentoId)] }] };
        _mediador.Respaldos.Should().NotBeNull("precondición: la relectura sigue dando permiso de gestión");

        Boton(cut, "registrar").Click();

        await cut.WaitForAssertionAsync(() => cut.Find("[data-pieza=error-no-aplica]").TextContent.Should().Be(
            "El documento de respaldo ya no se puede usar. Elige otro."));
        cut.Find("textarea").TextContent.Should().NotContain("Cubierta por la póliza del grupo", "sigue lo que se escribía, no la edición");
        cut.FindAll("[data-accion=editar][aria-expanded=true]").Should().BeEmpty("un fallo que no es Duplicado no abre la edición");
    }

    [Fact]
    public async Task Editar_una_excepcion_que_vencio_mientras_estaba_abierta_no_pide_revisar_la_fecha_de_fin()
    {
        var vigente = NoAplica(_acta.DocumentoId, hasta: Hoy);
        var requisito = Requisito("Póliza de responsabilidad civil", noAplica: vigente);
        Contrato(requisitos: requisito);
        _mediador.RespuestaEditar = Result.Fallo(NoAplicaRequisitoErrores.NoPermitido("Un «No aplica» vencido no se edita: se marca otro."));
        var cut = Panel();
        Boton(cut, "editar").Click();
        cut.Find("textarea").Input("Otro motivo");
        // Pasa la medianoche: al día siguiente la excepción ya no está vigente y la relectura no la trae.
        _mediador.Lectura = _mediador.Lectura! with { Hoy = Hoy.AddDays(1), Requisitos = [requisito with { NoAplica = [] }] };

        Boton(cut, "registrar").Click();

        await cut.WaitForAssertionAsync(() => cut.Find("[data-pieza=error-no-aplica]").TextContent.Should().Be(
            "Esta excepción ya ha vencido y no se puede editar. Si hace falta, deja de exigir el requisito de nuevo."));
        cut.Markup.Should().NotContain("Revisa la fecha de fin");
        Boton(cut, "registrar").HasAttribute("disabled").Should().BeTrue();
    }

    [Fact]
    public async Task Un_duplicado_que_la_relectura_no_ensena_bloquea_registrar_hasta_volver_a_abrir()
    {
        Contrato(requisitos: Requisito("Permiso de trabajos en caliente"));
        _mediador.RespuestaMarcar = Result.Fallo<Guid>(NoAplicaRequisitoErrores.Duplicado);
        var cut = Panel();
        Boton(cut, "marcar").Click();
        await RellenarAsync(cut, _acta.DocumentoId);

        Boton(cut, "registrar").Click();

        await cut.WaitForAssertionAsync(() => cut.FindAll("[data-pieza=error-no-aplica]").Should().ContainSingle());
        Boton(cut, "registrar").HasAttribute("disabled").Should().BeTrue("guardar otra vez chocaría con lo que ya hay");
        cut.Find("textarea").Input("Otro motivo");
        Boton(cut, "registrar").HasAttribute("disabled").Should().BeTrue("cambiar un campo no resuelve el choque");
    }

    [Fact]
    public async Task Un_rechazo_de_la_regla_se_dice_sin_jerga_y_se_corrige_en_la_misma_fila()
    {
        const string mensajeDelDominio = "D-23: vigenteHasta no puede ser anterior al día de negocio. (Parameter 'vigenteHasta')";
        Contrato(requisitos: Requisito("Permiso de trabajos en caliente"));
        _mediador.RespuestaMarcar = Result.Fallo<Guid>(NoAplicaRequisitoErrores.NoPermitido(mensajeDelDominio));
        var cut = Panel();
        Boton(cut, "marcar").Click();
        await RellenarAsync(cut, _acta.DocumentoId);

        Boton(cut, "registrar").Click();

        await cut.WaitForAssertionAsync(() => cut.Find("[data-pieza=error-no-aplica]").TextContent.Should().Be(
            "No se puede registrar con estos datos. Revisa la fecha de fin y vuelve a intentarlo."));
        cut.Markup.Should().NotContain("vigenteHasta").And.NotContain("D-23");
        Boton(cut, "registrar").HasAttribute("disabled").Should().BeFalse("se corrige cambiando lo escrito, sin volver a abrir");
    }

    [Theory]
    [InlineData(true, false, "El contrato de acceso ya no admite cambios")]
    [InlineData(false, true, "El contrato de acceso ya no admite cambios")]
    [InlineData(false, false, "No tienes permiso para cambiar los requisitos de este contrato de acceso.")]
    public async Task Al_perder_la_posibilidad_de_gestionar_conserva_el_borrador_y_bloquea_el_registro(
        bool soloLectura, bool cerrado, string aviso)
    {
        var requisito = Requisito("Permiso de trabajos en caliente");
        Contrato(requisitos: requisito);
        var cut = Panel();
        Boton(cut, "marcar").Click();
        await RellenarAsync(cut, _acta.DocumentoId);
        Boton(cut, "registrar").HasAttribute("disabled").Should().BeFalse();
        var registrar = cut.FindComponents<Boton>().Single(b => b.FindAll("[data-accion=registrar]").Count == 1).Instance.OnClick;

        if (soloLectura)
            cut.Render(p => p.Add(c => c.SoloLectura, true));
        else
        {
            Contrato(cerrado, requisito);
            _mediador.Respaldos = null;
            cut.Render(p => p.Add(c => c.FechaFin, Hoy.AddDays(1)));
        }

        Boton(cut, "registrar").HasAttribute("disabled").Should().BeTrue();
        cut.Find("[data-pieza=error-no-aplica]").TextContent.Should().Be(aviso);
        cut.FindComponent<CampoTextarea>().Instance.Valor.Should().Contain("La póliza del grupo ya cubre este Centro");
        await cut.InvokeAsync(() => registrar.InvokeAsync());
        _mediador.Enviados.OfType<MarcarNoAplicaRequisitoCommand>().Should().BeEmpty();
    }

    [Fact]
    public async Task Con_el_contrato_cerrado_mientras_se_escribe_lo_dice_y_no_deja_registrar()
    {
        Contrato(requisitos: Requisito("Permiso de trabajos en caliente"));
        _mediador.RespuestaMarcar = Result.Fallo<Guid>(NoAplicaRequisitoErrores.ContratoCerrado);
        var cut = Panel();
        Boton(cut, "marcar").Click();
        await RellenarAsync(cut, _acta.DocumentoId);

        Boton(cut, "registrar").Click();

        await cut.WaitForAssertionAsync(() =>
            cut.Find("[data-pieza=error-no-aplica]").TextContent.Should().Be("El contrato de acceso ya no admite cambios"));
        Boton(cut, "registrar").HasAttribute("disabled").Should().BeTrue();
    }

    [Fact]
    public void Un_error_al_leer_ofrece_reintentar_y_no_pinta_filas()
    {
        _mediador.ErrorAlLeer = new InvalidOperationException("fallo de red");

        var cut = Panel();

        cut.Markup.Should().Contain("No se pudieron cargar los requerimientos").And.Contain("Reintentar").And.NotContain("fallo de red");
        cut.FindAll("table").Should().BeEmpty();
    }

    // ── Permiso y contrato cerrado ───────────────────────────────────────────────────

    [Fact]
    public void Un_rol_sin_escritura_no_ve_ni_marcar_ni_editar()
    {
        Contrato(requisitos: [Requisito("Permiso de trabajos en caliente"),
            Requisito("Póliza de responsabilidad civil", noAplica: NoAplica(_acta.DocumentoId))]);

        var cut = Panel(rol: Roles.Consulta);

        cut.FindAll("tbody button").Should().BeEmpty();
        cut.Find("tbody").TextContent.Should().Contain("No exigido en este contrato", "la lectura sigue a la vista");
    }

    [Fact]
    public void Sin_la_capacidad_de_gestionar_el_servidor_no_da_respaldos_y_no_se_ofrece_marcar_ni_editar()
    {
        _mediador.Respaldos = null;
        Contrato(requisitos: [Requisito("Permiso de trabajos en caliente"),
            Requisito("Póliza de responsabilidad civil", noAplica: NoAplica(_acta.DocumentoId))]);

        var cut = Panel();

        cut.FindAll("tbody button").Should().BeEmpty();
    }

    [Fact]
    public void Con_el_contrato_cerrado_no_se_ofrece_marcar_ni_editar_y_el_respaldo_registrado_sigue_a_la_vista()
    {
        // Como responde el servidor: sin respaldos elegibles (la Query responde nulo con el contrato cerrado).
        _mediador.Respaldos = null;
        Contrato(cerrado: true, requisitos: [Requisito("Permiso de trabajos en caliente"),
            Requisito("Póliza de responsabilidad civil", noAplica: NoAplica(_acta.DocumentoId))]);

        var cut = Panel();

        cut.FindAll("tbody button").Should().BeEmpty();
        cut.Find("tbody").TextContent.Should().Contain("Respaldo: Acta de autorización",
            "el tipo sale del «No aplica» registrado, no de los respaldos elegibles");
    }

    [Fact]
    public void Con_la_ficha_en_solo_lectura_marcar_y_editar_salen_deshabilitados()
    {
        Contrato(requisitos: [Requisito("Permiso de trabajos en caliente"),
            Requisito("Póliza de responsabilidad civil", noAplica: NoAplica(_acta.DocumentoId))]);

        var cut = Panel(soloLectura: true);

        var botones = cut.FindAll("tbody button");
        botones.Should().HaveCount(2).And.OnlyContain(b => b.HasAttribute("disabled"));
        botones.Select(b => b.GetAttribute("title")).Should().OnlyContain(t => t == "El contrato de acceso ya no admite cambios");
    }

    // ── Falsos ───────────────────────────────────────────────────────────────────────

    private sealed class RelojDelPanel : TimeProvider
    {
        public DateOnly Dia { get; set; } = Hoy;
        public override DateTimeOffset GetUtcNow() => new(Dia.ToDateTime(new TimeOnly(10, 0), DateTimeKind.Utc));
    }

    private sealed class MediatorFalso : IMediator
    {
        public List<object> Enviados { get; } = [];
        public RequisitosNoAplicaContratoDto? Lectura { get; set; }
        public IReadOnlyList<RespaldoNoAplicaDto>? Respaldos { get; set; } = [];
        public IReadOnlyList<AsignacionContratoAccesoDto>? Asignaciones { get; set; } = [];
        public Exception? ErrorAlLeer { get; set; }
        public Exception? ErrorAlLeerAsignaciones { get; set; }
        public Exception? ErrorAlMarcar { get; set; }
        public Result RespuestaEditar { get; set; } = Result.Exito();
        public Result<Guid>? RespuestaMarcar { get; set; }

        private Task? _retenida;

        public TaskCompletionSource<T> RetenerSiguiente<T>()
        {
            var respuesta = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            _retenida = respuesta.Task;
            return respuesta;
        }

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Enviados.Add(request);
            if (_retenida is Task<TResponse> retenida)
            {
                _retenida = null;
                return retenida;
            }
            object? respuesta = request switch
            {
                ObtenerRequisitosNoAplicaContratoQuery when ErrorAlLeer is not null => throw ErrorAlLeer,
                ObtenerRequisitosNoAplicaContratoQuery => Lectura,
                ObtenerRespaldosNoAplicaContratoQuery => Respaldos,
                ObtenerAsignacionesContratoAccesoQuery when ErrorAlLeerAsignaciones is not null => throw ErrorAlLeerAsignaciones,
                ObtenerAsignacionesContratoAccesoQuery => Asignaciones,
                MarcarNoAplicaRequisitoCommand when ErrorAlMarcar is not null => throw ErrorAlMarcar,
                MarcarNoAplicaRequisitoCommand => RespuestaMarcar ?? Result.Exito(Guid.NewGuid()),
                EditarNoAplicaRequisitoCommand => RespuestaEditar,
                _ => throw new InvalidOperationException($"Petición inesperada: {request.GetType().Name}"),
            };
            return Task.FromResult((TResponse)respuesta!);
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest
            => throw new NotSupportedException();

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => Task.CompletedTask;
    }
}
