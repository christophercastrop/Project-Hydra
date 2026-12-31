using Bunit;
using CaeManager.Application.Comunicaciones.Commands.AsignarAdjuntosLote;
using CaeManager.Application.Comunicaciones.Commands.DividirAdjuntoPdf;
using CaeManager.Application.Comunicaciones.Commands.FijarDestinoAdjunto;
using CaeManager.Application.Comunicaciones.Queries.PrepararDivisionAdjunto;
using CaeManager.Application.HerramientasPdf;
using CaeManager.Application.Comunicaciones.Commands.ResolverAdjunto;
using CaeManager.Application.Comunicaciones.Queries.ObtenerRepartoAdjuntos;
using CaeManager.Application.Empresas.Queries.ObtenerEmpresasParaSelector;
using CaeManager.Application.TiposDocumento.Queries.ObtenerTiposDocumento;
using CaeManager.Application.Trabajadores.Queries.ObtenerTrabajadoresParaSelector;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Comunicaciones;
using CaeManager.Web.Features.Comunicaciones.Components;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Reflection;

namespace CaeManager.Web.Tests;

/// <summary>
/// El reparto de adjuntos de una conversación (maqueta <c>Adjuntos.dc.html</c>): estado y destino de cada adjunto, fijar el destino,
/// rechazar, descartar, deshacer y asignar por lote. La pantalla no decide quién puede escribir (lo hace el servidor en cada
/// comando): fija aquí que no ofrece lo que el rol no puede hacer y que sus rótulos son los de la maqueta.
/// </summary>
public class RepartoAdjuntosPanelTests : BunitContext
{
    private static readonly Guid Conversacion = Guid.NewGuid();
    private static readonly Guid Marta = Guid.NewGuid();
    private static readonly Guid Pedro = Guid.NewGuid();
    private static readonly Guid EmpresaPropia = Guid.NewGuid();
    private static readonly Guid TipoDniTrabajador = Guid.NewGuid();
    private static readonly Guid TipoSeguroEmpresa = Guid.NewGuid();

    private sealed class Mediador : IMediator
    {
        public List<AdjuntoRepartoDto> Reparto { get; set; } = [];
        public List<object> Enviados { get; } = [];
        public Func<AsignarAdjuntosLoteCommand, Result<IReadOnlyList<ResultadoAsignacionAdjunto>>>? Lote { get; set; }
        public bool RepartoFalla { get; set; }
        /// <summary>Las consultas de selector (Trabajadores, Empresas o tipos) que lanzan al leerse.</summary>
        public HashSet<Type> SelectoresFallan { get; } = [];
        /// <summary>Si se da, la próxima lectura del selector de Trabajadores no responde hasta que el test complete esta tarea.</summary>
        public TaskCompletionSource<IReadOnlyList<TrabajadorSelectorDto>>? RetenerTrabajadores { get; set; }
        public List<TrabajadorSelectorDto> Trabajadores { get; set; } = [new(Marta, "Marta Ruiz", null, null), new(Pedro, "Pedro Gil", null, null)];

        public IEnumerable<T> De<T>() => Enviados.OfType<T>();

        /// <summary>Si se da, el próximo lote queda en vuelo hasta que el test complete esta tarea (después responde como siempre).</summary>
        public TaskCompletionSource? RetenerLote { get; set; }

        /// <summary>Las Empresas gestionadas que alcanza la persona (el selector del reparto): por defecto, una.</summary>
        public List<EmpresaSelectorDto> EmpresasGestionadas { get; set; } = [new(EmpresaPropia, "Obras Norte")];

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Enviados.Add(request);
            if (request is AsignarAdjuntosLoteCommand retenido && RetenerLote is { } espera)
            {
                RetenerLote = null;
                return espera.Task.ContinueWith(
                    _ => (TResponse)(object)(Lote is not null ? Lote(retenido) : Todos(retenido, EstadoAsignacionAdjunto.Asignado)),
                    TaskScheduler.Default);
            }

            if (SelectoresFallan.Contains(request.GetType())) throw new InvalidOperationException("falla el selector");
            if (request is ObtenerTrabajadoresParaSelectorQuery && RetenerTrabajadores is { } retenida)
            {
                // Solo la primera lectura queda en vuelo; las siguientes responden en el acto.
                RetenerTrabajadores = null;
                return (Task<TResponse>)(object)retenida.Task;
            }
            object? respuesta = request switch
            {
                ObtenerRepartoAdjuntosQuery => RepartoFalla ? throw new InvalidOperationException("falla") : Reparto.ToList(),
                ObtenerTrabajadoresParaSelectorQuery => Trabajadores.ToList(),
                ObtenerEmpresasParaSelectorQuery => new List<EmpresaSelectorDto>(EmpresasGestionadas),
                ObtenerTiposDocumentoQuery =>
                    new List<TipoDocumentoListaDto>
                    {
                        new(TipoDniTrabajador, "DNI", null, false, 1, AmbitoAplicacion.Trabajador, default, default,
                            null, null, null, null, false, false, false, default, []),
                        new(TipoSeguroEmpresa, "Seguro de responsabilidad civil", 12, true, 2, AmbitoAplicacion.Empresa, default, default,
                            null, null, null, null, false, false, false, default, [])
                    },
                PrepararDivisionAdjuntoQuery => Preparacion,
                DividirAdjuntoPdfCommand c => Dividir(c),
                FijarDestinoAdjuntoCommand c => Fijar(c),
                ResolverAdjuntoCommand c => Resolver(c),
                AsignarAdjuntosLoteCommand c => Lote is not null ? Lote(c) : Todos(c, EstadoAsignacionAdjunto.Asignado),
                _ => throw new NotSupportedException(request.GetType().Name)
            };
            return Task.FromResult((TResponse)respuesta!);
        }

        /// <summary>
        /// Lo que devuelve PrepararDivisionAdjuntoQuery: un PDF de dos páginas que la detección reconoce entero como un Seguro de la
        /// Empresa gestionada. Solo falta la fecha de emisión, que pone el test.
        /// </summary>
        public Result<PreparacionDivisionPdf> Preparacion { get; set; } = Result.Exito(new PreparacionDivisionPdf(
            2, false, true,
            [new TramoDetectado(1, 2, TipoSeguroEmpresa, "Seguro de responsabilidad civil", ClaseTitular.EmpresaGestionada, EmpresaPropia,
                "Obras Norte", MotivoDeteccion.CifEmpresaGestionada, 1)],
            new CatalogoDivisionPdf(new EmpresaDivisionPdf(EmpresaPropia, "Obras Norte", null), [], [], [],
                [new TipoDocumentoDivisionPdf(TipoSeguroEmpresa, "Seguro de responsabilidad civil", AmbitoAplicacion.Empresa, false, 12, [])])));

        public Func<DividirAdjuntoPdfCommand, Result<IReadOnlyList<ResultadoTramoCreado>>>? Division { get; set; }

        private Result<IReadOnlyList<ResultadoTramoCreado>> Dividir(DividirAdjuntoPdfCommand c)
        {
            if (Division is not null) return Division(c);
            var i = Reparto.FindIndex(a => a.Id == c.AdjuntoId);
            Reparto[i] = Reparto[i] with { Estado = EstadoRepartoAdjunto.Dividido };
            IReadOnlyList<ResultadoTramoCreado> tramos =
                c.Tramos.Select(t => new ResultadoTramoCreado(t.PaginaInicial, t.PaginaFinal, EstadoTramoCreado.Creado, Guid.NewGuid(), null)).ToList();
            return Result.Exito(tramos);
        }

        private Result<Guid> Fijar(FijarDestinoAdjuntoCommand c)
        {
            var i = Reparto.FindIndex(a => a.Id == c.AdjuntoId);
            Reparto[i] = Reparto[i] with { DestinoTrabajadorId = c.TrabajadorId, DestinoEmpresaId = c.EmpresaId, TipoDocumentoId = c.TipoDocumentoId };
            return Result.Exito(c.AdjuntoId);
        }

        private Result<Guid> Resolver(ResolverAdjuntoCommand c)
        {
            var i = Reparto.FindIndex(a => a.Id == c.AdjuntoId);
            Reparto[i] = c.Resolucion switch
            {
                ResolucionAdjunto.Rechazar => Reparto[i] with { Estado = EstadoRepartoAdjunto.Rechazado, MotivoRechazo = c.Motivo },
                ResolucionAdjunto.Descartar => Reparto[i] with { Estado = EstadoRepartoAdjunto.Descartado },
                _ => Reparto[i] with { Estado = EstadoRepartoAdjunto.Pendiente, MotivoRechazo = null }
            };
            return Result.Exito(c.AdjuntoId);
        }

        public Result<IReadOnlyList<ResultadoAsignacionAdjunto>> Todos(AsignarAdjuntosLoteCommand c, EstadoAsignacionAdjunto estado)
        {
            foreach (var a in c.Adjuntos)
            {
                var i = Reparto.FindIndex(x => x.Id == a.AdjuntoId);
                if (estado == EstadoAsignacionAdjunto.Asignado) Reparto[i] = Reparto[i] with { Estado = EstadoRepartoAdjunto.Asignado };
            }

            IReadOnlyList<ResultadoAsignacionAdjunto> resultados =
                c.Adjuntos.Select(a => new ResultadoAsignacionAdjunto(a.AdjuntoId, estado, null, null)).ToList();
            return Result.Exito(resultados);
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            throw new NotSupportedException();

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => Task.CompletedTask;
    }

    private Mediador Preparar(string rol, params AdjuntoRepartoDto[] reparto)
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        this.ConRolDeEscritura(rol);
        Services.AddLocalization();
        var mediador = new Mediador { Reparto = reparto.ToList() };
        Services.AddScoped<IMediator>(_ => mediador);
        Services.AddScoped<ToastService>();
        Services.AddSingleton<ILogger<RepartoAdjuntosPanel>>(_ => NullLogger<RepartoAdjuntosPanel>.Instance);
        Services.AddSingleton<ILogger<PanelRevisionAdjunto>>(_ => NullLogger<PanelRevisionAdjunto>.Instance);
        return mediador;
    }

    private IRenderedComponent<RepartoAdjuntosPanel> Pintar(Action? alCambiar = null) =>
        Render<RepartoAdjuntosPanel>(p => p
            .Add(x => x.ConversacionId, Conversacion)
            .Add(x => x.Recarga, new object())
            .Add(x => x.OnCambiado, EventCallback.Factory.Create(this, () => alCambiar?.Invoke())));

    private static AdjuntoRepartoDto Adj(string nombre, Guid? trabajador = null, Guid? empresa = null, Guid? tipo = null,
        EstadoRepartoAdjunto estado = EstadoRepartoAdjunto.Pendiente, string? motivo = null, LecturaVegaRepartoDto? vega = null) =>
        new(Guid.NewGuid(), Guid.NewGuid(), nombre, "application/pdf", 1234, estado, trabajador, empresa, tipo, motivo, null, null, null, vega);

    private static string Texto(IRenderedComponent<RepartoAdjuntosPanel> cut) => cut.Find(".adjb").TextContent;

    private static IEnumerable<string> Botones(IRenderedComponent<RepartoAdjuntosPanel> cut) =>
        cut.FindAll(".adjb button").Select(b => b.TextContent.Trim());

    private static void EscribirEmision(IRenderedComponent<RepartoAdjuntosPanel> cut, string nombre, string fecha) =>
        cut.Find($"input[aria-label='Fecha de emisión de {nombre}']").Change(fecha);

    // La revisión uno a uno del bloque se abre desde «Elegir» de la fila (el «Revisar todos los adjuntos» del pie abre el visor, PR-A4).
    private static void AbrirUnoAUno(IRenderedComponent<RepartoAdjuntosPanel> cut, string nombre) =>
        cut.Find($"button[aria-label='Elegir destino de {nombre}']").Click();

    // ---------- Dividir un PDF en pantalla (L-41, PR-A5) ----------

    private static IReadOnlyList<string> MenuDeFila(IRenderedComponent<RepartoAdjuntosPanel> cut, string nombre)
    {
        cut.Find($"button[aria-label='Más acciones de {nombre}']").Click();
        return cut.FindAll(".adjb-m button").Select(b => b.TextContent.Trim()).ToList();
    }

    [Theory]
    [InlineData(Roles.GestorCae)]
    [InlineData(Roles.Administrador)]
    public void Un_rol_que_escribe_ve_Dividir_PDF_en_el_menu_de_un_PDF_pendiente(string rol)
    {
        Preparar(rol, Adj("escaneado.pdf"));
        var cut = Pintar();

        cut.WaitForAssertion(() => MenuDeFila(cut, "escaneado.pdf").Should().Contain("Dividir PDF"));
    }

    [Fact]
    public void La_Consulta_no_ve_Dividir_PDF_ni_puede_abrir_el_menu_de_la_fila()
    {
        Preparar(Roles.Consulta, Adj("escaneado.pdf"));
        var cut = Pintar();

        cut.WaitForAssertion(() => cut.FindAll(".adjb-w").Should().HaveCount(1));
        cut.Find("button[aria-label='Más acciones de escaneado.pdf']").HasAttribute("disabled").Should().BeTrue();
        cut.FindAll("button").Should().NotContain(b => b.TextContent.Trim() == "Dividir PDF");
        cut.FindAll("[data-division-edicion]").Should().BeEmpty();
    }

    [Fact]
    public void Dividir_PDF_no_se_ofrece_en_un_adjunto_que_no_es_PDF()
    {
        Preparar(Roles.GestorCae, Adj("foto.png"));
        var cut = Pintar();

        cut.WaitForAssertion(() => MenuDeFila(cut, "foto.png").Should().NotBeEmpty().And.NotContain("Dividir PDF"));
    }

    private static AngleSharp.Dom.IElement BotonDelAsistente(IRenderedComponent<RepartoAdjuntosPanel> cut, string texto) =>
        cut.FindAll("[role='dialog'] button").Single(b => b.TextContent.Trim() == texto);

    private IRenderedComponent<RepartoAdjuntosPanel> AbrirDivision(Mediador mediador, string nombre, Action? alCambiar = null)
    {
        var cut = Pintar(alCambiar);
        cut.WaitForAssertion(() => MenuDeFila(cut, nombre).Should().Contain("Dividir PDF"));
        cut.FindAll(".adjb-m button").Single(b => b.TextContent.Trim() == "Dividir PDF").Click();
        cut.WaitForAssertion(() => cut.Find("[data-division-edicion][data-paso='cortes']").Should().NotBeNull());
        return cut;
    }

    // Del paso Cortes al paso Documentos, donde se asigna cada tramo y está el único primario («Crear N documentos»).
    private static void IrADocumentos(IRenderedComponent<RepartoAdjuntosPanel> cut)
    {
        BotonDelAsistente(cut, "Asignar los documentos").Click();
        cut.WaitForAssertion(() => cut.Find("[data-division-edicion][data-paso='documentos']").Should().NotBeNull());
    }

    private static void CerrarConLaX(IRenderedComponent<RepartoAdjuntosPanel> cut) => cut.Find("[role='dialog'] button.drawer-cerrar").Click();

    [Fact]
    public void Dividir_un_PDF_envia_los_tramos_al_Command_y_al_cerrar_el_resultado_relee_el_reparto_y_avisa_a_la_pagina()
    {
        var adjunto = Adj("escaneado.pdf");
        var mediador = Preparar(Roles.GestorCae, adjunto);
        var modulo = JSInterop.SetupModule("./js/dialogo-foco.js");
        modulo.Mode = JSRuntimeMode.Loose;
        var avisos = 0;
        var cut = AbrirDivision(mediador, "escaneado.pdf", () => avisos++);

        mediador.De<PrepararDivisionAdjuntoQuery>().Should().ContainSingle()
            .Which.Should().Be(new PrepararDivisionAdjuntoQuery(adjunto.Id, EmpresaPropia), "con una sola Empresa gestionada se usa esa");
        cut.Find("[role='dialog']").ClassList.Should().Contain("drawer-panel-ancho", "el asistente es un DrawerFormulario de ancho AnchoDrawer.Ancho, no un Modal");
        cut.Find(".adjb-w").HasAttribute("tabindex").Should().BeFalse("la fila no es enfocable: el foco de respaldo va a un control real (.adjb-nm)");
        IrADocumentos(cut);
        var crear = BotonDelAsistente(cut, "Crear documentos");
        crear.HasAttribute("disabled").Should().BeTrue("falta la fecha de emisión");
        crear.GetAttribute("title").Should().Contain("Hay documentos sin completar", "un primario deshabilitado dice por qué");
        cut.Find("[data-falta]").TextContent.Should().Contain("la fecha de emisión");

        cut.Find("[data-tramo='1-2'] input[data-campo-fecha]").Input("01/10/2026");
        BotonDelAsistente(cut, "Crear 1 documento").Click();

        cut.WaitForAssertion(() => cut.Find("[data-division-resultado] li[data-estado='Creado']").TextContent.Should().Contain("Creado"));
        cut.Find("[data-division-resultado] a").GetAttribute("aria-label").Should().Be("Abrir documento de Págs. 1-2 (se abre en una pestaña nueva)")
            .And.StartWith(cut.Find("[data-division-resultado] a").TextContent.Trim(), "el nombre accesible empieza por el rótulo visible (WCAG 2.5.3)");
        cut.Find("[data-division-resultado]").GetAttribute("tabindex").Should().Be("-1", "el foco pasa al resultado al crear: el primario ya no está");
        JSInterop.VerifyFocusAsyncInvoke();
        cut.FindAll("[role='dialog'] button").Select(b => b.TextContent.Trim()).Should().NotContain(t => t.StartsWith("Crear"), "en el resultado ya no hay nada que guardar");
        cut.FindAll("[data-resultado-parcial]").Should().BeEmpty("con todo creado no hay nada que no se pueda repetir");
        var enviado = mediador.De<DividirAdjuntoPdfCommand>().Should().ContainSingle().Subject;
        enviado.AdjuntoId.Should().Be(adjunto.Id);
        enviado.EmpresaGestionadaId.Should().Be(EmpresaPropia);
        enviado.Tramos.Should().ContainSingle().Which.Should().Be(new TramoACrear(
            1, 2, ClaseTitular.EmpresaGestionada, EmpresaPropia, TipoSeguroEmpresa, new DateOnly(2026, 10, 1), null, false));
        avisos.Should().Be(0, "hasta cerrar el asistente la página no se entera");

        BotonDelAsistente(cut, "Cerrar").Click();

        cut.WaitForAssertion(() => avisos.Should().Be(1));
        cut.FindAll("[role='dialog']").Should().BeEmpty();
        cut.Find(".adjb").TextContent.Should().Contain("1 dividido");
        mediador.De<ObtenerRepartoAdjuntosQuery>().Count().Should().BeGreaterThan(1, "tras dividir se relee el reparto");
        cut.FindAll(".adjb-mas").Should().BeEmpty("un adjunto dividido ya no tiene «Más acciones»");
        // Un adjunto dividido ya no tiene «Más acciones»: el foco, que se devuelve sobre el reparto releído, cae en el nombre del archivo de su fila.
        cut.WaitForAssertion(() => modulo.Invocations["enfocarSelector"].Select(i => (string)i.Arguments[0]!)
            .Should().Contain(s => s.EndsWith(".adjb-mas")).And.Contain(s => s.EndsWith(" .adjb-nm")));
    }

    [Fact]
    public void Si_ningun_tramo_se_crea_no_se_anuncia_dividido_se_dice_por_que_y_se_vuelve_a_los_documentos()
    {
        var mediador = Preparar(Roles.GestorCae, Adj("escaneado.pdf"));
        mediador.Division = _ => Result.Exito<IReadOnlyList<ResultadoTramoCreado>>(
            [new ResultadoTramoCreado(1, 2, EstadoTramoCreado.Rechazado, null, "El seguro no puede caducar antes de emitirse")]);
        var avisos = 0;
        var cut = AbrirDivision(mediador, "escaneado.pdf", () => avisos++);
        IrADocumentos(cut);
        cut.Find("[data-tramo='1-2'] input[data-campo-fecha]").Input("01/10/2026");

        BotonDelAsistente(cut, "Crear 1 documento").Click();

        cut.WaitForAssertion(() => cut.Find("[role='dialog'] .alerta-formulario").TextContent
            .Should().Contain("No se ha creado ningún documento: el adjunto sigue pendiente."));
        var aviso = cut.Find("[role='dialog'] [data-sin-crear]");
        aviso.QuerySelectorAll("li").Select(li => li.TextContent.Trim()).Should().ContainSingle()
            .Which.Should().Be("Documento 1 · Págs. 1-2 · El seguro no puede caducar antes de emitirse", "un motivo por tramo, con su Documento y sus páginas, sin repetir «No creado»");
        cut.Find("[role='dialog'] .alerta-formulario[role='alert']").TextContent.Trim().Should().Be(
            "No se ha creado ningún documento: el adjunto sigue pendiente. Corrígelos en el paso Documentos.",
            "adónde ir a corregir va en el mensaje que se anuncia, no solo en la lista");
        aviso.TextContent.Should().NotContain("Corrígelos", "la lista no repite lo que ya dice el mensaje");
        cut.FindAll("[data-division-resultado]").Should().BeEmpty("el Command devuelve el adjunto a pendiente: no está dividido");
        cut.Find("[data-division-edicion][data-paso='documentos']").Should().NotBeNull("se vuelve a los documentos para corregirlos");
        BotonDelAsistente(cut, "Crear 1 documento").HasAttribute("disabled").Should().BeFalse("se puede corregir y repetir");
        avisos.Should().Be(0);

        BotonDelAsistente(cut, "Atrás").Click();
        cut.FindAll("[data-sin-crear]").Should().BeEmpty("al cambiar de paso el aviso se retira, como el mensaje de error");
    }

    [Fact]
    public void Si_ningun_tramo_se_crea_desde_el_paso_Cortes_con_Guardar_y_terminar_el_asistente_vuelve_al_paso_Documentos()
    {
        var mediador = Preparar(Roles.GestorCae, Adj("escaneado.pdf"));
        mediador.Division = _ => Result.Exito<IReadOnlyList<ResultadoTramoCreado>>(
            [new ResultadoTramoCreado(1, 2, EstadoTramoCreado.Rechazado, null, null)]);
        var cut = AbrirDivision(mediador, "escaneado.pdf");
        IrADocumentos(cut);
        cut.Find("[data-tramo='1-2'] input[data-campo-fecha]").Input("01/10/2026");
        BotonDelAsistente(cut, "Atrás").Click();
        cut.WaitForAssertion(() => cut.Find("[data-division-edicion][data-paso='cortes']").Should().NotBeNull());

        BotonDelAsistente(cut, "Crear 1 documento").Click();

        cut.WaitForAssertion(() => cut.Find("[data-division-edicion][data-paso='documentos']").Should().NotBeNull(
            "el aviso manda corregir en Documentos: el asistente no se queda en Cortes"));
        cut.Find("[data-sin-crear] li").TextContent.Trim().Should().Be("Documento 1 · Págs. 1-2 · Sin más detalle", "sin detalle no queda un motivo vacío");
    }

    [Fact]
    public void Si_el_unico_motivo_es_el_tamano_el_aviso_manda_al_paso_Cortes_a_cortar_mas()
    {
        var mediador = Preparar(Roles.GestorCae, Adj("escaneado.pdf"));
        mediador.Division = _ => Result.Exito<IReadOnlyList<ResultadoTramoCreado>>(
            [new ResultadoTramoCreado(1, 2, EstadoTramoCreado.DemasiadoGrande, null, null)]);
        var cut = AbrirDivision(mediador, "escaneado.pdf");
        IrADocumentos(cut);
        cut.Find("[data-tramo='1-2'] input[data-campo-fecha]").Input("01/10/2026");

        BotonDelAsistente(cut, "Crear 1 documento").Click();

        cut.WaitForAssertion(() => cut.Find("[data-division-edicion][data-paso='cortes']").Should().NotBeNull(
            "un tramo demasiado grande se arregla con más cortes, no cambiando su asignación"));
        var aviso = cut.Find("[data-sin-crear]");
        aviso.QuerySelector("li")!.TextContent.Trim().Should().Be("Documento 1 · Págs. 1-2 · Supera los 10 MB por documento");
        cut.Find("[role='dialog'] .alerta-formulario[role='alert']").TextContent.Trim().Should().Be(
            "No se ha creado ningún documento: el adjunto sigue pendiente. Añade cortes en el paso Cortes para que ningún documento supere 10 MB.");
        aviso.TextContent.Should().NotContain("Añade cortes");
    }

    [Fact]
    public void El_resumen_del_PDF_distingue_uno_de_varios_documentos()
    {
        var mediador = Preparar(Roles.GestorCae, Adj("escaneado.pdf"));
        var cut = AbrirDivision(mediador, "escaneado.pdf");

        cut.Find(".dv-cab .dv-suave").TextContent.Trim().Should().Be("2 páginas · 1 documento");
        cut.Find("button[aria-label='Dividir tras la página 1']").Click();

        cut.Find(".dv-cab .dv-suave").TextContent.Trim().Should().Be("2 páginas · 2 documentos");
    }

    [Fact]
    public void Un_tramo_no_creado_sin_detalle_dice_No_creado_sin_dos_puntos_en_el_resultado()
    {
        var mediador = Preparar(Roles.GestorCae, Adj("escaneado.pdf"));
        mediador.Preparacion = Result.Exito(new PreparacionDivisionPdf(
            3, false, true,
            [new TramoDetectado(1, 1, TipoSeguroEmpresa, "Seguro de responsabilidad civil", ClaseTitular.EmpresaGestionada, EmpresaPropia,
                    "Obras Norte", MotivoDeteccion.CifEmpresaGestionada, 1),
                new TramoDetectado(2, 3, TipoSeguroEmpresa, "Seguro de responsabilidad civil", ClaseTitular.EmpresaGestionada, EmpresaPropia,
                    "Obras Norte", MotivoDeteccion.CifEmpresaGestionada, 2)],
            new CatalogoDivisionPdf(new EmpresaDivisionPdf(EmpresaPropia, "Obras Norte", null), [], [], [],
                [new TipoDocumentoDivisionPdf(TipoSeguroEmpresa, "Seguro de responsabilidad civil", AmbitoAplicacion.Empresa, false, 12, [])])));
        mediador.Division = _ => Result.Exito<IReadOnlyList<ResultadoTramoCreado>>(
        [
            new ResultadoTramoCreado(1, 1, EstadoTramoCreado.Creado, Guid.NewGuid(), null),
            new ResultadoTramoCreado(2, 3, EstadoTramoCreado.Rechazado, null, null)
        ]);
        var cut = AbrirDivision(mediador, "escaneado.pdf");
        IrADocumentos(cut);
        cut.Find("[data-tramo='1-1'] input[data-campo-fecha]").Input("01/10/2026");
        cut.Find("[data-tramo='2-3'] input[data-campo-fecha]").Input("01/10/2026");

        BotonDelAsistente(cut, "Crear 2 documentos").Click();

        cut.WaitForAssertion(() => cut.Find("[data-division-resultado] li[data-estado='Rechazado']").TextContent.Should().Contain("No creado"));
        cut.Find("[data-division-resultado] li[data-estado='Rechazado'] .dv-falta").TextContent.Trim().Should().Be("No creado");
        cut.Find("[data-division-resultado] [data-resultado-parcial]").TextContent.Trim().Should().Be(
            "Lo que no se ha creado ya no se puede volver a dividir: el archivo completo sigue en el adjunto.",
            "con un resultado parcial el adjunto queda Dividido igualmente: se dice que lo no creado no se puede repetir y dónde sigue el archivo");
    }

    [Fact]
    public void Cambiar_de_Empresa_gestionada_con_lo_editado_pregunta_antes_de_volver_a_leer_el_adjunto()
    {
        var otra = Guid.NewGuid();
        var adjunto = Adj("escaneado.pdf");
        var mediador = Preparar(Roles.GestorCae, adjunto);
        mediador.EmpresasGestionadas = [new(EmpresaPropia, "Obras Norte"), new(otra, "Montajes Sur")];
        var cut = Pintar();
        cut.WaitForAssertion(() => MenuDeFila(cut, "escaneado.pdf").Should().Contain("Dividir PDF"));
        cut.FindAll(".adjb-m button").Single(b => b.TextContent.Trim() == "Dividir PDF").Click();
        cut.WaitForAssertion(() => cut.Find("[role='dialog'] select").Should().NotBeNull());
        cut.Find("[role='dialog'] select").Change(EmpresaPropia.ToString());
        BotonDelAsistente(cut, "Leer el adjunto").Click();
        cut.WaitForAssertion(() => cut.Find("[data-division-edicion][data-paso='cortes']").Should().NotBeNull());
        cut.Find("button[aria-label='Dividir tras la página 1']").Click();
        BotonDelAsistente(cut, "Atrás").Click();

        cut.Find("[role='dialog'] select").Change(otra.ToString());
        BotonDelAsistente(cut, "Leer el adjunto").Click();

        cut.Markup.Should().Contain("¿Cambiar de Empresa gestionada?", "cambiar de Empresa gestionada descarta los cortes marcados");
        cut.Find(".modal-contenido p").TextContent.Should().Be("Se pierden los cortes y las asignaciones hechos para Obras Norte y el adjunto se vuelve a leer para Montajes Sur.");
        mediador.De<PrepararDivisionAdjuntoQuery>().Should().ContainSingle("hasta decidir no se vuelve a leer");
        cut.Find(".modal-contenido").Closest("[role='dialog'].drawer-panel-ancho").Should().BeNull(
            "la pregunta va en Dialogos del kit, fuera del drawer: Escape no vuelve a abrir «¿Descartar cambios?» del propio drawer");
        cut.Find(".modal-contenido").KeyDown(new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs { Key = "Escape" });
        cut.Markup.Should().NotContain("¿Descartar cambios?", "Escape contesta «Seguir editando» y no abre otra pregunta encima")
            .And.NotContain("¿Cambiar de Empresa gestionada?");
        cut.Find("[data-division-edicion][data-paso='cortes']").Should().NotBeNull("seguir editando vuelve a la lectura que había, en el paso Cortes");
        cut.Find("button[aria-label='Dividir tras la página 1']").GetAttribute("data-origen").Should().Be("Usuario", "los cortes marcados siguen ahí");
        cut.Find("[role='dialog'] .drawer-subtitulo").TextContent.Trim().Should().Be("escaneado.pdf · Empresa gestionada: Obras Norte");

        BotonDelAsistente(cut, "Atrás").Click();
        cut.Find("[role='dialog'] select").Change(otra.ToString());
        BotonDelAsistente(cut, "Leer el adjunto").Click();
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Seguir editando").Click();
        cut.Markup.Should().NotContain("¿Cambiar de Empresa gestionada?");

        BotonDelAsistente(cut, "Atrás").Click();
        cut.Find("[role='dialog'] select").Change(otra.ToString());
        BotonDelAsistente(cut, "Leer el adjunto").Click();
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Cambiar de Empresa gestionada").Click();

        cut.WaitForAssertion(() => cut.Find("[data-division-edicion][data-paso='cortes']").Should().NotBeNull());
        cut.Find("[role='dialog'] .drawer-subtitulo").TextContent.Trim().Should().Be("escaneado.pdf · Empresa gestionada: Montajes Sur",
            "con varias Empresas gestionadas el subtítulo dice a cuál se divide");
        mediador.De<PrepararDivisionAdjuntoQuery>().Should().HaveCount(2)
            .And.Contain(new PrepararDivisionAdjuntoQuery(adjunto.Id, otra));
        cut.Find("button[aria-label='Dividir tras la página 1']").HasAttribute("data-origen").Should().BeFalse("el PDF se leyó de nuevo, sin los cortes anteriores");
    }

    [Fact]
    public void Un_error_del_Command_se_muestra_en_el_asistente_y_cancelar_no_relee_ni_avisa()
    {
        var mediador = Preparar(Roles.GestorCae, Adj("escaneado.pdf"));
        mediador.Division = _ => Result.Fallo<IReadOnlyList<ResultadoTramoCreado>>(Error.Crear("Adjunto.YaResuelto", "Este adjunto ya está resuelto."));
        var avisos = 0;
        var cut = AbrirDivision(mediador, "escaneado.pdf", () => avisos++);
        var lecturas = mediador.De<ObtenerRepartoAdjuntosQuery>().Count();
        IrADocumentos(cut);
        cut.Find("[data-tramo='1-2'] input[data-campo-fecha]").Input("01/10/2026");

        BotonDelAsistente(cut, "Crear 1 documento").Click();

        cut.WaitForAssertion(() => cut.Find("[role='dialog'] .alerta-formulario").TextContent.Should().Contain("Este adjunto ya está resuelto."));
        cut.FindAll("[data-division-resultado]").Should().BeEmpty();
        // Con lo escrito sin guardar, salir pregunta antes de descartar; al descartar, ni se relee ni se avisa.
        CerrarConLaX(cut);
        cut.Markup.Should().Contain("¿Descartar cambios?");
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Descartar cambios").Click();
        cut.WaitForAssertion(() => cut.FindAll("[role='dialog']").Should().BeEmpty());
        avisos.Should().Be(0);
        mediador.De<ObtenerRepartoAdjuntosQuery>().Count().Should().Be(lecturas);
        cut.Find(".adjb").TextContent.Should().NotContain("dividido");
    }

    [Fact]
    public void Un_error_al_leer_el_PDF_se_traduce_y_no_deja_crear_nada()
    {
        var mediador = Preparar(Roles.GestorCae, Adj("escaneado.pdf"));
        mediador.Preparacion = Result.Fallo<PreparacionDivisionPdf>(Error.Crear(ErroresDivisorPdf.ConContrasena, "texto interno"));
        var cut = Pintar();
        cut.WaitForAssertion(() => MenuDeFila(cut, "escaneado.pdf").Should().Contain("Dividir PDF"));

        cut.FindAll(".adjb-m button").Single(b => b.TextContent.Trim() == "Dividir PDF").Click();

        cut.WaitForAssertion(() => cut.Find("[role='dialog'] .alerta-formulario").TextContent.Should().Contain("protegido o cifrado").And.NotContain("texto interno"));
        cut.FindAll("[data-division-edicion]").Should().BeEmpty();
        mediador.De<DividirAdjuntoPdfCommand>().Should().BeEmpty();
        cut.FindAll("[role='dialog'] button").Select(b => b.TextContent.Trim()).Should().NotContain("Leer el adjunto de nuevo",
            "un PDF protegido no se arregla leyéndolo otra vez");
        cut.Markup.Should().Contain("Este adjunto no se puede dividir");
    }

    [Fact]
    public void Un_fallo_de_lectura_que_puede_ser_transitorio_ofrece_Leer_el_adjunto_de_nuevo_y_relee()
    {
        var mediador = Preparar(Roles.GestorCae, Adj("escaneado.pdf"));
        var buena = mediador.Preparacion;
        mediador.Preparacion = Result.Fallo<PreparacionDivisionPdf>(Error.Crear("Otro.Fallo", "No se pudo abrir el almacén"));
        var cut = Pintar();
        cut.WaitForAssertion(() => MenuDeFila(cut, "escaneado.pdf").Should().Contain("Dividir PDF"));
        cut.FindAll(".adjb-m button").Single(b => b.TextContent.Trim() == "Dividir PDF").Click();
        cut.WaitForAssertion(() => BotonDelAsistente(cut, "Leer el adjunto de nuevo").Should().NotBeNull());

        mediador.Preparacion = buena;
        BotonDelAsistente(cut, "Leer el adjunto de nuevo").Click();

        cut.WaitForAssertion(() => cut.Find("[data-division-edicion][data-paso='cortes']").Should().NotBeNull());
        mediador.De<PrepararDivisionAdjuntoQuery>().Should().HaveCount(2);
    }

    [Fact]
    public void Cortar_el_PDF_deja_cada_tramo_sin_datos_hasta_completarlos_y_omitir_un_tramo_lo_saca_del_envio()
    {
        var mediador = Preparar(Roles.GestorCae, Adj("escaneado.pdf"));
        var cut = AbrirDivision(mediador, "escaneado.pdf");

        cut.Find("button[aria-label='Dividir tras la página 1']").Click();
        IrADocumentos(cut);

        cut.FindAll("[data-tramo]").Should().HaveCount(2, "un corte tras la página 1 deja dos tramos nuevos, sin la propuesta del PDF entero");
        cut.FindAll("[data-falta]").Should().HaveCount(2);
        BotonDelAsistente(cut, "Crear documentos").HasAttribute("disabled").Should().BeTrue();

        cut.Find("[data-tramo='1-1'] input[type='checkbox'][data-omitir]").Change(true);
        cut.Find("[data-tramo='2-2'] input[type='checkbox'][data-omitir]").Change(true);

        cut.FindAll("[data-falta]").Should().BeEmpty("lo omitido no se reclama");
        BotonDelAsistente(cut, "Crear documentos").HasAttribute("disabled").Should().BeTrue("todo omitido: nada que crear");
        BotonDelAsistente(cut, "Crear documentos").GetAttribute("title").Should().Be(
            "Todos los documentos están marcados «No crear este documento»: desmarca al menos uno para crearlo.",
            "con todo omitido no se pide rellenar campos que están deshabilitados");
        mediador.De<DividirAdjuntoPdfCommand>().Should().BeEmpty();
    }

    [Fact]
    public void Cerrar_el_asistente_sin_haber_editado_nada_no_pregunta_y_devuelve_el_foco_a_Mas_acciones_de_la_fila()
    {
        var mediador = Preparar(Roles.GestorCae, Adj("escaneado.pdf"));
        var modulo = JSInterop.SetupModule("./js/dialogo-foco.js");
        modulo.Mode = JSRuntimeMode.Loose;
        var avisos = 0;
        var cut = AbrirDivision(mediador, "escaneado.pdf", () => avisos++);

        CerrarConLaX(cut);

        cut.WaitForAssertion(() => cut.FindAll("[role='dialog']").Should().BeEmpty("sin cambios no hay nada que descartar"));
        avisos.Should().Be(0);
        cut.WaitForAssertion(() => modulo.Invocations["enfocarSelector"].First()
            .Arguments[0].Should().BeOfType<string>().Which.Should().EndWith(".adjb-mas"));
    }

    [Fact]
    public void Mover_un_corte_y_cerrar_pregunta_antes_de_descartar_y_Seguir_editando_mantiene_el_asistente()
    {
        var mediador = Preparar(Roles.GestorCae, Adj("escaneado.pdf"));
        var cut = AbrirDivision(mediador, "escaneado.pdf");

        cut.Find("button[aria-label='Dividir tras la página 1']").Click();
        CerrarConLaX(cut);

        cut.Markup.Should().Contain("¿Descartar cambios?");
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Seguir editando").Click();
        cut.Find("[data-division-edicion]").Should().NotBeNull("«Seguir editando» no cierra ni pierde los cortes");
        cut.Find("button[aria-label='Dividir tras la página 1']").GetAttribute("data-origen").Should().Be("Usuario");
    }

    [Fact]
    public void El_corte_de_la_persona_y_el_sugerido_por_TALVEG_se_distinguen_por_algo_mas_que_el_tono_y_el_motivo_sale_en_el_distintivo()
    {
        var mediador = Preparar(Roles.GestorCae, Adj("escaneado.pdf"));
        mediador.Preparacion = Result.Exito(new PreparacionDivisionPdf(
            3, false, true,
            [new TramoDetectado(1, 1, TipoSeguroEmpresa, "Seguro de responsabilidad civil", ClaseTitular.EmpresaGestionada, EmpresaPropia,
                    "Obras Norte", MotivoDeteccion.CifEmpresaGestionada, 1),
                new TramoDetectado(2, 3, TipoSeguroEmpresa, "Seguro de responsabilidad civil", ClaseTitular.EmpresaGestionada, EmpresaPropia,
                    "Obras Norte", MotivoDeteccion.CifEmpresaGestionada, 2)],
            new CatalogoDivisionPdf(new EmpresaDivisionPdf(EmpresaPropia, "Obras Norte", null), [], [], [],
                [new TipoDocumentoDivisionPdf(TipoSeguroEmpresa, "Seguro de responsabilidad civil", AmbitoAplicacion.Empresa, false, 12, [])])));
        var cut = AbrirDivision(mediador, "escaneado.pdf");

        var sugerido = cut.Find("button[data-corte='1']");
        sugerido.GetAttribute("data-origen").Should().Be("Sugerido");
        var descripcion = sugerido.GetAttribute("aria-describedby");
        descripcion.Should().NotBeNullOrEmpty("el corte sugerido se describe como tal, no solo se tiñe");
        cut.Find("#" + descripcion).TextContent.Should().Contain("TALVEG sugiere 1 corte", "la leyenda está a la vista, no solo para lectores de pantalla");
        cut.Find("[data-corte-leyenda]").Id.Should().Be(descripcion);
        cut.Find("button[data-corte='2']").HasAttribute("aria-describedby").Should().BeFalse();

        cut.Find("button[data-corte='2']").Click();
        cut.Find("button[data-corte='2']").GetAttribute("data-origen").Should().Be("Usuario");
        cut.Find("button[data-corte='2']").HasAttribute("aria-describedby").Should().BeFalse("el de la persona no lleva la descripción de sugerido");

        BotonDelAsistente(cut, "Confirmar los cortes sugeridos").Click();
        cut.FindAll("button[data-corte]").Select(b => b.GetAttribute("data-origen")).Should().OnlyContain(o => o == "Usuario");
        cut.FindAll("[aria-describedby='dv-corte-sugerido']").Should().BeEmpty();

        cut.Find("button[data-corte='2']").Click();
        cut.Find("button[data-corte='2']").HasAttribute("data-origen").Should().BeFalse("sin corte no hay origen");
        IrADocumentos(cut);
        cut.Find("[data-tramo='2-3'] .dv-sistema").TextContent.Should().Contain("Sugerido por TALVEG · CIF leído en la pág. 2");
    }

    [Fact]
    public void Con_varias_Empresas_gestionadas_el_primer_paso_las_elige_y_Leer_el_adjunto_dice_por_que_no_se_puede_pulsar()
    {
        var otra = Guid.NewGuid();
        var adjunto = Adj("escaneado.pdf");
        var mediador = Preparar(Roles.GestorCae, adjunto);
        mediador.EmpresasGestionadas = [new(EmpresaPropia, "Obras Norte"), new(otra, "Montajes Sur")];
        var cut = Pintar();
        cut.WaitForAssertion(() => MenuDeFila(cut, "escaneado.pdf").Should().Contain("Dividir PDF"));
        cut.FindAll(".adjb-m button").Single(b => b.TextContent.Trim() == "Dividir PDF").Click();

        cut.WaitForAssertion(() => cut.Find("[role='dialog'] select").Should().NotBeNull());
        var leer = BotonDelAsistente(cut, "Leer el adjunto");
        leer.HasAttribute("disabled").Should().BeTrue();
        leer.GetAttribute("title").Should().Contain("Elige la Empresa gestionada");
        mediador.De<PrepararDivisionAdjuntoQuery>().Should().BeEmpty("hasta elegir Empresa gestionada no se lee nada");

        cut.Find("[role='dialog'] select").Change(otra.ToString());
        cut.FindAll("[role='dialog'] button").Select(b => b.GetAttribute("title")).Should().Contain(
            "Lee el adjunto para la Empresa gestionada elegida antes de crear los documentos.",
            "con una Empresa gestionada ya elegida, «Guardar y terminar» no pide elegirla: pide leer");
        BotonDelAsistente(cut, "Leer el adjunto").Click();

        cut.WaitForAssertion(() => cut.Find("[data-division-edicion][data-paso='cortes']").Should().NotBeNull());
        mediador.De<PrepararDivisionAdjuntoQuery>().Should().ContainSingle().Which.Should().Be(new PrepararDivisionAdjuntoQuery(adjunto.Id, otra));
        BotonDelAsistente(cut, "Atrás").Click();
        cut.WaitForAssertion(() => cut.Find("[role='dialog'] select").Should().NotBeNull());
    }

    // Abre el asistente con dos Empresas gestionadas, lee el adjunto para la elegida y deja el tramo listo en el paso Documentos.
    private IRenderedComponent<RepartoAdjuntosPanel> LeerParaYCompletar(Mediador mediador, Guid empresaGestionadaId)
    {
        var cut = Pintar();
        cut.WaitForAssertion(() => MenuDeFila(cut, "escaneado.pdf").Should().Contain("Dividir PDF"));
        cut.FindAll(".adjb-m button").Single(b => b.TextContent.Trim() == "Dividir PDF").Click();
        cut.WaitForAssertion(() => cut.Find("[role='dialog'] select").Should().NotBeNull());
        cut.Find("[role='dialog'] select").Change(empresaGestionadaId.ToString());
        BotonDelAsistente(cut, "Leer el adjunto").Click();
        cut.WaitForAssertion(() => cut.Find("[data-division-edicion][data-paso='cortes']").Should().NotBeNull());
        IrADocumentos(cut);
        cut.Find("[data-tramo='1-2'] input[data-campo-fecha]").Input("01/10/2026");
        return cut;
    }

    [Fact]
    public void Con_otra_Empresa_gestionada_elegida_y_sin_leer_Guardar_y_terminar_no_crea_con_la_lectura_anterior()
    {
        var otra = Guid.NewGuid();
        var mediador = Preparar(Roles.GestorCae, Adj("escaneado.pdf"));
        mediador.EmpresasGestionadas = [new(EmpresaPropia, "Obras Norte"), new(otra, "Montajes Sur")];
        var cut = LeerParaYCompletar(mediador, EmpresaPropia);
        BotonDelAsistente(cut, "Atrás").Click();
        BotonDelAsistente(cut, "Atrás").Click();
        cut.WaitForAssertion(() => cut.Find("[role='dialog'] select").Should().NotBeNull());

        cut.Find("[role='dialog'] select").Change(otra.ToString());

        var crear = BotonDelAsistente(cut, "Crear 1 documento");
        crear.HasAttribute("disabled").Should().BeTrue("los tramos se revisaron con el catálogo de Obras Norte, no con el de Montajes Sur");
        crear.GetAttribute("title").Should().Be("Lee el adjunto para la Empresa gestionada elegida antes de crear los documentos.");
        crear.Click();
        mediador.De<DividirAdjuntoPdfCommand>().Should().BeEmpty("no se crea nada para una Empresa gestionada con la que no se leyó el adjunto");

        cut.Find("[role='dialog'] select").Change("");
        BotonDelAsistente(cut, "Crear 1 documento").GetAttribute("title").Should().Be("Elige la Empresa gestionada para poder leer el adjunto.",
            "sin ninguna elegida, el motivo es el mismo que el de «Leer el adjunto»");

        cut.Find("[role='dialog'] select").Change(EmpresaPropia.ToString());
        BotonDelAsistente(cut, "Crear 1 documento").HasAttribute("disabled").Should().BeFalse("de vuelta a la Empresa gestionada leída se puede crear");
    }

    [Fact]
    public void Con_varias_Empresas_gestionadas_el_Command_recibe_la_Empresa_gestionada_con_la_que_se_leyo_el_adjunto()
    {
        var otra = Guid.NewGuid();
        var adjunto = Adj("escaneado.pdf");
        var mediador = Preparar(Roles.GestorCae, adjunto);
        mediador.EmpresasGestionadas = [new(EmpresaPropia, "Obras Norte"), new(otra, "Montajes Sur")];
        var cut = LeerParaYCompletar(mediador, otra);

        BotonDelAsistente(cut, "Crear 1 documento").Click();

        cut.WaitForAssertion(() => mediador.De<DividirAdjuntoPdfCommand>().Should().ContainSingle()
            .Which.EmpresaGestionadaId.Should().Be(otra, "la Empresa gestionada del catálogo leído, no la primera de la lista"));
        mediador.De<PrepararDivisionAdjuntoQuery>().Should().ContainSingle().Which.EmpresaGestionadaId.Should().Be(otra);
    }

    // Un PDF de tres páginas que la detección reconoce como dos Seguros de la Empresa gestionada (págs. 1 y 2-3).
    private static Result<PreparacionDivisionPdf> DosTramosDetectados() => Result.Exito(new PreparacionDivisionPdf(
        3, false, true,
        [new TramoDetectado(1, 1, TipoSeguroEmpresa, "Seguro de responsabilidad civil", ClaseTitular.EmpresaGestionada, EmpresaPropia,
                "Obras Norte", MotivoDeteccion.CifEmpresaGestionada, 1),
            new TramoDetectado(2, 3, TipoSeguroEmpresa, "Seguro de responsabilidad civil", ClaseTitular.EmpresaGestionada, EmpresaPropia,
                "Obras Norte", MotivoDeteccion.CifEmpresaGestionada, 2)],
        new CatalogoDivisionPdf(new EmpresaDivisionPdf(EmpresaPropia, "Obras Norte", null), [], [], [],
            [new TipoDocumentoDivisionPdf(TipoSeguroEmpresa, "Seguro de responsabilidad civil", AmbitoAplicacion.Empresa, false, 12, [])])));

    // Pulsa el primario del asistente sin pasar por el botón: el kit no invoca OnClick con el botón deshabilitado, así que solo así se
    // prueba la defensa en profundidad de DividirAsync.
    private static Task GuardarSinElBoton(IRenderedComponent<RepartoAdjuntosPanel> cut) =>
        cut.InvokeAsync(() => cut.FindComponent<DrawerFormulario>().Instance.OnGuardar.InvokeAsync());

    [Fact]
    public async Task Un_tramo_a_medias_no_se_descarta_en_silencio_hay_que_completarlo_u_omitirlo_antes_de_crear()
    {
        var mediador = Preparar(Roles.GestorCae, Adj("escaneado.pdf"));
        mediador.Preparacion = DosTramosDetectados();
        var cut = AbrirDivision(mediador, "escaneado.pdf");
        IrADocumentos(cut);
        cut.Find("[data-tramo='1-1'] input[data-campo-fecha]").Input("01/10/2026");

        var crear = BotonDelAsistente(cut, "Crear 1 documento");
        crear.HasAttribute("disabled").Should().BeTrue(
            "con un Documento creado el adjunto queda Dividido: las páginas 2-3 sin completar ya no se podrían volver a dividir");
        crear.GetAttribute("title").Should().Be(
            "Hay documentos sin completar: complétalos o marca «No crear este documento» en cada uno. Las páginas que no se creen ahora no se podrán volver a dividir.");
        cut.Find("[data-tramo='2-3'] [data-falta]").TextContent.Trim().Should().Be(
            "Falta: la fecha de emisión. Complétalo o marca «No crear este documento».");

        await GuardarSinElBoton(cut);
        mediador.De<DividirAdjuntoPdfCommand>().Should().BeEmpty("DividirAsync tampoco envía con un tramo a medias");

        cut.Find("[data-tramo='2-3'] input[type='checkbox'][data-omitir]").Change(true);
        BotonDelAsistente(cut, "Crear 1 documento").HasAttribute("disabled").Should().BeFalse("omitido explícitamente, ya no está a medias");
        BotonDelAsistente(cut, "Crear 1 documento").Click();

        cut.WaitForAssertion(() => mediador.De<DividirAdjuntoPdfCommand>().Should().ContainSingle()
            .Which.Tramos.Should().ContainSingle().Which.PaginaInicial.Should().Be(1));
        cut.WaitForAssertion(() => cut.Find("[data-division-resultado] [data-resultado-parcial]").Should().NotBeNull(
            "las páginas 2-3 omitidas tampoco se pueden volver a dividir: el resultado lo dice aunque el Command creara todo lo enviado"));
    }

    [Fact]
    public void Una_fecha_que_no_es_valida_dice_que_se_corrija_y_no_que_falte_completar_el_documento()
    {
        var mediador = Preparar(Roles.GestorCae, Adj("escaneado.pdf"));
        mediador.Preparacion = DosTramosDetectados();
        var cut = AbrirDivision(mediador, "escaneado.pdf");
        IrADocumentos(cut);
        cut.Find("[data-tramo='1-1'] input[data-campo-fecha]").Input("01/10/2026");

        cut.Find("[data-tramo='2-3'] input[data-campo-fecha]").Input("31/02/2026");

        BotonDelAsistente(cut, "Crear 1 documento").GetAttribute("title").Should().Be(
            "Corrige las fechas que no son válidas antes de crear los documentos.",
            "la persona escribió una fecha: lo que tiene que hacer es corregirla");
    }

    [Fact]
    public async Task Con_otra_Empresa_gestionada_elegida_y_sin_leer_Guardar_sin_el_boton_no_envia_nada_al_Command()
    {
        var otra = Guid.NewGuid();
        var mediador = Preparar(Roles.GestorCae, Adj("escaneado.pdf"));
        mediador.EmpresasGestionadas = [new(EmpresaPropia, "Obras Norte"), new(otra, "Montajes Sur")];
        var cut = LeerParaYCompletar(mediador, EmpresaPropia);
        BotonDelAsistente(cut, "Atrás").Click();
        BotonDelAsistente(cut, "Atrás").Click();
        cut.WaitForAssertion(() => cut.Find("[role='dialog'] select").Should().NotBeNull());
        cut.Find("[role='dialog'] select").Change(otra.ToString());

        await GuardarSinElBoton(cut);

        mediador.De<DividirAdjuntoPdfCommand>().Should().BeEmpty(
            "la pantalla nombra Montajes Sur y los tramos se revisaron con el catálogo de Obras Norte: no se crea en ninguna de las dos");

        // Control: de vuelta a la Empresa gestionada leída, el mismo disparo sí envía, y con ella.
        cut.Find("[role='dialog'] select").Change(EmpresaPropia.ToString());
        await GuardarSinElBoton(cut);
        cut.WaitForAssertion(() => mediador.De<DividirAdjuntoPdfCommand>().Should().ContainSingle()
            .Which.EmpresaGestionadaId.Should().Be(EmpresaPropia));
    }

    [Fact]
    public async Task Si_el_selector_difiere_de_la_Empresa_gestionada_leida_en_otro_paso_tampoco_se_crea()
    {
        var otra = Guid.NewGuid();
        var mediador = Preparar(Roles.GestorCae, Adj("escaneado.pdf"));
        mediador.EmpresasGestionadas = [new(EmpresaPropia, "Obras Norte"), new(otra, "Montajes Sur")];
        var cut = LeerParaYCompletar(mediador, EmpresaPropia);
        // Ningún recorrido de la pantalla deja el selector en otra Empresa gestionada fuera del paso Empresa (salir de él lee otra vez o
        // la devuelve a la leída): se fija a mano en el paso Documentos para probar que la guarda no depende del paso.
        var asistente = cut.FindComponent<DividirAdjuntoPdfModal>().Instance;
        typeof(DividirAdjuntoPdfModal).GetField("_empresaId", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(asistente, otra);
        // Otra fecha y no la misma: CampoFecha solo avisa al asistente (y lo repinta con el motivo nuevo) cuando el valor cambia.
        cut.Find("[data-tramo='1-2'] input[data-campo-fecha]").Input("02/10/2026");

        var crear = BotonDelAsistente(cut, "Crear 1 documento");
        crear.HasAttribute("disabled").Should().BeTrue();
        crear.GetAttribute("title").Should().Be("Lee el adjunto para la Empresa gestionada elegida antes de crear los documentos.");
        await GuardarSinElBoton(cut);
        mediador.De<DividirAdjuntoPdfCommand>().Should().BeEmpty();
    }

    [Fact]
    public async Task Mientras_se_lee_el_adjunto_no_se_envia_nada_al_Command()
    {
        var mediador = Preparar(Roles.GestorCae, Adj("escaneado.pdf"));
        var cut = AbrirDivision(mediador, "escaneado.pdf");
        IrADocumentos(cut);
        cut.Find("[data-tramo='1-2'] input[data-campo-fecha]").Input("01/10/2026");
        // Ningún recorrido de la pantalla deja una lectura en curso con tramos listos (cambiar de Empresa gestionada con lo editado
        // descarta la lectura antes de leer): se fija la lectura en curso a mano para probar la defensa en profundidad.
        var asistente = cut.FindComponent<DividirAdjuntoPdfModal>().Instance;
        typeof(DividirAdjuntoPdfModal).GetField("_leyendo", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(asistente, true);

        await GuardarSinElBoton(cut);

        mediador.De<DividirAdjuntoPdfCommand>().Should().BeEmpty();
    }

    [Fact]
    public void Si_el_Command_rechaza_por_validacion_se_dicen_todos_los_motivos()
    {
        var mediador = Preparar(Roles.GestorCae, Adj("escaneado.pdf"));
        mediador.Division = _ => throw new FluentValidation.ValidationException(
            [new FluentValidation.Results.ValidationFailure("Tramos", "Los tramos se solapan."),
                new FluentValidation.Results.ValidationFailure("Tramos", "Falta la fecha de emisión."),
                new FluentValidation.Results.ValidationFailure("Tramos", "Los tramos se solapan.")]);
        var cut = AbrirDivision(mediador, "escaneado.pdf");
        IrADocumentos(cut);
        cut.Find("[data-tramo='1-2'] input[data-campo-fecha]").Input("01/10/2026");

        BotonDelAsistente(cut, "Crear 1 documento").Click();

        cut.WaitForAssertion(() => cut.Find("[role='dialog'] .alerta-formulario").TextContent.Trim()
            .Should().Be("Los tramos se solapan. Falta la fecha de emisión.", "todos los motivos, sin repetir ninguno"));
    }

    // El selector «Empresa a la que pertenece» es el mismo para Trabajador y Vehículo (las dos ramas del switch lo comparten): se prueban
    // las dos clases de titular que lo muestran, para que una opción vacía que solo valga para una no pase.
    [Theory]
    [InlineData("Trabajador")]
    [InlineData("Vehículo")]
    public void Empresa_a_la_que_pertenece_ofrece_una_opcion_vacia_como_los_selectores_vecinos(string clase)
    {
        var mediador = Preparar(Roles.GestorCae, Adj("escaneado.pdf"));
        var cut = AbrirDivision(mediador, "escaneado.pdf");
        IrADocumentos(cut);
        cut.FindAll("[data-tramo='1-2'] fieldset label").Single(l => l.TextContent.Trim() == clase).QuerySelector("input")!.Change(true);

        var selector = cut.FindAll("[data-tramo='1-2'] select").First(s => s.QuerySelector("option[value='']")?.TextContent.Trim() == "Elige la empresa a la que pertenece");
        selector.QuerySelectorAll("option").Select(o => o.GetAttribute("value")).Should().Equal(
            ["", EmpresaPropia.ToString()], "sin opción vacía el navegador muestra la primera empresa aunque no haya ninguna elegida");
    }

    // ---------- Rótulos y estados de la maqueta ----------

    [Fact]
    public void Muestra_cabecera_estados_y_destino_de_cada_adjunto_con_los_rotulos_de_la_maqueta()
    {
        Preparar(Roles.GestorCae,
            Adj("dni-marta.pdf", trabajador: Marta, tipo: TipoDniTrabajador),
            Adj("sin-tipo.pdf", trabajador: Pedro),
            Adj("suelto.pdf"));

        var cut = Pintar();

        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));
        Texto(cut).Should().Contain("Adjuntos del correo");
        // Con destino y tipo, pero sin fecha de emisión, no está «Listo»: las fechas las escribe una persona.
        Texto(cut).Should().Contain("3 adjuntos: 2 por revisar, 1 sin destino");
        Texto(cut).Should().Contain("Requieren decisión · 3");
        cut.FindAll(".adjb-e").Select(e => e.TextContent.Trim()).Should().BeEquivalentTo("Revisar", "Revisar", "Sin destino");
        Botones(cut).Should().Contain(["Plegar los adjuntos", "Por revisar primero", "Por Trabajador", "Revisar todos los adjuntos"]);
        cut.Find("a[href^='/comunicaciones/adjuntos/']").GetAttribute("target").Should().Be("_blank");
    }

    [Fact]
    public void Con_la_consulta_del_reparto_vacia_no_se_pinta_el_bloque()
    {
        // Solo fija la pantalla: con una lista vacía no inventa nada. Que la consulta salga vacía para el rol Cliente de portal,
        // para un hilo fuera de la Asignación de Cartera o de otro Tenant, y que los comandos lo rechacen, lo prueban
        // RepartoAdjuntosTests (Application) y RepartoAdjuntosBajoRlsTests (integración), no este mediador simulado.
        Preparar(Roles.GestorCae);

        var cut = Pintar();

        cut.FindAll(".adjb").Should().BeEmpty();
    }

    [Fact]
    public void Si_el_reparto_no_se_puede_cargar_se_avisa_en_el_sitio_sin_tumbar_la_pagina()
    {
        var mediador = Preparar(Roles.GestorCae, Adj("a.pdf"));
        mediador.RepartoFalla = true;

        var cut = Pintar();

        cut.WaitForAssertion(() => cut.Find("[role='alert']").TextContent.Should().Contain("No pudimos cargar el reparto de adjuntos"));
        cut.FindAll(".adjb").Should().BeEmpty();

        mediador.RepartoFalla = false;
        cut.Find("[role='alert'] button").Click();

        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));
        cut.FindAll("[role='alert']").Should().BeEmpty();
    }

    [Fact]
    public void Si_falla_la_recarga_tras_asignar_las_filas_viejas_avisan_y_no_admiten_acciones_hasta_releer()
    {
        var listo = Adj("dni-marta.pdf", trabajador: Marta, tipo: TipoDniTrabajador);
        var otro = Adj("suelto.pdf");
        var mediador = Preparar(Roles.GestorCae, listo, otro);
        var cut = Pintar();
        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));
        EscribirEmision(cut, "dni-marta.pdf", "2026-03-01");
        // Un menú «Más» abierto antes del fallo sigue abierto después: sus acciones también deben esperar.
        cut.Find("button[aria-expanded][aria-label*='suelto.pdf']").Click();
        mediador.Lote = c =>
        {
            // El lote asigna, pero la lectura de después ya no responde.
            var resultado = mediador.Todos(c, EstadoAsignacionAdjunto.Asignado);
            mediador.RepartoFalla = true;
            return resultado;
        };

        cut.Find(".adjb-p .adjb-g button").Click();

        cut.WaitForAssertion(() => cut.Find(".adjb [role='alert']").TextContent.Should().Contain("puede estar desactualizado"));
        // La fila vieja sigue a la vista, pero nada se puede tocar: el adjunto ya asignado aparecería como «Listo».
        cut.FindAll(".adjb-e").Should().NotBeEmpty();
        cut.Find(".adjb-p .adjb-g button").HasAttribute("disabled").Should().BeTrue();
        cut.FindAll(".adjb select").Should().NotBeEmpty().And.OnlyContain(s => s.HasAttribute("disabled"));
        cut.FindAll(".adjb input").Should().NotBeEmpty().And.OnlyContain(s => s.HasAttribute("disabled"));
        cut.FindAll(".adjb-p button").Should().OnlyContain(b => b.HasAttribute("disabled"));
        // Elegir, Rechazar, Ignorar y, en un PDF, Dividir PDF (L-41).
        cut.FindAll(".adjb-m button").Should().HaveCount(4).And.OnlyContain(b => b.HasAttribute("disabled"));
        cut.FindAll(".adjb-m button").Single(b => b.TextContent.Trim() == "Ignorar adjunto").Click();
        mediador.De<ResolverAdjuntoCommand>().Should().BeEmpty("ni forzando el clic se actúa sobre filas desfasadas");

        mediador.RepartoFalla = false;
        cut.FindAll(".adjb [role='alert'] button").Single(b => b.TextContent.Trim() == "Reintentar").Click();

        cut.WaitForAssertion(() => cut.FindAll(".adjb [role='alert']").Should().BeEmpty());
        cut.Find("select[aria-label='Destino de suelto.pdf']").HasAttribute("disabled").Should().BeFalse();
        mediador.De<AsignarAdjuntosLoteCommand>().Should().ContainSingle("el bloqueo no reenvía nada");
    }

    public static TheoryData<Type, bool> SelectoresQueFallan => new()
    {
        { typeof(ObtenerTrabajadoresParaSelectorQuery), false },
        { typeof(ObtenerEmpresasParaSelectorQuery), true },
        { typeof(ObtenerTiposDocumentoQuery), false }
    };

    [Theory]
    [MemberData(nameof(SelectoresQueFallan))]
    public void Si_un_selector_no_se_puede_leer_no_se_aprueba_ni_en_lote_ni_uno_a_uno_y_Reintentar_lo_devuelve(Type selector, bool aEmpresa)
    {
        // Con identificadores y fecha, pero sin poder nombrar el destino o el tipo: aprobarlo sería a ciegas.
        var adjunto = aEmpresa
            ? Adj("doc.pdf", empresa: EmpresaPropia, tipo: TipoSeguroEmpresa)
            : Adj("doc.pdf", trabajador: Marta, tipo: TipoDniTrabajador);
        var mediador = Preparar(Roles.GestorCae, adjunto);
        mediador.SelectoresFallan.Add(selector);
        var cut = Pintar();
        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));
        EscribirEmision(cut, "doc.pdf", "2026-03-01");

        cut.Find("[data-selectores='fallo']").TextContent.Should().Contain("No pudimos cargar los nombres");
        cut.Find(".adjb-e").TextContent.Trim().Should().Be("Revisar");
        Texto(cut).Should().Contain("No se puede asignar hasta cargar los nombres del destino y del tipo.").And.NotContain("1 listo");
        cut.Find(".adjb-p .adjb-g button").HasAttribute("disabled").Should().BeTrue("el lote no lleva lo que no se puede nombrar");

        AbrirUnoAUno(cut, "doc.pdf");
        cut.Find(".adjb-uno strong").TextContent.Should().Be("doc.pdf");
        cut.FindAll(".adjb-uno-pie .boton-primario").Single().HasAttribute("disabled").Should().BeTrue("uno a uno tampoco se aprueba");
        mediador.De<AsignarAdjuntosLoteCommand>().Should().BeEmpty();

        mediador.SelectoresFallan.Clear();
        cut.Find("[data-selectores='fallo'] button").Click();

        cut.WaitForAssertion(() => cut.FindAll("[data-selectores]").Should().BeEmpty());
        var asignar = cut.FindAll(".adjb-uno-pie .boton-primario").Single();
        asignar.HasAttribute("disabled").Should().BeFalse("con los nombres a la vista ya se puede aprobar");
        asignar.Click();
        cut.WaitForAssertion(() => mediador.De<AsignarAdjuntosLoteCommand>().Should().ContainSingle());
        mediador.De<AsignarAdjuntosLoteCommand>().Single().Adjuntos.Select(a => a.AdjuntoId).Should().Equal(adjunto.Id);
    }

    [Fact]
    public async Task Una_lectura_de_selectores_que_ya_no_es_la_ultima_no_pisa_los_nombres_aunque_falle_despues()
    {
        var mediador = Preparar(Roles.GestorCae, Adj("doc.pdf", trabajador: Marta, tipo: TipoDniTrabajador));
        var retenida = new TaskCompletionSource<IReadOnlyList<TrabajadorSelectorDto>>();
        mediador.RetenerTrabajadores = retenida;
        var cut = Pintar();
        cut.FindAll(".adjb").Should().BeEmpty("la primera carga sigue esperando al selector de Trabajadores");

        // La página relee el hilo mientras tanto: la segunda carga lee sus propios selectores y pinta la fila.
        cut.Render(p => p.Add(x => x.Recarga, new object()));
        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));
        EscribirEmision(cut, "doc.pdf", "2026-03-01");
        cut.WaitForAssertion(() => cut.Find(".adjb-e").TextContent.Trim().Should().Be("Listo"));

        // La lectura vieja falla al final. Sin la guarda de generación dejaría el aviso y los nombres vacíos sobre filas «Listo».
        await cut.InvokeAsync(() => retenida.SetException(new InvalidOperationException("tarde")));
        // La primera carga siguió tras el fallo: es la que pide las Empresas por segunda vez.
        cut.WaitForAssertion(() => mediador.De<ObtenerEmpresasParaSelectorQuery>().Should().HaveCount(2));
        await cut.InvokeAsync(() => { });

        cut.FindAll("[data-selectores]").Should().BeEmpty();
        Texto(cut).Should().Contain("Marta Ruiz: DNI");
        cut.Find(".adjb-e").TextContent.Trim().Should().Be("Listo");
    }

    [Theory]
    [InlineData(Roles.Consulta, EstadoRepartoAdjunto.Pendiente)]
    [InlineData(Roles.GestorCae, EstadoRepartoAdjunto.Asignado)]
    public void El_aviso_de_selectores_solo_sale_si_hay_algo_que_la_persona_podria_asignar(string rol, EstadoRepartoAdjunto estado)
    {
        var mediador = Preparar(rol, Adj("doc.pdf", trabajador: Marta, tipo: TipoDniTrabajador, estado: estado));
        mediador.SelectoresFallan.Add(typeof(ObtenerTrabajadoresParaSelectorQuery));

        var cut = Pintar();

        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));
        cut.FindAll("[data-selectores]").Should().BeEmpty();
    }

    [Fact]
    public void Un_destino_que_no_esta_en_el_selector_no_queda_listo_y_pide_elegir_uno_de_la_lista()
    {
        // Los selectores se leen bien, pero el destino propuesto no está en la cartera que ofrecen: tampoco se puede nombrar.
        var nuevo = Guid.NewGuid();
        var mediador = Preparar(Roles.GestorCae, Adj("doc.pdf", trabajador: nuevo, tipo: TipoDniTrabajador));
        var cut = Pintar();
        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));
        // Sin fecha, lo que le falta no es la fecha sino un destino que se pueda nombrar: no cuenta entre los que esperan fecha.
        Texto(cut).Should().NotContain("espera su fecha de emisión");
        EscribirEmision(cut, "doc.pdf", "2026-03-01");

        cut.FindAll("[data-selectores='fallo']").Should().BeEmpty("no falló ningún selector: no se dice que no se pudieran cargar");
        cut.Find("[data-selectores='no-identificados']").TextContent.Should().NotContain("No pudimos cargar los nombres");
        cut.Find(".adjb-e").TextContent.Trim().Should().Be("Revisar");
        Texto(cut).Should().Contain("Destino actual").And.Contain("elige uno de la lista para poder asignarlo");
        cut.Find(".adjb-p .adjb-g button").HasAttribute("disabled").Should().BeTrue();

        // El Trabajador entra en la cartera después de abrir el hilo: la recarga siguiente vuelve a leer los selectores y lo nombra.
        mediador.Trabajadores.Add(new(nuevo, "Lucía Mora", null, null));
        cut.Render(p => p.Add(x => x.Recarga, new object()));

        cut.WaitForAssertion(() => cut.Find(".adjb-e").TextContent.Trim().Should().Be("Listo"));
        Texto(cut).Should().Contain("Lucía Mora");
        cut.Find(".adjb-p .adjb-g button").HasAttribute("disabled").Should().BeFalse();
    }

    [Fact]
    public void Un_destino_que_no_esta_en_el_selector_ofrece_Reintentar_que_relee_los_selectores()
    {
        // Las lecturas salieron bien, pero el destino propuesto no aparece: la fila avisa y bloquea, y la persona puede releer las listas.
        var nuevo = Guid.NewGuid();
        var mediador = Preparar(Roles.GestorCae, Adj("doc.pdf", trabajador: nuevo, tipo: TipoDniTrabajador));
        var cut = Pintar();
        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));
        EscribirEmision(cut, "doc.pdf", "2026-03-01");
        cut.Find(".adjb-e").TextContent.Trim().Should().Be("Revisar");
        var lecturas = mediador.De<ObtenerTrabajadoresParaSelectorQuery>().Count();

        mediador.Trabajadores.Add(new(nuevo, "Lucía Mora", null, null));
        cut.Find("[data-selectores='no-identificados'] button").Click();

        cut.WaitForAssertion(() => cut.Find(".adjb-e").TextContent.Trim().Should().Be("Listo"));
        mediador.De<ObtenerTrabajadoresParaSelectorQuery>().Count().Should().BeGreaterThan(lecturas, "Reintentar relee los selectores");
        cut.FindAll("[data-selectores]").Should().BeEmpty();
        Texto(cut).Should().Contain("Lucía Mora");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Un_tipo_de_otra_clase_que_el_destino_no_queda_listo_aunque_exista_en_el_catalogo(bool aEmpresa)
    {
        // Un Trabajador con un tipo de Empresa (o al revés): el tipo existe, pero no es de los que se ofrecen para ese destino.
        var adjunto = aEmpresa
            ? Adj("doc.pdf", empresa: EmpresaPropia, tipo: TipoDniTrabajador)
            : Adj("doc.pdf", trabajador: Marta, tipo: TipoSeguroEmpresa);
        var mediador = Preparar(Roles.GestorCae, adjunto);
        var cut = Pintar();
        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));
        EscribirEmision(cut, "doc.pdf", "2026-03-01");

        cut.Find(".adjb-e").TextContent.Trim().Should().Be("Revisar");
        Texto(cut).Should().Contain("no está entre los que puedes elegir: elige uno de la lista").And.NotContain("1 listo");
        cut.Find(".adjb-p .adjb-g button").HasAttribute("disabled").Should().BeTrue("el lote no lleva un tipo que no es de la clase del destino");
        AbrirUnoAUno(cut, "doc.pdf");
        cut.FindAll(".adjb-uno-pie .boton-primario").Single().HasAttribute("disabled").Should().BeTrue("uno a uno tampoco se aprueba");
        mediador.De<AsignarAdjuntosLoteCommand>().Should().BeEmpty();
        cut.Find("[data-selectores='no-identificados'] button").TextContent.Trim().Should().Be("Reintentar");

        // Elegir un tipo de la clase del destino lo deja listo.
        cut.FindAll(".adjb-uno-cab button").Single(b => b.TextContent.Trim() == "Cerrar").Click();
        cut.Find("select[aria-label='Tipo de documento de doc.pdf']").Change((aEmpresa ? TipoSeguroEmpresa : TipoDniTrabajador).ToString());

        cut.WaitForAssertion(() => cut.Find(".adjb-e").TextContent.Trim().Should().Be("Listo"));
        cut.FindAll("[data-selectores]").Should().BeEmpty();
    }

    // ---------- Por rol ----------

    [Fact]
    public void Con_rol_Consulta_se_ve_el_reparto_con_las_acciones_desactivadas_y_la_nota_de_la_maqueta()
    {
        Preparar(Roles.Consulta,
            Adj("a.pdf", trabajador: Marta, tipo: TipoDniTrabajador),
            Adj("b.pdf"),
            Adj("c.pdf", estado: EstadoRepartoAdjunto.Rechazado, motivo: "No es de esta obra"));

        var cut = Pintar();

        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));
        Texto(cut).Should().Contain("Con el rol Consulta puedes ver el reparto, pero no cambiarlo.");
        cut.FindAll(".adjb select").Should().OnlyContain(s => s.HasAttribute("disabled"));
        cut.FindAll(".adjb input").Should().OnlyContain(s => s.HasAttribute("disabled"));
        foreach (var boton in cut.FindAll(".adjb-a button, .adjb-p button"))
            boton.HasAttribute("disabled").Should().BeTrue($"«{boton.TextContent.Trim()}» no se ofrece a Consulta");
    }

    [Fact]
    public void Con_rol_de_escritura_no_aparece_la_nota_de_solo_consulta_y_las_acciones_estan_activas()
    {
        Preparar(Roles.GestorCae, Adj("b.pdf"));

        var cut = Pintar();

        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));
        Texto(cut).Should().NotContain("Con el rol Consulta");
        cut.Find(".adjb-a button").HasAttribute("disabled").Should().BeFalse();
        cut.Find("select[aria-label='Destino de b.pdf']").HasAttribute("disabled").Should().BeFalse();
    }

    // ---------- Fijar destino y tipo ----------

    [Fact]
    public void Elegir_un_destino_lo_fija_con_el_comando_de_I4_y_la_fila_pasa_a_revisar()
    {
        var adjunto = Adj("suelto.pdf");
        var mediador = Preparar(Roles.GestorCae, adjunto);
        var cut = Pintar();
        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));

        cut.Find("select[aria-label='Destino de suelto.pdf']").Change($"t:{Marta}");

        cut.WaitForAssertion(() => cut.Find(".adjb-e").TextContent.Trim().Should().Be("Revisar"));
        mediador.De<FijarDestinoAdjuntoCommand>().Should().ContainSingle()
            .Which.Should().Be(new FijarDestinoAdjuntoCommand(adjunto.Id, Marta, null, null));
    }

    [Fact]
    public void El_tipo_solo_ofrece_los_del_ambito_del_destino()
    {
        Preparar(Roles.GestorCae, Adj("de-marta.pdf", trabajador: Marta), Adj("de-empresa.pdf", empresa: EmpresaPropia));
        var cut = Pintar();
        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));

        cut.Find("select[aria-label='Tipo de documento de de-marta.pdf'] option[value='" + TipoDniTrabajador + "']").Should().NotBeNull();
        cut.FindAll("select[aria-label='Tipo de documento de de-marta.pdf'] option[value='" + TipoSeguroEmpresa + "']").Should().BeEmpty();
        cut.Find("select[aria-label='Tipo de documento de de-empresa.pdf'] option[value='" + TipoSeguroEmpresa + "']").Should().NotBeNull();
        cut.FindAll("select[aria-label='Tipo de documento de de-empresa.pdf'] option[value='" + TipoDniTrabajador + "']").Should().BeEmpty();
    }

    [Fact]
    public void Cambiar_a_un_destino_de_otro_ambito_quita_el_tipo_que_ya_no_le_corresponde()
    {
        var adjunto = Adj("a.pdf", trabajador: Marta, tipo: TipoDniTrabajador);
        var mediador = Preparar(Roles.GestorCae, adjunto);
        var cut = Pintar();
        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));

        cut.Find("select[aria-label='Destino de a.pdf']").Change($"e:{EmpresaPropia}");

        cut.WaitForAssertion(() => mediador.De<FijarDestinoAdjuntoCommand>().Should().ContainSingle());
        mediador.De<FijarDestinoAdjuntoCommand>().Single().Should().Be(new FijarDestinoAdjuntoCommand(adjunto.Id, null, EmpresaPropia, null));
    }

    [Fact]
    public void Elegir_el_tipo_conserva_el_destino()
    {
        var adjunto = Adj("a.pdf", trabajador: Marta);
        var mediador = Preparar(Roles.GestorCae, adjunto);
        var cut = Pintar();
        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));

        cut.Find("select[aria-label='Tipo de documento de a.pdf']").Change(TipoDniTrabajador.ToString());

        cut.WaitForAssertion(() => mediador.De<FijarDestinoAdjuntoCommand>().Should().ContainSingle());
        mediador.De<FijarDestinoAdjuntoCommand>().Single().Should().Be(new FijarDestinoAdjuntoCommand(adjunto.Id, Marta, null, TipoDniTrabajador));
    }

    // ---------- Rechazar, descartar, deshacer ----------

    [Fact]
    public void Rechazar_pide_el_motivo_y_lo_envia_con_el_comando()
    {
        var adjunto = Adj("a.pdf", trabajador: Marta, tipo: TipoDniTrabajador);
        var mediador = Preparar(Roles.GestorCae, adjunto);
        var cut = Pintar();
        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));

        cut.Find("button[aria-label='Más acciones de a.pdf']").Click();
        cut.FindAll(".adjb-m button").Single(b => b.TextContent.Trim() == "Rechazar documento").Click();
        cut.FindAll(".adjb-m button").Single(b => b.TextContent.Trim() == "Confirmar").HasAttribute("disabled").Should().BeTrue();

        cut.Find("input[aria-label='Motivo del rechazo de a.pdf']").Input("No es de esta obra");
        cut.FindAll(".adjb-m button").Single(b => b.TextContent.Trim() == "Confirmar").Click();

        cut.WaitForAssertion(() => mediador.De<ResolverAdjuntoCommand>().Should().ContainSingle());
        mediador.De<ResolverAdjuntoCommand>().Single().Should()
            .Be(new ResolverAdjuntoCommand(adjunto.Id, ResolucionAdjunto.Rechazar, "No es de esta obra"));
    }

    [Fact]
    public void Descartar_no_pide_motivo()
    {
        var adjunto = Adj("firma.png");
        var mediador = Preparar(Roles.GestorCae, adjunto);
        var cut = Pintar();
        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));

        cut.Find("button[aria-label='Más acciones de firma.png']").Click();
        cut.FindAll(".adjb-m button").Single(b => b.TextContent.Trim() == "Ignorar adjunto").Click();

        cut.WaitForAssertion(() => mediador.De<ResolverAdjuntoCommand>().Should().ContainSingle());
        mediador.De<ResolverAdjuntoCommand>().Single().Should().Be(new ResolverAdjuntoCommand(adjunto.Id, ResolucionAdjunto.Descartar));
    }

    [Fact]
    public void Lo_rechazado_y_lo_descartado_se_ven_en_resueltos_y_Deshacer_los_reabre()
    {
        var rechazado = Adj("a.pdf", estado: EstadoRepartoAdjunto.Rechazado, motivo: "No es de esta obra");
        var mediador = Preparar(Roles.GestorCae, rechazado, Adj("pendiente.pdf"));
        var cut = Pintar();
        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));
        Texto(cut).Should().Contain("1 rechazado").And.Contain("Ver resueltos (1)");

        cut.FindAll(".adjb-hc button").Single(b => b.TextContent.Contains("Ver resueltos")).Click();
        Texto(cut).Should().Contain("Resueltos · 1").And.Contain("No es de esta obra");
        cut.FindAll(".adjb-a button").Single(b => b.TextContent.Trim() == "Deshacer").Click();

        cut.WaitForAssertion(() => mediador.De<ResolverAdjuntoCommand>().Should().ContainSingle());
        mediador.De<ResolverAdjuntoCommand>().Single().Should().Be(new ResolverAdjuntoCommand(rechazado.Id, ResolucionAdjunto.Reabrir));
    }

    [Fact]
    public void Con_todo_resuelto_el_bloque_resume_y_el_detalle_se_abre_con_Ver_detalle()
    {
        Preparar(Roles.GestorCae,
            Adj("a.pdf", estado: EstadoRepartoAdjunto.Asignado),
            Adj("b.pdf", estado: EstadoRepartoAdjunto.Descartado));
        var cut = Pintar();
        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));

        cut.Find(".adjb-r").TextContent.Should().Be("1 asignado, 1 ignorado");
        cut.FindAll(".adjb-w").Should().BeEmpty();
        cut.Find(".adjb-c button").Click();

        cut.FindAll(".adjb-w").Should().HaveCount(2);
        cut.Find(".adjb-c button").TextContent.Trim().Should().Be("Ocultar detalle");
    }

    // ---------- Asignar por lote ----------

    [Fact]
    public void Una_fila_con_destino_y_tipo_pero_sin_fecha_de_emision_no_esta_lista_y_se_explica()
    {
        Preparar(Roles.GestorCae, Adj("dni.pdf", trabajador: Marta, tipo: TipoDniTrabajador));
        var cut = Pintar();
        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));

        cut.Find(".adjb-e").TextContent.Trim().Should().Be("Revisar");
        Texto(cut).Should().Contain("Indica la fecha de emisión para poder asignarlo.");
        Texto(cut).Should().Contain("1 adjunto con destino y tipo espera su fecha de emisión.");
        cut.Find(".adjb-p .adjb-g button").HasAttribute("disabled").Should().BeTrue();
    }

    [Fact]
    public void Con_la_fecha_de_emision_la_fila_esta_lista_y_el_boton_nombra_cuantos_y_a_quien()
    {
        var uno = Adj("dni-marta.pdf", trabajador: Marta, tipo: TipoDniTrabajador);
        var dos = Adj("seguro.pdf", empresa: EmpresaPropia, tipo: TipoSeguroEmpresa);
        Preparar(Roles.GestorCae, uno, dos);
        var cut = Pintar();
        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));

        EscribirEmision(cut, "dni-marta.pdf", "2026-03-01");
        EscribirEmision(cut, "seguro.pdf", "2026-03-02");

        cut.WaitForAssertion(() => cut.FindAll(".adjb-e").Select(e => e.TextContent.Trim()).Should().OnlyContain(t => t == "Listo"));
        var asignar = cut.Find(".adjb-p .adjb-g button");
        asignar.TextContent.Trim().Should().Be("Asignar 2 listos a 1 Trabajador y 1 Empresa");
        asignar.GetAttribute("title").Should().Be("Una sola aprobación. No envía nada al remitente.");
        asignar.HasAttribute("disabled").Should().BeFalse();
        Texto(cut).Should().Contain("Marta Ruiz: DNI").And.Contain("Obras Norte (Empresa): Seguro de responsabilidad civil");
    }

    [Fact]
    public void Asignar_los_listos_envia_el_lote_con_las_fechas_escritas_y_avisa_de_que_no_se_envia_nada()
    {
        var uno = Adj("dni-marta.pdf", trabajador: Marta, tipo: TipoDniTrabajador);
        var dos = Adj("dni-pedro.pdf", trabajador: Pedro, tipo: TipoDniTrabajador);
        var mediador = Preparar(Roles.GestorCae, uno, dos);
        var cambios = 0;
        var cut = Pintar(alCambiar: () => cambios++);
        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));
        EscribirEmision(cut, "dni-marta.pdf", "2026-03-01");
        cut.Find("input[aria-label='Fecha de vencimiento de dni-marta.pdf']").Change("2027-03-01");
        EscribirEmision(cut, "dni-pedro.pdf", "2026-04-01");
        cut.Find("input[aria-label='No caduca: dni-pedro.pdf']").Change(true);

        cut.Find(".adjb-p .adjb-g button").Click();

        cut.WaitForAssertion(() => mediador.De<AsignarAdjuntosLoteCommand>().Should().ContainSingle());
        var lote = mediador.De<AsignarAdjuntosLoteCommand>().Single();
        lote.ConversacionId.Should().Be(Conversacion);
        lote.Adjuntos.Should().BeEquivalentTo(
        [
            // Con el destino y el tipo que se ven en la fila: el servidor los contrasta con la propuesta vigente.
            new AdjuntoAAsignar(uno.Id, TipoDniTrabajador, Marta, null, new DateOnly(2026, 3, 1), new DateOnly(2027, 3, 1), false),
            new AdjuntoAAsignar(dos.Id, TipoDniTrabajador, Pedro, null, new DateOnly(2026, 4, 1), null, true)
        ]);
        cut.WaitForAssertion(() => cambios.Should().Be(1));
        Services.GetRequiredService<ToastService>().Mensajes.Should().Contain(t => t.Mensaje.Contains("2 documentos asignados") && t.Mensaje.Contains("no se envía nada al remitente"));
    }

    [Fact]
    public void Lo_que_el_servidor_no_asigna_se_queda_en_su_fila_con_su_motivo_y_lo_demas_se_asigna()
    {
        var bueno = Adj("bueno.pdf", trabajador: Marta, tipo: TipoDniTrabajador);
        var malo = Adj("malo.pdf", trabajador: Pedro, tipo: TipoDniTrabajador);
        var mediador = Preparar(Roles.GestorCae, bueno, malo);
        mediador.Lote = c =>
        {
            var i = mediador.Reparto.FindIndex(a => a.Id == bueno.Id);
            mediador.Reparto[i] = mediador.Reparto[i] with { Estado = EstadoRepartoAdjunto.Asignado };
            IReadOnlyList<ResultadoAsignacionAdjunto> r =
            [
                new(bueno.Id, EstadoAsignacionAdjunto.Asignado, Guid.NewGuid(), null),
                new(malo.Id, EstadoAsignacionAdjunto.Conflicto, null, "El Trabajador ya tiene un Documento vigente de este tipo.")
            ];
            return Result.Exito(r);
        };
        var cut = Pintar();
        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));
        EscribirEmision(cut, "bueno.pdf", "2026-03-01");
        EscribirEmision(cut, "malo.pdf", "2026-03-01");

        cut.Find(".adjb-p .adjb-g button").Click();

        cut.WaitForAssertion(() => cut.Find($".adjb-w[data-adjunto='{malo.Id}'] [role='alert']").TextContent
            .Should().Contain("ya tiene un Documento vigente"));
        cut.FindAll($".adjb-w[data-adjunto='{bueno.Id}']").Should().BeEmpty("lo asignado sale de la lista en curso");
        Texto(cut).Should().Contain("1 asignado");
    }

    /// <summary>Repetir el lote no resuelve que haya varios Documentos vigentes: la fila deja de contar como lista hasta que cambie el destino o el tipo.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Lo_que_espera_a_que_se_elija_un_Documento_deja_de_estar_listo(bool faltaElegir)
    {
        var adjunto = Adj("varios.pdf", trabajador: Marta, tipo: TipoDniTrabajador);
        var mediador = Preparar(Roles.GestorCae, adjunto);
        mediador.Lote = _ => Result.Exito<IReadOnlyList<ResultadoAsignacionAdjunto>>(
            [new(adjunto.Id, EstadoAsignacionAdjunto.NoAsignado, null, "Hay varios.", FaltaElegirDocumento: faltaElegir)]);
        var cut = Pintar();
        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));
        EscribirEmision(cut, "varios.pdf", "2026-03-01");

        cut.Find(".adjb-p .adjb-g button").Click();
        const string nota = "Este destino tiene varios documentos vigentes de este tipo.";
        cut.WaitForAssertion(() => Texto(cut).Should().Contain(faltaElegir ? nota : "Hay varios."));
        // Cambiar la fecha no lo resuelve: la fila sigue diciendo lo que falta, no que falte una fecha que ya está.
        EscribirEmision(cut, "varios.pdf", "2026-03-02");
        cut.FindAll(".adjb-nota-fila").Select(n => n.TextContent.StartsWith(nota) && n.GetAttribute("role") == "alert").Should().Equal(faltaElegir ? [true] : []);

        var edicion = new EdicionAdjunto { FechaEmision = "2026-03-01" };
        if (faltaElegir) edicion.AnotarFaltaElegir(adjunto);
        ClasificacionReparto.Situacion(adjunto, edicion, nombresConocidos: true)
            .Should().Be(faltaElegir ? SituacionAdjunto.PorRevisar : SituacionAdjunto.Listo);
        ClasificacionReparto.Situacion(adjunto with { DestinoTrabajadorId = Pedro }, edicion, nombresConocidos: true)
            .Should().Be(SituacionAdjunto.Listo, "con otro destino, lo dicho ya no vale");

        cut.FindAll(".adjb-p .adjb-g button").Where(b => !b.HasAttribute("disabled") && b.TextContent.Contains("Asignar"))
            .Should().HaveCount(faltaElegir ? 0 : 1, "el pie solo ofrece asignar lo que está listo");
    }

    [Fact]
    public void El_reparto_muestra_todas_las_filas_por_paginas_y_conserva_la_edicion_al_volver()
    {
        var adjuntos = Enumerable.Range(1, 23).Select(i => Adj($"doc-{i}.pdf", trabajador: Marta, tipo: TipoDniTrabajador)).ToArray();
        Preparar(Roles.GestorCae, adjuntos);
        var cut = Pintar();
        cut.WaitForAssertion(() => cut.FindAll(".adjb-w").Should().HaveCount(20));
        var ids = cut.FindAll(".adjb-w").Select(e => e.GetAttribute("data-adjunto")).ToList();

        cut.Find(".adjb-l button[aria-label='Siguiente']").Click();
        cut.FindAll(".adjb-w").Should().HaveCount(3);
        ids.AddRange(cut.FindAll(".adjb-w").Select(e => e.GetAttribute("data-adjunto")));
        ids.Should().Equal(adjuntos.Select(a => a.Id.ToString()));

        EscribirEmision(cut, "doc-23.pdf", "2026-03-01");
        cut.Find(".adjb-l button[aria-label='Anterior']").Click();
        cut.FindAll(".adjb-w").Should().HaveCount(21, "el adjunto listo ya pertenece a otro grupo");
        cut.Find("input[aria-label='Fecha de emisión de doc-23.pdf']").GetAttribute("value").Should().Be("2026-03-01");
    }

    [Fact]
    public void Mas_de_veinte_listos_se_asignan_en_tandas_de_veinte()
    {
        var adjuntos = Enumerable.Range(1, 25).Select(i => Adj($"doc-{i}.pdf", trabajador: Marta, tipo: TipoDniTrabajador)).ToArray();
        var mediador = Preparar(Roles.GestorCae, adjuntos);
        var cut = Pintar();
        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));
        foreach (var a in adjuntos) EscribirEmision(cut, a.NombreArchivo, "2026-03-01");

        cut.Find(".adjb-p .adjb-g button").Click();

        cut.WaitForAssertion(() => mediador.De<AsignarAdjuntosLoteCommand>().Should().HaveCount(2));
        mediador.De<AsignarAdjuntosLoteCommand>().Select(c => c.Adjuntos.Count).Should().Equal(20, 5);
    }

    [Fact]
    public void Si_una_tanda_falla_tras_asignar_otras_se_cuenta_lo_asignado_y_la_pagina_se_entera()
    {
        var adjuntos = Enumerable.Range(1, 25).Select(i => Adj($"doc-{i}.pdf", trabajador: Marta, tipo: TipoDniTrabajador)).ToArray();
        var mediador = Preparar(Roles.GestorCae, adjuntos);
        var llamadas = 0;
        mediador.Lote = c => ++llamadas == 1
            ? mediador.Todos(c, EstadoAsignacionAdjunto.Asignado)
            : Result.Fallo<IReadOnlyList<ResultadoAsignacionAdjunto>>(Error.Crear("Lote.Falla", "El lote falló."));
        var cambios = 0;
        var cut = Pintar(() => cambios++);
        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));
        foreach (var a in adjuntos) EscribirEmision(cut, a.NombreArchivo, "2026-03-01");

        cut.Find(".adjb-p .adjb-g button").Click();

        cut.WaitForAssertion(() => Services.GetRequiredService<ToastService>().Mensajes
            .Should().Contain(t => t.Mensaje.Contains("20 documentos asignados")));
        cambios.Should().Be(1, "lo asignado por la primera tanda ya existe aunque la segunda falle");
    }

    [Fact]
    public void Si_una_tanda_lanza_tras_asignar_otras_se_cuenta_lo_asignado_una_sola_vez()
    {
        var adjuntos = Enumerable.Range(1, 25).Select(i => Adj($"doc-{i}.pdf", trabajador: Marta, tipo: TipoDniTrabajador)).ToArray();
        var mediador = Preparar(Roles.GestorCae, adjuntos);
        var llamadas = 0;
        mediador.Lote = c => ++llamadas == 1 ? mediador.Todos(c, EstadoAsignacionAdjunto.Asignado) : throw new InvalidOperationException("cae");
        var cambios = 0;
        var cut = Pintar(() => cambios++);
        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));
        foreach (var a in adjuntos) EscribirEmision(cut, a.NombreArchivo, "2026-03-01");

        cut.Find(".adjb-p .adjb-g button").Click();

        cut.WaitForAssertion(() => Services.GetRequiredService<ToastService>().Mensajes
            .Should().Contain(t => t.Mensaje.Contains("20 documentos asignados")));
        Services.GetRequiredService<ToastService>().Mensajes.Count(t => t.Mensaje.Contains("20 documentos asignados")).Should().Be(1);
        cambios.Should().Be(1);
    }

    /// <summary>
    /// La primera tanda asignó y la segunda dice que la Conversación ya no se alcanza: se avisa una sola vez, antes de cualquier otra lectura,
    /// y si el rechazo es concluyente no se pide releer un hilo que ya no hay.
    /// </summary>
    [Theory]
    [InlineData("Conversacion.NoEncontrada", true)]
    [InlineData("Adjunto.NoEncontrado", false)]
    public void Si_una_tanda_pierde_el_acceso_tras_asignar_otras_se_avisa_una_vez_y_antes_de_releer(string codigo, bool concluyente)
    {
        var adjuntos = Enumerable.Range(1, 25).Select(i => Adj($"doc-{i}.pdf", trabajador: Marta, tipo: TipoDniTrabajador)).ToArray();
        var mediador = Preparar(Roles.GestorCae, adjuntos);
        var llamadas = 0;
        mediador.Lote = c => ++llamadas == 1
            ? mediador.Todos(c, EstadoAsignacionAdjunto.Asignado)
            : Result.Fallo<IReadOnlyList<ResultadoAsignacionAdjunto>>(Error.Crear(codigo, "No lo encontramos."));
        var rechazos = new List<(RechazoDeAcceso Rechazo, int LecturasDelReparto)>();
        var cambios = 0;
        var cut = Render<RepartoAdjuntosPanel>(p => p
            .Add(x => x.ConversacionId, Conversacion)
            .Add(x => x.Recarga, new object())
            .Add(x => x.OnCambiado, EventCallback.Factory.Create(this, () => cambios++))
            .Add(x => x.OnAccesoRechazado, EventCallback.Factory.Create<RechazoDeAcceso>(this,
                r => rechazos.Add((r, mediador.De<ObtenerRepartoAdjuntosQuery>().Count())))));
        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));
        foreach (var a in adjuntos) EscribirEmision(cut, a.NombreArchivo, "2026-03-01");
        var lecturas = mediador.De<ObtenerRepartoAdjuntosQuery>().Count();

        cut.Find(".adjb-p .adjb-g button").Click();

        cut.WaitForAssertion(() => rechazos.Should().Equal((new RechazoDeAcceso(Conversacion, concluyente), lecturas)));
        Services.GetRequiredService<ToastService>().Mensajes.Count(t => t.Mensaje.Contains("20 documentos asignados")).Should().Be(1);
        cambios.Should().Be(concluyente ? 0 : 1);
        if (concluyente) mediador.De<ObtenerRepartoAdjuntosQuery>().Should().HaveCount(lecturas);
    }

    [Fact]
    public void Una_cadena_vacia_en_el_selector_quita_el_destino()
    {
        var adjunto = Adj("a.pdf", trabajador: Marta);
        var mediador = Preparar(Roles.GestorCae, adjunto);
        var cut = Pintar();
        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));

        cut.Find("select[aria-label='Destino de a.pdf']").Change("");

        cut.WaitForAssertion(() => mediador.De<FijarDestinoAdjuntoCommand>().Should().ContainSingle()
            .Which.Should().Be(new FijarDestinoAdjuntoCommand(adjunto.Id, null, null, null)));
    }
    [Fact]
    public void Un_adjunto_indeterminado_no_se_pinta_como_un_rechazo_corriente()
    {
        var adjunto = Adj("dudoso.pdf", trabajador: Marta, tipo: TipoDniTrabajador);
        var mediador = Preparar(Roles.GestorCae, adjunto);
        mediador.Lote = c => mediador.Todos(c, EstadoAsignacionAdjunto.Indeterminado);
        var cut = Pintar();
        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));
        EscribirEmision(cut, "dudoso.pdf", "2026-03-01");

        cut.Find(".adjb-p .adjb-g button").Click();

        cut.WaitForAssertion(() => cut.Find($".adjb-w[data-adjunto='{adjunto.Id}'] [role='alert']").TextContent
            .Should().Contain("No se pudo confirmar"));
    }

    [Theory]
    [InlineData(EstadoAsignacionAdjunto.NoAsignado, true)]
    [InlineData(EstadoAsignacionAdjunto.Indeterminado, false)]
    public void Solo_se_afirma_que_no_se_asigno_ninguno_cuando_consta(EstadoAsignacionAdjunto estado, bool seAfirma)
    {
        var adjunto = Adj("dudoso.pdf", trabajador: Marta, tipo: TipoDniTrabajador);
        var mediador = Preparar(Roles.GestorCae, adjunto);
        mediador.Lote = c => mediador.Todos(c, estado);
        var cut = Pintar();
        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));
        EscribirEmision(cut, "dudoso.pdf", "2026-03-01");
        var lecturas = mediador.De<ObtenerRepartoAdjuntosQuery>().Count();

        cut.Find(".adjb-p .adjb-g button").Click();

        // La relectura del reparto llega después del aviso: con ella hecha, el aviso ya se habría mostrado.
        cut.WaitForAssertion(() => mediador.De<ObtenerRepartoAdjuntosQuery>().Count().Should().BeGreaterThan(lecturas));
        Services.GetRequiredService<ToastService>().Mensajes
            .Any(t => t.Mensaje.Contains("No se ha asignado ningún documento")).Should().Be(seAfirma);
    }

    // ---------- Valores del selector de destino ----------

    [Fact]
    public void Las_opciones_de_destino_llevan_el_prefijo_de_su_clase_y_un_valor_ilegible_no_quita_el_destino()
    {
        var adjunto = Adj("a.pdf", trabajador: Marta);
        var mediador = Preparar(Roles.GestorCae, adjunto);
        var cut = Pintar();
        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));
        var select = "select[aria-label='Destino de a.pdf']";

        cut.Find($"{select} option[value='t:{Pedro}']").Should().NotBeNull();
        cut.Find($"{select} option[value='e:{EmpresaPropia}']").Should().NotBeNull();

        cut.Find(select).Change("basura");

        mediador.De<FijarDestinoAdjuntoCommand>().Should().BeEmpty("solo una cadena vacía quita el destino");
    }
    // ---------- Agrupación y uno a uno ----------

    [Fact]
    public void Por_Trabajador_agrupa_los_adjuntos_por_su_destino()
    {
        Preparar(Roles.GestorCae,
            Adj("a.pdf", trabajador: Marta), Adj("b.pdf", trabajador: Marta), Adj("c.pdf", trabajador: Pedro), Adj("d.pdf"));
        var cut = Pintar();
        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));

        cut.FindAll(".adjb-hc button").Single(b => b.TextContent.Trim() == "Por Trabajador").Click();

        var grupos = cut.FindAll("[data-grupo] > span:first-child").Select(g => g.TextContent.Trim()).ToList();
        grupos.Should().Equal("Marta Ruiz · 2", "Pedro Gil · 1", "Sin destino · 1");
    }

    [Fact]
    public void Dos_Trabajadores_homonimos_se_distinguen_en_el_selector_y_no_se_agrupan_juntos()
    {
        var otraMarta = Guid.NewGuid();
        var mediador = Preparar(Roles.GestorCae, Adj("a.pdf", trabajador: Marta), Adj("b.pdf", trabajador: otraMarta));
        mediador.Trabajadores = [new(Marta, "Marta Ruiz", null, "Obras Norte"), new(otraMarta, "Marta Ruiz", null, "Excavaciones Sur")];
        var cut = Pintar();
        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));

        cut.FindAll("select[aria-label='Destino de a.pdf'] option").Select(o => o.TextContent.Trim())
            .Should().Contain(["Marta Ruiz (Obras Norte)", "Marta Ruiz (Excavaciones Sur)"]);
        cut.FindAll(".adjb-hc button").Single(b => b.TextContent.Trim() == "Por Trabajador").Click();
        cut.FindAll("[data-grupo]").Should().HaveCount(2);
    }

    [Fact]
    public void En_uno_a_uno_una_fila_que_el_servidor_no_asigna_no_avanza_a_la_siguiente()
    {
        var primero = Adj("a.pdf", trabajador: Marta);
        var mediador = Preparar(Roles.GestorCae, primero, Adj("b.pdf"));
        mediador.Lote = c => Result.Exito<IReadOnlyList<ResultadoAsignacionAdjunto>>(
            [new(primero.Id, EstadoAsignacionAdjunto.Conflicto, null, "Ya hay un Documento vigente.")]);
        var cut = Pintar();
        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));
        AbrirUnoAUno(cut, "a.pdf");
        cut.Find(".adjb-uno strong").TextContent.Should().Be("a.pdf");
        cut.Find(".adjb-uno select[aria-label='Tipo de documento de a.pdf']").Change(TipoDniTrabajador.ToString());
        cut.Find(".adjb-uno input[aria-label='Fecha de emisión de a.pdf']").Change("2026-03-01");

        cut.FindAll(".adjb-uno-pie .boton-primario").Single().Click();

        cut.WaitForAssertion(() => mediador.De<AsignarAdjuntosLoteCommand>().Should().ContainSingle());
        cut.Find(".adjb-uno strong").TextContent.Should().Be("a.pdf");
    }

    [Fact]
    public void Revisar_uno_a_uno_recorre_los_pendientes_de_decision_y_se_cierra()
    {
        Preparar(Roles.GestorCae, Adj("a.pdf", trabajador: Marta), Adj("b.pdf"));
        var cut = Pintar();
        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));

        AbrirUnoAUno(cut, "a.pdf");

        cut.Find(".adjb-uno strong").TextContent.Should().Be("a.pdf");
        cut.Find(".adjb-uno-titulos .m-d").TextContent.Should().Contain("Adjunto 1 de 2");
        cut.FindAll(".adjb-uno-pie button").Single(b => b.TextContent.Trim() == "Siguiente").Click();
        cut.Find(".adjb-uno strong").TextContent.Should().Be("b.pdf");
        cut.Find(".adjb-uno-cab button").Click();
        cut.FindAll(".adjb-uno").Should().BeEmpty();
        cut.FindAll(".adjb-w").Should().HaveCount(2);
    }

    [Fact]
    public void Con_rol_Consulta_no_se_puede_abrir_el_uno_a_uno_ni_el_visor()
    {
        Preparar(Roles.Consulta, Adj("a.pdf", trabajador: Marta), Adj("b.pdf"));
        var cut = Pintar();
        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));

        // Como el lienzo (`revisarOff: !puedeEscribir||fl.length<2`): con dos adjuntos, lo único que lo desactiva aquí es el rol.
        cut.FindAll(".adjb-p button").Single(b => b.TextContent.Contains("Revisar todos")).HasAttribute("disabled").Should().BeTrue();
        cut.Find("button[aria-label='Elegir destino de a.pdf']").HasAttribute("disabled").Should().BeTrue();
        cut.FindAll(".adjb-uno").Should().BeEmpty();
        cut.FindAll(".vz-ov").Should().BeEmpty();
    }

    [Fact]
    public void Los_listos_pasan_a_su_grupo_sin_esconderse_y_se_pueden_plegar_y_mostrar()
    {
        var listo = Adj("listo.pdf", trabajador: Marta, tipo: TipoDniTrabajador);
        Preparar(Roles.GestorCae, listo, Adj("otro.pdf"));
        var cut = Pintar();
        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));
        EscribirEmision(cut, "listo.pdf", "2026-03-01");
        cut.WaitForAssertion(() => cut.FindAll("[data-grupo]").Should().Contain(g => g.TextContent.Contains("Listos · 1")));

        // Al escribir la emisión la fila cambia de grupo pero sigue a la vista: quien corrige el vencimiento no la pierde.
        cut.FindAll(".adjb-w").Should().HaveCount(2);
        cut.FindAll("[data-grupo] button").Single(b => b.TextContent.Trim() == "Plegar los listos").Click();
        cut.FindAll(".adjb-w").Should().HaveCount(1);
        cut.FindAll("[data-grupo] button").Single(b => b.TextContent.Trim() == "Mostrar los listos").Click();

        cut.FindAll(".adjb-w").Should().HaveCount(2);
    }

    // ---------- Lienzo «Pulida: correo con 8 adjuntos» (2026-11-20): pie, agrupación y estados de cada adjunto ----------

    private static string[] TextosDe(AngleSharp.Dom.IElement contenedor, string selector) =>
        contenedor.QuerySelectorAll(selector).Select(e => e.TextContent.Trim()).ToArray();

    [Fact]
    public void El_pie_no_lleva_primario_y_ofrece_asignar_los_listos_y_revisar_todos_los_adjuntos()
    {
        Preparar(Roles.GestorCae, Adj("dni-marta.pdf", trabajador: Marta, tipo: TipoDniTrabajador), Adj("suelto.pdf"));
        var cut = Pintar();
        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));
        EscribirEmision(cut, "dni-marta.pdf", "2026-03-01");
        cut.WaitForAssertion(() => cut.Find(".adjb-p .adjb-g button").TextContent.Should().Contain("1 listo"));

        // Un solo primario por superficie: el del pie es secundario (el primario es «Asignar documento» de la revisión uno a uno).
        cut.FindAll(".adjb-p .boton-primario").Should().BeEmpty();
        var botones = cut.FindAll(".adjb-p .adjb-g button");
        botones.Select(b => b.TextContent.Trim()).Should().Equal("Asignar 1 listo a 1 Trabajador", "Revisar todos los adjuntos");
        botones.Should().OnlyContain(b => b.ClassList.Contains("boton-secundario") && b.ClassList.Contains("boton-pequeno"));
        botones[0].GetAttribute("title").Should().Be("Una sola aprobación. No envía nada al remitente.");
        botones[1].HasAttribute("disabled").Should().BeFalse("hay dos adjuntos que revisar en el visor");
        cut.Find(".adjb-s").TextContent.Should().Be("Marta Ruiz: DNI");
    }

    [Fact]
    public void Con_un_solo_adjunto_Revisar_todos_los_adjuntos_se_desactiva_y_el_pie_desaparece_al_resolverlo_todo()
    {
        Preparar(Roles.GestorCae, Adj("dni-marta.pdf", trabajador: Marta, tipo: TipoDniTrabajador));
        var cut = Pintar();
        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));
        EscribirEmision(cut, "dni-marta.pdf", "2026-03-01");
        cut.WaitForAssertion(() => cut.Find(".adjb-p .adjb-g button").TextContent.Should().Contain("1 listo"));
        cut.FindAll(".adjb-p .adjb-g button")[1].HasAttribute("disabled").Should().BeTrue();

        cut.Find(".adjb-p .adjb-g button").Click();

        cut.WaitForAssertion(() => cut.FindAll(".adjb-p").Should().BeEmpty());
    }

    [Fact]
    public void Cada_estado_de_adjunto_lleva_su_rotulo_y_su_tono_y_solo_Listo_no_es_neutro()
    {
        Preparar(Roles.GestorCae,
            Adj("listo.pdf", trabajador: Marta, tipo: TipoDniTrabajador),
            Adj("revisar.pdf", trabajador: Pedro),
            Adj("sin.pdf"),
            Adj("asignado.pdf", trabajador: Marta, tipo: TipoDniTrabajador, estado: EstadoRepartoAdjunto.Asignado),
            Adj("rechazado.pdf", estado: EstadoRepartoAdjunto.Rechazado, motivo: "No es de esta obra"),
            Adj("ignorado.pdf", estado: EstadoRepartoAdjunto.Descartado));
        var cut = Pintar();
        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));
        EscribirEmision(cut, "listo.pdf", "2026-03-01");
        cut.WaitForAssertion(() => cut.Find(".adjb-r").TextContent.Should().Contain("1 listo"));
        cut.FindAll(".adjb-hc button").Single(b => b.TextContent.Trim().StartsWith("Ver resueltos")).Click();

        string Tono(string archivo) => cut.FindAll(".adjb-w").Single(w => w.TextContent.Contains(archivo))
            .QuerySelector(".adjb-e")!.ClassList.Single(c => c.StartsWith("badge-") && c != "badge-pequeno");
        string Rotulo(string archivo) => cut.FindAll(".adjb-w").Single(w => w.TextContent.Contains(archivo)).QuerySelector(".adjb-e")!.TextContent.Trim();

        new[] { "listo.pdf", "revisar.pdf", "sin.pdf", "asignado.pdf", "rechazado.pdf", "ignorado.pdf" }.Select(Rotulo)
            .Should().Equal("Listo", "Revisar", "Sin destino", "Asignado", "Rechazado", "Ignorado");
        Tono("listo.pdf").Should().Be("badge-exito");
        new[] { "revisar.pdf", "sin.pdf", "asignado.pdf", "rechazado.pdf", "ignorado.pdf" }.Select(Tono).Should().OnlyContain(t => t == "badge-neutro");
    }

    [Fact]
    public void Un_adjunto_asignado_se_ve_resuelto_con_su_destino_y_sin_acciones()
    {
        Preparar(Roles.GestorCae, Adj("a.pdf", trabajador: Marta, tipo: TipoDniTrabajador), Adj("asignado.pdf", trabajador: Pedro, tipo: TipoDniTrabajador, estado: EstadoRepartoAdjunto.Asignado));
        var cut = Pintar();
        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));
        cut.FindAll(".adjb-hc button").Single(b => b.TextContent.Trim() == "Ver resueltos (1)").Click();

        var fila = cut.FindAll(".adjb-w").Single(w => w.TextContent.Contains("asignado.pdf"));
        fila.QuerySelector(".adjb-e")!.TextContent.Trim().Should().Be("Asignado");
        fila.QuerySelector(".adjb-v")!.TextContent.Trim().Should().Be("Pedro Gil");
        fila.QuerySelectorAll("select, input, button").Should().BeEmpty("lo asignado no se edita ni se reabre desde aquí");
        TextosDe(fila, "a.boton").Should().Equal("Ver adjunto");
    }

    [Fact]
    public void Un_vencimiento_que_ya_paso_se_dice_en_la_fila_y_ofrece_rechazar_sin_cambiar_la_situacion()
    {
        var adjunto = Adj("seguro.pdf", empresa: EmpresaPropia, tipo: TipoSeguroEmpresa);
        var mediador = Preparar(Roles.GestorCae, adjunto);
        var cut = Pintar();
        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));
        EscribirEmision(cut, "seguro.pdf", "2020-01-01");
        cut.FindAll(".adjb-w").Single().QuerySelector("[data-vigencia]").Should().BeNull();

        cut.Find("input[aria-label='Fecha de vencimiento de seguro.pdf']").Change("2020-09-30");

        var vigencia = cut.Find("[data-vigencia='caducado']");
        vigencia.TextContent.Trim().Should().Be("Caducó el 30/09/2020");
        vigencia.ClassList.Should().Contain("adjb-v-mal");
        // Sigue «Listo» y asignable: lo que ya caducó se avisa, no se prohíbe (el reparto no inventa esa regla).
        cut.Find(".adjb-e").TextContent.Trim().Should().Be("Listo");
        cut.Find(".adjb-p .adjb-g button").HasAttribute("disabled").Should().BeFalse();
        var accion = cut.Find(".adjb-a button[aria-label='Rechazar el documento seguro.pdf']");
        accion.TextContent.Trim().Should().Be("Rechazar documento");
        cut.FindAll(".adjb-a button").Select(b => b.TextContent.Trim()).Should().NotContain("Elegir destino");

        accion.Click();

        cut.Find("input[aria-label='Motivo del rechazo de seguro.pdf']").Should().NotBeNull();
        mediador.De<ResolverAdjuntoCommand>().Should().BeEmpty("rechazar pide el motivo antes de enviar nada");
    }

    // ---------- Lectura de Vega (DN-K, D1 a D3) ----------

    // La lectura llega derivada de la guardada, con la misma derivación que usa la consulta: así la frontera del 70 de la lectura se ve
    // también en lo que pinta la pantalla.
    private static LecturaVegaRepartoDto? Vega(bool? esCae, int confianza, Guid? trabajador = null, Guid? empresa = null, Guid? tipo = null,
        string tipoDetectado = "Aptitud médica") =>
        DerivacionLecturaVega.Derivar(LecturaVegaAdjunto.Leida(Guid.NewGuid(), esCae, tipoDetectado, tipo, confianza, trabajador, empresa, "modelo", DateTime.UtcNow));

    private static string[] Distintivos(IRenderedComponent<RepartoAdjuntosPanel> cut) =>
        cut.FindAll("[data-vega]").Select(e => e.TextContent.Trim()).ToArray();

    private static string[] NotasVega(IRenderedComponent<RepartoAdjuntosPanel> cut) =>
        cut.FindAll("[data-vega-nota]").Select(e => e.TextContent.Trim()).ToArray();

    [Theory]
    [InlineData(Roles.GestorCae)]
    [InlineData(Roles.Consulta)]
    public void Sin_lectura_o_con_la_lectura_fallida_el_bloque_es_el_de_antes_de_la_lectura(string rol)
    {
        // Lo que tenía main: rótulos de la maqueta, estados «Revisar» / «Sin destino», una sola acción de fila («Elegir destino») más «Más
        // acciones», conmutadores de agrupación, «Revisar todos los adjuntos» y, para Consulta, todo desactivado. La lectura fallida
        // se deriva a «sin lectura» (Application): aquí llega como null, igual que si no existiera.
        Preparar(rol,
            Adj("dni-marta.pdf", trabajador: Marta, tipo: TipoDniTrabajador),
            Adj("sin-tipo.pdf", trabajador: Pedro, vega: DerivacionLecturaVega.Derivar(LecturaVegaAdjunto.Fallida(Guid.NewGuid(), "vega_error", DateTime.UtcNow))),
            Adj("suelto.pdf"));

        var cut = Pintar();

        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));
        Texto(cut).Should().Contain("3 adjuntos: 2 por revisar, 1 sin destino").And.Contain("Requieren decisión · 3");
        cut.FindAll(".adjb-e").Select(e => e.TextContent.Trim()).Should().BeEquivalentTo("Revisar", "Revisar", "Sin destino");
        Botones(cut).Should().Contain(["Plegar los adjuntos", "Por revisar primero", "Por Trabajador", "Revisar todos los adjuntos", "Elegir destino"]);
        cut.FindAll(".badge-sistema, [data-vega], [data-vega-nota], [data-vega-origen]").Should().BeEmpty();
        Texto(cut).Should().NotContain("Vega").And.NotContain("CAE").And.NotContain("Dudoso");
        if (rol == Roles.Consulta)
            foreach (var boton in cut.FindAll(".adjb-a button, .adjb-p button"))
                boton.HasAttribute("disabled").Should().BeTrue($"«{boton.TextContent.Trim()}» no se ofrece a Consulta");
    }

    [Fact]
    public void No_CAE_con_confianza_de_70_se_marca_clasificado_por_Vega_sin_ofrecer_ninguna_accion_nueva()
    {
        Preparar(Roles.GestorCae, Adj("factura.pdf", vega: Vega(esCae: false, confianza: 70)));

        var cut = Pintar();

        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));
        Distintivos(cut).Should().Equal("No CAE");
        cut.Find("[data-vega='no-cae']").ClassList.Should().NotContain("badge-sistema");
        cut.Find(".badge-sistema[data-vega-origen]").TextContent.Trim().Should().Be("Clasificado por Vega");
        NotasVega(cut).Should().Equal("Vega cree que no es documentación CAE.");
        // Sigue siendo lo que era: sin destino, con «Elegir destino» y sin un botón nuevo.
        cut.Find(".adjb-e").TextContent.Trim().Should().Be("Sin destino");
        cut.FindAll(".adjb-a button").Select(b => b.TextContent.Trim()).Should().Equal("Elegir destino", string.Empty);
    }

    [Fact]
    public void Con_confianza_de_69_el_mismo_adjunto_ya_no_es_No_CAE_sino_dudoso()
    {
        Preparar(Roles.GestorCae, Adj("factura.pdf", vega: Vega(esCae: false, confianza: 69)));

        var cut = Pintar();

        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));
        Distintivos(cut).Should().Equal("Dudoso");
        NotasVega(cut).Should().Equal("Vega no está segura. Elige el Trabajador.");
        Texto(cut).Should().NotContain("No CAE");
    }

    [Fact]
    public void CAE_con_dueno_Trabajador_muestra_la_propuesta_con_el_tipo_del_catalogo_y_el_nombre_del_Trabajador()
    {
        Preparar(Roles.GestorCae, Adj("dni.pdf", vega: Vega(esCae: true, confianza: 90, trabajador: Marta, tipo: TipoDniTrabajador)));

        var cut = Pintar();

        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));
        Distintivos(cut).Should().Equal("CAE");
        cut.Find(".badge-sistema[data-vega-origen]").TextContent.Trim().Should().Be("Clasificado por Vega");
        NotasVega(cut).Should().Equal("Vega propone: tipo DNI · Trabajador Marta Ruiz");
        // Es una propuesta: no se asigna ni se fija nada por sí sola, y no hay acción nueva.
        cut.Find(".adjb-e").TextContent.Trim().Should().Be("Sin destino");
        cut.FindAll(".adjb-a button").Select(b => b.TextContent.Trim()).Should().Equal("Elegir destino", string.Empty);
    }

    [Fact]
    public void CAE_con_dueno_Empresa_y_tipo_libre_de_la_IA_lo_muestra_como_sugerencia_y_no_como_dato_verificado()
    {
        Preparar(Roles.GestorCae, Adj("seguro.pdf", vega: Vega(esCae: true, confianza: 80, empresa: EmpresaPropia, tipoDetectado: "Seguro RC")));

        var cut = Pintar();

        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));
        Distintivos(cut).Should().Equal("CAE");
        NotasVega(cut).Should().Equal("Vega propone: tipo sugerido «Seguro RC» · Empresa Obras Norte");
    }

    [Fact]
    public void CAE_cuyo_dueno_no_esta_entre_los_que_la_pantalla_puede_nombrar_es_dudoso_pide_elegir_y_no_enseña_identificadores()
    {
        // D3: «CAE» solo con un dueño único visible para el usuario. Un dueño que la pantalla no puede nombrar no es visible: la fila
        // pasa a «Dudoso» con «Elige el Trabajador», sin tipo propuesto, sin un «CAE» huérfano y sin el identificador.
        var desconocido = Guid.NewGuid();
        Preparar(Roles.GestorCae,
            Adj("dni.pdf", vega: Vega(esCae: true, confianza: 90, trabajador: desconocido, tipo: TipoDniTrabajador)),
            Adj("seguro.pdf", vega: Vega(esCae: true, confianza: 90, empresa: desconocido, tipoDetectado: "Seguro RC")));

        var cut = Pintar();

        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));
        Distintivos(cut).Should().Equal("Dudoso", "Dudoso");
        NotasVega(cut).Should().Equal("Vega no está segura. Elige el Trabajador.", "Vega no está segura. Elige el Trabajador.");
        Texto(cut).Should().NotContain("Vega propone").And.NotContain("Seguro RC").And.NotContain("Elige a quién va para poder asignarlo");
        cut.Markup.Should().NotContain(desconocido.ToString());
    }

    [Fact]
    public void Un_dueno_de_Vega_ausente_de_los_selectores_los_hace_releer_una_sola_vez_por_conversacion()
    {
        // El dueño que puede llegar a los selectores (un Trabajador dado de alta después de leerlos) se nombra tras una relectura; el que
        // nunca estará en ellos (aquí, una Empresa que no es de la cartera) no hace releerlos en cada carga del hilo.
        var nuevo = Guid.NewGuid();
        var ajena = Guid.NewGuid();
        var mediador = Preparar(Roles.GestorCae,
            Adj("dni.pdf", vega: Vega(esCae: true, confianza: 90, trabajador: nuevo, tipo: TipoDniTrabajador)),
            Adj("seguro.pdf", vega: Vega(esCae: true, confianza: 90, empresa: ajena, tipo: TipoSeguroEmpresa)));
        var cut = Pintar();
        int LecturasSelectores() => mediador.De<ObtenerTrabajadoresParaSelectorQuery>().Count();
        int CargasReparto() => mediador.De<ObtenerRepartoAdjuntosQuery>().Count();
        void Recargar() => cut.Render(p => p.Add(x => x.Recarga, new object()));

        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));
        LecturasSelectores().Should().Be(1);
        Distintivos(cut).Should().Equal("Dudoso", "Dudoso");

        mediador.Trabajadores.Add(new(nuevo, "Lucía Mora", null, null));
        Recargar();
        cut.WaitForAssertion(() => Distintivos(cut).Should().BeEquivalentTo("CAE", "Dudoso"));
        LecturasSelectores().Should().Be(2, "los dueños ausentes en la primera carga hacen releer los selectores una vez");

        Recargar();
        Recargar();
        Recargar();
        cut.WaitForAssertion(() => CargasReparto().Should().Be(5));
        LecturasSelectores().Should().Be(2, "la Empresa que nunca estará en los selectores no los hace releer en cada carga");

        // Un dueño ausente que el hilo no traía antes da una relectura más, y solo una.
        mediador.Reparto.Add(Adj("aptitud.pdf", vega: Vega(esCae: true, confianza: 90, trabajador: Guid.NewGuid(), tipo: TipoDniTrabajador)));
        Recargar();
        Recargar();
        Recargar();
        cut.WaitForAssertion(() => CargasReparto().Should().Be(8));
        LecturasSelectores().Should().Be(3);
    }

    [Theory]
    [InlineData(true, 40, true)]
    [InlineData(true, 95, false)]
    [InlineData(null, 95, false)]
    public void Dudoso_por_confianza_baja_o_sin_dueno_unico_pide_elegir_el_Trabajador_y_no_ofrece_candidatos_por_nombre(
        bool? esCae, int confianza, bool conDuenoGuardado)
    {
        Preparar(Roles.GestorCae, Adj("aptitud.pdf", vega: Vega(esCae, confianza, trabajador: conDuenoGuardado ? Pedro : null, tipo: TipoDniTrabajador)));

        var cut = Pintar();

        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));
        Distintivos(cut).Should().Equal("Dudoso");
        NotasVega(cut).Should().Equal("Vega no está segura. Elige el Trabajador.");
        // La petición de Vega sustituye a la de siempre, no se suma a ella.
        Texto(cut).Should().NotContain("Elige a quién va para poder asignarlo");
        // Ningún nombre de Trabajador ni de Empresa en lo que dice Vega (los desplegables listan toda la cartera, como siempre, sin marcar candidatos).
        var delSistema = string.Concat(cut.FindAll("[data-vega], [data-vega-nota], [data-vega-origen]").Select(e => e.OuterHtml));
        delSistema.Should().NotContain("Marta").And.NotContain("Pedro").And.NotContain("Obras Norte").And.NotContain("DNI").And.NotContain("Aptitud");
        cut.Markup.Should().NotContain("candidato");
        cut.FindAll(".adjb select option[selected]").Should().BeEmpty();
    }

    [Fact]
    public void Dudoso_con_destino_ya_elegido_por_una_persona_conserva_el_distintivo_y_deja_de_pedir_elegir()
    {
        Preparar(Roles.GestorCae, Adj("aptitud.pdf", trabajador: Marta, vega: Vega(esCae: true, confianza: 40)));

        var cut = Pintar();

        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));
        Distintivos(cut).Should().Equal("Dudoso");
        NotasVega(cut).Should().BeEmpty();
    }

    [Theory]
    [InlineData(false, 90)]
    [InlineData(true, 90)]
    public void Un_adjunto_ya_asignado_conserva_el_estado_de_Vega_pero_no_su_propuesta_caducada(bool esCae, int confianza)
    {
        Preparar(Roles.GestorCae,
            Adj("a.pdf", trabajador: Marta, tipo: TipoDniTrabajador),
            Adj("asignado.pdf", trabajador: Pedro, tipo: TipoDniTrabajador, estado: EstadoRepartoAdjunto.Asignado,
                vega: Vega(esCae, confianza, trabajador: esCae ? Marta : null, tipo: TipoDniTrabajador)));
        var cut = Pintar();
        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));
        cut.FindAll(".adjb-hc button").Single(b => b.TextContent.Trim().StartsWith("Ver resueltos")).Click();

        Distintivos(cut).Should().Equal(esCae ? "CAE" : "No CAE");
        NotasVega(cut).Should().BeEmpty();
    }

    [Fact]
    public void Un_CAE_con_dueno_que_la_pantalla_no_puede_nombrar_es_dudoso_tambien_con_destino_o_ya_asignado_y_sin_pedir_elegir()
    {
        // La degradación de D3 no depende de que la fila esté pendiente: con destino ya elegido o ya asignada queda «Dudoso», sin la
        // petición (una persona ya eligió) y sin el identificador del dueño.
        var desconocido = Guid.NewGuid();
        Preparar(Roles.GestorCae,
            Adj("con-destino.pdf", trabajador: Marta, vega: Vega(esCae: true, confianza: 90, trabajador: desconocido, tipo: TipoDniTrabajador)),
            Adj("asignado.pdf", trabajador: Pedro, tipo: TipoDniTrabajador, estado: EstadoRepartoAdjunto.Asignado,
                vega: Vega(esCae: true, confianza: 90, trabajador: desconocido, tipo: TipoDniTrabajador)));
        var cut = Pintar();
        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));
        cut.FindAll(".adjb-hc button").Single(b => b.TextContent.Trim().StartsWith("Ver resueltos")).Click();

        Distintivos(cut).Should().Equal("Dudoso", "Dudoso");
        NotasVega(cut).Should().BeEmpty();
        cut.Markup.Should().NotContain(desconocido.ToString());
    }

    private sealed class RelojFijo(DateTimeOffset ahora) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => ahora;
    }

    [Fact]
    public void El_dia_del_vencimiento_aun_no_esta_caducado_y_el_dia_siguiente_si()
    {
        Preparar(Roles.GestorCae,
            Adj("hoy.pdf", trabajador: Marta, tipo: TipoDniTrabajador), Adj("ayer.pdf", trabajador: Pedro, tipo: TipoDniTrabajador));
        Services.AddSingleton<TimeProvider>(new RelojFijo(new DateTimeOffset(2026, 11, 20, 12, 0, 0, TimeSpan.Zero)));
        var cut = Pintar();
        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));

        cut.Find("input[aria-label='Fecha de vencimiento de hoy.pdf']").Change("2026-11-20");
        cut.Find("input[aria-label='Fecha de vencimiento de ayer.pdf']").Change("2026-11-19");

        cut.FindAll("[data-vigencia='caducado']").Select(e => e.TextContent.Trim()).Should().Equal("Caducó el 19/11/2026");
    }

    [Fact]
    public void Un_vencimiento_pasado_en_un_adjunto_sin_destino_mantiene_Elegir_destino_como_accion_de_fila()
    {
        Preparar(Roles.GestorCae, Adj("suelto.pdf"));
        var cut = Pintar();
        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));

        cut.Find("input[aria-label='Fecha de vencimiento de suelto.pdf']").Change("2020-01-01");

        var acciones = cut.FindAll(".adjb-a button").Select(b => b.TextContent.Trim()).ToArray();
        acciones.Should().Contain("Elegir destino").And.NotContain("Rechazar documento");
    }

    [Fact]
    public void Un_vencimiento_futuro_o_con_No_caduca_no_se_marca_como_caducado()
    {
        Preparar(Roles.GestorCae,
            Adj("futuro.pdf", trabajador: Marta, tipo: TipoDniTrabajador), Adj("eterno.pdf", trabajador: Pedro, tipo: TipoDniTrabajador));
        var cut = Pintar();
        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));

        cut.Find("input[aria-label='Fecha de vencimiento de futuro.pdf']").Change("2099-12-31");
        cut.Find("input[aria-label='Fecha de vencimiento de eterno.pdf']").Change("2020-01-01");
        cut.Find("input[aria-label='No caduca: eterno.pdf']").Change(true);

        cut.FindAll("[data-vigencia]").Should().BeEmpty();
    }

    [Fact]
    public void La_fila_pendiente_lleva_Ver_adjunto_el_menu_de_mas_acciones_y_sus_tres_acciones_con_objeto()
    {
        Preparar(Roles.GestorCae, Adj("suelto.pdf"));
        var cut = Pintar();
        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));
        var fila = cut.Find(".adjb-w");

        var ver = fila.QuerySelector("a[aria-label='Ver adjunto suelto.pdf']")!;
        ver.TextContent.Trim().Should().Be("Ver adjunto");
        ver.GetAttribute("target").Should().Be("_blank");
        ver.GetAttribute("href").Should().StartWith("/comunicaciones/adjuntos/");
        var mas = cut.Find("button[aria-label='Más acciones de suelto.pdf']");
        mas.TextContent.Trim().Should().BeEmpty("es un botón de solo icono");
        mas.QuerySelector("svg").Should().NotBeNull();
        mas.GetAttribute("aria-expanded").Should().Be("false");
        TextosDe(fila, ".adjb-a button").Should().Equal("Elegir destino", "");

        mas.Click();

        cut.Find("button[aria-label='Más acciones de suelto.pdf']").GetAttribute("aria-expanded").Should().Be("true");
        TextosDe(cut.Find(".adjb-m"), "button").Should().Equal("Elegir destino", "Rechazar documento", "Ignorar adjunto", "Dividir PDF");
    }

    [Fact]
    public void Las_cabeceras_de_grupo_y_sus_conmutadores_siguen_el_orden_del_lienzo()
    {
        Preparar(Roles.GestorCae,
            Adj("listo.pdf", trabajador: Marta, tipo: TipoDniTrabajador),
            Adj("suelto.pdf"),
            Adj("hecho.pdf", estado: EstadoRepartoAdjunto.Descartado));
        var cut = Pintar();
        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));
        EscribirEmision(cut, "listo.pdf", "2026-03-01");
        cut.WaitForAssertion(() => cut.FindAll("[data-grupo]").Should().Contain(g => g.TextContent.Contains("Listos · 1")));

        cut.FindAll("[data-grupo] > span:first-child").Select(g => g.TextContent.Trim()).Should().Equal("Requieren decisión · 1", "Listos · 1");
        // Los conmutadores van en la cabecera del primer grupo: agrupar y, solo si hay resueltos, «Ver resueltos (n)».
        TextosDe(cut.FindAll("[data-grupo]")[0], ".adjb-hc button").Should().Equal("Por revisar primero", "Por Trabajador", "Ver resueltos (1)");
        TextosDe(cut.FindAll("[data-grupo]")[1], ".adjb-hc button").Should().Equal("Plegar los listos");
        cut.FindAll(".adjb-hc button").Single(b => b.TextContent.Trim() == "Por revisar primero").GetAttribute("aria-pressed").Should().Be("true");

        cut.FindAll(".adjb-hc button").Single(b => b.TextContent.Trim() == "Ver resueltos (1)").Click();

        cut.FindAll("[data-grupo] > span:first-child").Select(g => g.TextContent.Trim()).Should().Equal("Requieren decisión · 1", "Listos · 1", "Resueltos · 1");
    }

    [Fact]
    public void La_cabecera_pliega_y_muestra_los_adjuntos_con_el_objeto_del_lienzo()
    {
        Preparar(Roles.GestorCae, Adj("suelto.pdf"));
        var cut = Pintar();
        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));
        cut.Find(".adjb-c strong").TextContent.Should().Be("Adjuntos del correo");
        cut.Find(".adjb-r").TextContent.Should().Be("1 adjunto: 1 sin destino");

        cut.Find(".adjb-c button").Click();

        cut.Find(".adjb-c button").TextContent.Trim().Should().Be("Mostrar los adjuntos");
        cut.Find(".adjb-c button").GetAttribute("aria-expanded").Should().Be("false");
        cut.FindAll(".adjb-w").Should().BeEmpty();
        cut.FindAll(".adjb-p").Should().BeEmpty();
    }

    [Fact]
    public void La_revision_uno_a_uno_usa_los_verbos_con_objeto_y_no_el_rechazar_y_reclamar_del_Visor()
    {
        Preparar(Roles.GestorCae, Adj("a.pdf", trabajador: Marta, tipo: TipoDniTrabajador));
        var cut = Pintar();
        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));
        AbrirUnoAUno(cut, "a.pdf");

        var pie = TextosDe(cut.Find(".adjb-uno-pie"), "button");

        pie.Should().Equal("Anterior", "Siguiente", "Rechazar documento", "Ignorar adjunto", "Asignar documento");
        // Un único primario por superficie: en la revisión uno a uno es «Asignar documento» (el pie del bloque no se ve).
        var primarios = cut.FindAll(".adjb .boton-primario");
        primarios.Should().ContainSingle().Which.TextContent.Trim().Should().Be("Asignar documento");
        // Aquí rechazar no reclama nada al remitente: el «Rechazar y reclamar el documento» es del Visor y es otra acción.
        Texto(cut).Should().NotContain("reclamar");
    }

    // ---------- PR-A4 (lienzo Pulida-Bandeja.dc.html:749, 1255 y 1571; Visor-Documento.dc.html:438-449): el reparto y el visor ----------

    private static void AbrirVisor(IRenderedComponent<RepartoAdjuntosPanel> cut) =>
        cut.FindAll(".adjb button").Single(b => b.TextContent.Contains("Revisar todos")).Click();

    // Lo resuelto sale de la lista por defecto (como el lienzo quita la acción pendiente, Pulida-Bandeja.dc.html:1255): «Ver resueltos» lo recupera.
    private static void VerResueltos(IRenderedComponent<RepartoAdjuntosPanel> cut, string recuento)
    {
        cut.WaitForAssertion(() => cut.FindAll(".adjb-hc button").Should().Contain(b => b.TextContent.Contains("Ver resueltos " + recuento)));
        cut.FindAll(".adjb-hc button").First(b => b.TextContent.Contains("Ver resueltos")).Click();
    }

    private static AngleSharp.Dom.IElement BotonDelPanel(IRenderedComponent<RepartoAdjuntosPanel> cut, string texto) =>
        cut.FindAll(".vz-aside button").First(b => b.TextContent.Trim() == texto);

    [Fact]
    public void Revisar_todos_los_adjuntos_abre_el_visor_con_los_adjuntos_del_correo_y_el_panel_de_revision()
    {
        var mediador = Preparar(Roles.GestorCae,
            Adj("a.pdf", trabajador: Marta, tipo: TipoDniTrabajador),
            Adj("b.pdf"),
            Adj("asignado.pdf", trabajador: Pedro, tipo: TipoDniTrabajador, estado: EstadoRepartoAdjunto.Asignado),
            Adj("ignorado.pdf", estado: EstadoRepartoAdjunto.Descartado));
        mediador.Trabajadores = [new(Marta, "Marta Ruiz", null, "Obras Norte"), new(Pedro, "Pedro Gil", null, null)];
        var cut = Pintar();
        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));
        cut.FindAll(".vz-ov").Should().BeEmpty("el visor no está abierto hasta que se pide");

        AbrirVisor(cut);

        cut.Find(".vz-tit-h").TextContent.Should().Be("Revisar los adjuntos del correo");
        cut.Find(".vz-cola-n").TextContent.Trim().Should().Be("Documento 1 de 3", "el ignorado no es un documento que revisar");
        var marcas = cut.FindAll(".vz-marcas button");
        marcas.Should().HaveCount(3);
        marcas[2].ClassList.Should().Contain("vz-marca-asignado", "lo ya asignado se ve en la cola");
        cut.Find(".vz-cola-nombre").TextContent.Should().Be("a.pdf");
        cut.Find("#vz-revision .vz-aside .vz-etq").TextContent.Should().Be("¿Es el documento correcto?");
        cut.Find($"button[data-cand='{Marta}']").TextContent.Should().Contain("Marta Ruiz").And.Contain("Trabajador de Obras Norte");
    }

    [Fact]
    public async Task Asignar_en_el_visor_usa_el_lote_con_la_fecha_de_la_fila_y_el_reparto_se_refresca_y_avisa_a_la_pagina()
    {
        var a = Adj("a.pdf", trabajador: Marta, tipo: TipoDniTrabajador);
        var mediador = Preparar(Roles.GestorCae, a, Adj("b.pdf"));
        var avisos = 0;
        var cut = Pintar(() => avisos++);
        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));
        EscribirEmision(cut, "a.pdf", "2026-03-01");
        var lecturas = mediador.De<ObtenerRepartoAdjuntosQuery>().Count();
        AbrirVisor(cut);

        await cut.Find($"button[data-cand='{Marta}']").ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());
        await BotonDelPanel(cut, "Asignar el documento").ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        cut.WaitForAssertion(() => mediador.De<AsignarAdjuntosLoteCommand>().Should().ContainSingle());
        var lote = mediador.De<AsignarAdjuntosLoteCommand>().Single();
        lote.ConversacionId.Should().Be(Conversacion);
        lote.Adjuntos.Should().ContainSingle().Which.Should().Be(
            new AdjuntoAAsignar(a.Id, TipoDniTrabajador, Marta, null, new DateOnly(2026, 3, 1), null, false));
        mediador.De<FijarDestinoAdjuntoCommand>().Should().BeEmpty("el servidor ya tenía ese destino y ese tipo");

        // El lienzo quita la acción pendiente del adjunto asignado (alRevisado) y la conversación se entera.
        VerResueltos(cut, "(1)");
        cut.Find($"[data-adjunto='{a.Id}']").GetAttribute("data-situacion").Should().Be("Asignado");
        mediador.De<ObtenerRepartoAdjuntosQuery>().Count().Should().BeGreaterThan(lecturas, "el reparto se relee tras asignar en el visor");
        cut.Find(".vz-marcas button").ClassList.Should().Contain("vz-marca-asignado");
        cut.Find(".vz-cola-n").TextContent.Trim().Should().Be("Documento 2 de 2", "al resolver pasa al siguiente pendiente");

        // La página relee el hilo (con el evento de Documento actualizado) al cerrar el visor: releerlo antes desmontaría este panel con el visor dentro.
        avisos.Should().Be(0, "con el visor abierto la página no recarga el hilo");
        cut.Find("button[aria-label='Cerrar el visor']").Click();
        avisos.Should().Be(1, "al cerrar el visor la página relee el hilo, una sola vez");
    }

    [Fact]
    public async Task Rechazar_en_el_visor_manda_el_motivo_y_el_reparto_pasa_el_adjunto_a_rechazado_y_avisa_a_la_pagina()
    {
        var a = Adj("a.pdf", trabajador: Marta, tipo: TipoDniTrabajador);
        var mediador = Preparar(Roles.GestorCae, a, Adj("b.pdf"));
        var avisos = 0;
        var cut = Pintar(() => avisos++);
        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));
        AbrirVisor(cut);

        await BotonDelPanel(cut, "Rechazar documento").ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());
        await cut.Find(".vz-aside textarea").InputAsync(new ChangeEventArgs { Value = "No es de esta obra" });
        await BotonDelPanel(cut, "Rechazar documento").ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        cut.WaitForAssertion(() => mediador.De<ResolverAdjuntoCommand>().Should().ContainSingle());
        mediador.De<ResolverAdjuntoCommand>().Single().Should().Be(new ResolverAdjuntoCommand(a.Id, ResolucionAdjunto.Rechazar, "No es de esta obra"));
        VerResueltos(cut, "(1)");
        cut.Find($"[data-adjunto='{a.Id}']").GetAttribute("data-situacion").Should().Be("Rechazado");
        cut.Find(".vz-marcas button").ClassList.Should().Contain("vz-marca-rechazado");
        avisos.Should().Be(0, "con el visor abierto la página no recarga el hilo");
        cut.Find("button[aria-label='Cerrar el visor']").Click();
        avisos.Should().Be(1, "al cerrar el visor la página relee el hilo (con el evento de Adjunto rechazado), una sola vez");
    }

    [Fact]
    public async Task Dejar_un_adjunto_para_despues_en_el_visor_no_escribe_nada_ni_cambia_el_reparto_como_en_el_lienzo()
    {
        var mediador = Preparar(Roles.GestorCae, Adj("a.pdf", trabajador: Marta, tipo: TipoDniTrabajador), Adj("b.pdf"));
        var avisos = 0;
        var cut = Pintar(() => avisos++);
        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));
        AbrirVisor(cut);
        var lecturas = mediador.De<ObtenerRepartoAdjuntosQuery>().Count();

        await BotonDelPanel(cut, "Dejar el documento para después").ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        // Omitido conserva la acción pendiente (Pulida-Bandeja.dc.html:1255 solo atiende «asignado» y «rechazado»): ni Commands ni relectura ni aviso.
        cut.Find(".vz-cola-n").TextContent.Trim().Should().Be("Documento 2 de 2");
        mediador.De<ResolverAdjuntoCommand>().Should().BeEmpty();
        mediador.De<AsignarAdjuntosLoteCommand>().Should().BeEmpty();
        mediador.De<ObtenerRepartoAdjuntosQuery>().Count().Should().Be(lecturas);
        avisos.Should().Be(0);
        cut.Find("button[aria-label='Cerrar el visor']").Click();
        avisos.Should().Be(0, "cerrar sin haber resuelto nada no recarga el hilo");
    }

    [Fact]
    public async Task Sin_fecha_de_emision_en_la_fila_el_visor_no_ofrece_asignar_y_lo_dice()
    {
        var mediador = Preparar(Roles.GestorCae, Adj("a.pdf", trabajador: Marta, tipo: TipoDniTrabajador), Adj("b.pdf"));
        var cut = Pintar();
        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));
        AbrirVisor(cut);

        await cut.Find($"button[data-cand='{Marta}']").ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());
        var asignar = BotonDelPanel(cut, "Asignar el documento");
        await asignar.ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        asignar.GetAttribute("aria-disabled").Should().Be("true");
        cut.Find(".vz-aside").TextContent.Should().Contain("Falta la fecha de emisión del documento para asignarlo.");
        mediador.De<AsignarAdjuntosLoteCommand>().Should().BeEmpty();
    }

    [Fact]
    public void El_visor_se_abre_en_el_primer_adjunto_por_decidir_y_no_en_uno_ya_resuelto()
    {
        Preparar(Roles.GestorCae,
            Adj("asignado.pdf", trabajador: Marta, tipo: TipoDniTrabajador, estado: EstadoRepartoAdjunto.Asignado),
            Adj("rechazado.pdf", estado: EstadoRepartoAdjunto.Rechazado, motivo: "No es de esta obra"),
            Adj("pendiente.pdf"));
        var cut = Pintar();
        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));

        AbrirVisor(cut);

        cut.Find(".vz-cola-n").TextContent.Trim().Should().Be("Documento 3 de 3");
        cut.Find(".vz-cola-nombre").TextContent.Should().Be("pendiente.pdf");
    }

    [Fact]
    public async Task Si_la_relectura_falla_tras_resolver_en_el_visor_se_cierra_y_el_reparto_queda_bloqueado_con_Reintentar()
    {
        var a = Adj("a.pdf", trabajador: Marta, tipo: TipoDniTrabajador);
        var mediador = Preparar(Roles.GestorCae, a, Adj("b.pdf"));
        var avisos = 0;
        var cut = Pintar(() => avisos++);
        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));
        EscribirEmision(cut, "a.pdf", "2026-03-01");
        AbrirVisor(cut);
        await cut.Find($"button[data-cand='{Marta}']").ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());
        mediador.RepartoFalla = true;

        await BotonDelPanel(cut, "Asignar el documento").ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        cut.WaitForAssertion(() => cut.FindAll(".vz-ov").Should().BeEmpty("sin lectura buena el visor no sigue ofreciendo asignar"));
        mediador.De<AsignarAdjuntosLoteCommand>().Should().ContainSingle();
        Texto(cut).Should().Contain("Reintentar");
        avisos.Should().Be(1, "el lote ya se escribió: la página relee el hilo");
    }

    [Fact]
    public async Task Si_se_cierra_el_visor_con_el_lote_en_vuelo_la_pagina_se_entera_cuando_termina()
    {
        var a = Adj("a.pdf", trabajador: Marta, tipo: TipoDniTrabajador);
        var mediador = Preparar(Roles.GestorCae, a, Adj("b.pdf"));
        var avisos = 0;
        var cut = Pintar(() => avisos++);
        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));
        EscribirEmision(cut, "a.pdf", "2026-03-01");
        AbrirVisor(cut);
        await cut.Find($"button[data-cand='{Marta}']").ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());
        var lote = new TaskCompletionSource();
        mediador.RetenerLote = lote;

        _ = BotonDelPanel(cut, "Asignar el documento").ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());
        cut.WaitForAssertion(() => mediador.De<AsignarAdjuntosLoteCommand>().Should().ContainSingle());
        cut.Find("button[aria-label='Cerrar el visor']").Click();
        cut.FindAll(".vz-ov").Should().BeEmpty();
        avisos.Should().Be(0, "el lote sigue en vuelo: todavía no hay nada que la página deba releer");
        lote.SetResult();

        // Sin esta rama el aviso se perdía: el visor ya estaba cerrado cuando llegó la resolución y nadie lo cerraba después.
        cut.WaitForAssertion(() => avisos.Should().Be(1, "la resolución llega con el visor ya cerrado y la página se entera igualmente, una sola vez"));
    }

    [Fact]
    public void Un_vencimiento_que_no_es_fecha_no_llega_al_panel_como_fecha_de_emision_valida()
    {
        Preparar(Roles.GestorCae, Adj("dni-marta.pdf", trabajador: Marta, tipo: TipoDniTrabajador), Adj("b.pdf"));
        var cut = Pintar();
        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));
        EscribirEmision(cut, "dni-marta.pdf", "2026-03-01");
        cut.Find("input[aria-label='Fecha de vencimiento de dni-marta.pdf']").Change("no es una fecha");

        AbrirVisor(cut);
        cut.Find($"button[data-cand='{Marta}']").Click();

        BotonDelPanel(cut, "Asignar el documento").GetAttribute("aria-disabled").Should().Be("true");
        cut.Find(".vz-aside").TextContent.Should().Contain("Falta la fecha de emisión del documento para asignarlo.");
    }

    [Fact]
    public void Con_un_pendiente_y_los_demas_ignorados_no_hay_cola_que_revisar_y_el_boton_del_visor_se_desactiva()
    {
        Preparar(Roles.GestorCae, Adj("a.pdf"), Adj("ignorado.pdf", estado: EstadoRepartoAdjunto.Descartado));
        var cut = Pintar();
        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));

        cut.FindAll(".adjb button").Single(b => b.TextContent.Contains("Revisar todos")).HasAttribute("disabled").Should().BeTrue();
    }

    [Fact]
    public void Cerrar_el_visor_vuelve_al_reparto_y_cambiar_de_conversacion_lo_cierra()
    {
        Preparar(Roles.GestorCae, Adj("a.pdf", trabajador: Marta), Adj("b.pdf"));
        var cut = Pintar();
        cut.WaitForAssertion(() => cut.FindAll(".adjb").Should().HaveCount(1));

        AbrirVisor(cut);
        cut.FindAll(".vz-ov").Should().HaveCount(1);
        cut.Find("button[aria-label='Cerrar el visor']").Click();
        cut.FindAll(".vz-ov").Should().BeEmpty();
        cut.FindAll(".adjb-w").Should().HaveCount(2, "el reparto sigue ahí");

        AbrirVisor(cut);
        cut.FindAll(".vz-ov").Should().HaveCount(1);
        cut.Render(p => p.Add(x => x.ConversacionId, Guid.NewGuid()));

        cut.WaitForAssertion(() => cut.FindAll(".vz-ov").Should().BeEmpty("el visor era de la otra conversación"));
    }
}
