using AngleSharp.Dom;
using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.DocumentosIa.Queries;
using CaeManager.Domain.DocumentosIa;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Domain.Common;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>
/// Pantalla de Auditoría IA (Gen 2): cabecera integrable, consulta enviada con
/// sus parámetros, carga vigente frente a respuestas fuera de orden, nombre
/// legible del proveedor, columnas numéricas y el panel de detalle por fila.
///
/// <para>
/// <b>Lo que esto SÍ observa:</b> la consulta que llega al mediador —con sus
/// parámetros—, la URL resultante y el marcado. El doble del mediador APLICA
/// el filtro de proveedor de la consulta que recibe: uno que lo ignorase
/// dejaría en verde una pantalla que no lo envía.
/// </para>
///
/// <para>
/// <b>Lo que NO observa:</b> que el servidor filtre de verdad, qué se escribe
/// en <c>AuditoriaExtraccionIa</c> ni quién puede leerlo — eso vive en
/// Application/Infrastructure y en el <c>[Authorize]</c>, que esta suite no
/// ejercita. Tampoco que <c>/documentos?documentoId=</c> abra el documento:
/// solo que el enlace se construye con el DocumentoId del registro.
/// </para>
/// </summary>
public class AuditoriaIaPantallaTests : BunitContext
{
    private sealed class MediatorAuditoriaIa : IMediator
    {
        public List<ObtenerAuditoriaIaQuery> Consultas { get; } = [];
        public List<RegistroAuditoriaIaDto> Filas { get; } = [];

        /// <summary>Total que declara la respuesta; sin valor, el número de filas que casan.</summary>
        public int? TotalDeclarado { get; set; }

        /// <summary>Sustituye la respuesta por defecto — p. ej. por una tarea que el test resuelve cuando quiere.</summary>
        public Func<ObtenerAuditoriaIaQuery, Task<ResultadoPaginado<RegistroAuditoriaIaDto>>>? Responder { get; set; }

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            if (request is not ObtenerAuditoriaIaQuery consulta)
                throw new NotSupportedException($"Petición no prevista en este test: {request.GetType().Name}.");

            Consultas.Add(consulta);
            return Convertir<TResponse>((Responder ?? ResponderAplicandoFiltro)(consulta));
        }

        private Task<ResultadoPaginado<RegistroAuditoriaIaDto>> ResponderAplicandoFiltro(ObtenerAuditoriaIaQuery consulta)
        {
            var casan = Filas.Where(f => consulta.ProveedorCodigo is null || f.ProveedorCodigo == consulta.ProveedorCodigo).ToList();
            return Task.FromResult(new ResultadoPaginado<RegistroAuditoriaIaDto>(
                casan, TotalDeclarado ?? casan.Count, consulta.Pagina, consulta.TamanoPagina));
        }

        private static async Task<TResponse> Convertir<TResponse>(Task<ResultadoPaginado<RegistroAuditoriaIaDto>> tarea) =>
            (TResponse)(object)await tarea;

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            throw new NotSupportedException("La pantalla es de solo lectura: no envía comandos.");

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

    private readonly MediatorAuditoriaIa _mediador = new();

    private IRenderedComponent<Features.AuditoriaIa.Pages.AuditoriaIa> Renderizar(string? proveedor = null, bool integrada = false)
    {
        Services.AddScoped<IMediator>(_ => _mediador);
        Services.AddLocalization();
        Services.AddScoped<ToastService>();
        // BotonCopiar (panel de detalle) importa clipboard.js al pintarse.
        JSInterop.Mode = JSRuntimeMode.Loose;

        // [SupplyParameterFromQuery]: se llega navegando, igual que en el producto.
        Navegacion.NavigateTo(proveedor is null ? "auditoria-ia" : "auditoria-ia?proveedor=" + Uri.EscapeDataString(proveedor));

        return Render<Features.AuditoriaIa.Pages.AuditoriaIa>(parametros => parametros
            .Add(p => p.IntegradaEnConfiguracion, integrada));
    }

    private NavigationManager Navegacion => Services.GetRequiredService<NavigationManager>();

    private static RegistroAuditoriaIaDto Fila(
        string tipo, string proveedor = "anthropic", long ms = 1200, Guid? documentoId = null,
        DecisionHumanaIa? decision = null, DateTime? fechaDecisionUtc = null, string? hash = null,
        string versionPipeline = "v1", string? modeloExacto = null, string? requestId = null,
        string? proveedoresInvocados = null) =>
        new(Guid.NewGuid(), hash ?? new string('a', 64), tipo, proveedor, ms, null, 0.01m, 3, 92,
            Incidencias: null, DateTime.UtcNow, documentoId, decision, UsuarioDecisionId: null, fechaDecisionUtc,
            versionPipeline, modeloExacto, requestId, proveedoresInvocados);

    private static IElement FilaDe(IRenderedComponent<Features.AuditoriaIa.Pages.AuditoriaIa> cut, string tipo) =>
        cut.FindAll("table.tabla-datos tbody tr:not(.fila-detalle-auditoria-ia)")
            .Single(tr => tr.QuerySelectorAll("td")[1].TextContent == tipo);

    private static IElement Boton(IRenderedComponent<Features.AuditoriaIa.Pages.AuditoriaIa> cut, string texto) =>
        cut.FindAll("button").Single(b => b.TextContent.Trim() == texto);

    [Fact]
    public void Con_ruta_propia_el_titulo_es_h1_con_la_entradilla_de_solo_lectura()
    {
        var cut = Renderizar();

        cut.Find(".contenedor-pagina header.cabecera-pagina h1").TextContent.Should().Be("Auditoría IA Documental");
        cut.Find(".cabecera-pagina-descripcion").TextContent.Should().Contain("Solo lectura");
    }

    /// <summary>
    /// Cuando el sistema no tenía tipo de documento, el registro guarda la instrucción interna que mandó al proveedor
    /// de IA («…infiérelo libremente del contenido»). La columna enseña «Sin tipo indicado», no esa instrucción; un
    /// nombre de tipo de documento sale tal cual. Las cuatro instrucciones vigentes se leen de sus constantes: si una
    /// cambia y deja de reconocerse, este test falla.
    /// </summary>
    [Theory]
    [InlineData(typeof(CaeManager.Application.Documentos.Commands.DetectarCamposDocumento.DetectarCamposDocumentoCommandHandler), "TipoEsperadoDesconocido")]
    [InlineData(typeof(CaeManager.Application.Comunicaciones.Commands.DetectarActualizacionDocumentoDesdeAdjunto.DetectarActualizacionDocumentoDesdeAdjuntoCommandHandler), "TipoEsperadoDesconocido")]
    [InlineData(typeof(CaeManager.Application.Comunicaciones.LecturaVega.LecturaVegaAdjuntosEntrantesService), "TipoEsperadoSinPresuponer")]
    [InlineData(typeof(CaeManager.Application.Plantillas.Commands.DetectarCamposPlantilla.DetectarCamposPlantillaCommandHandler), "TipoEsperadoPlantilla")]
    public void El_tipo_esperado_con_la_instruccion_interna_se_muestra_como_sin_tipo_indicado(Type propietario, string constante)
    {
        var instruccion = (string)propietario
            .GetField(constante, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)!
            .GetRawConstantValue()!;
        _mediador.Filas.AddRange([Fila(instruccion), Fila("Póliza de seguro")]);
        var cut = Renderizar();

        var filas = cut.FindAll("table.tabla-datos tbody tr:not(.fila-detalle-auditoria-ia)");
        filas[0].QuerySelectorAll("td")[1].TextContent.Should().Be("Sin tipo indicado");
        filas[0].TextContent.Should().NotContain(instruccion);
        filas[1].QuerySelectorAll("td")[1].TextContent.Should().Be("Póliza de seguro");
    }

    [Fact]
    public void Embebida_en_Configuracion_el_titulo_es_h2_y_no_hay_ningun_h1()
    {
        var cut = Renderizar(integrada: true);

        cut.Find(".contenido-panel-configuracion h2.titulo-panel-configuracion").TextContent.Should().Be("Auditoría IA Documental");
        cut.FindAll("h1").Should().BeEmpty("el hub de Configuración ya pone el h1 de la página");
    }

    [Fact]
    public async Task Cambiar_el_proveedor_consulta_ese_codigo_desde_la_pagina_1_y_lo_lleva_a_la_url()
    {
        _mediador.Filas.AddRange([Fila("Certificado", "anthropic"), Fila("TC2", "gemini")]);
        _mediador.TotalDeclarado = 45;
        var cut = Renderizar();

        await Boton(cut, "Siguiente").ClickAsync(new MouseEventArgs());
        _mediador.Consultas[^1].Pagina.Should().Be(2, "es el punto de partida: el filtro debe devolver a la página 1");

        await cut.Find("select").ChangeAsync(new ChangeEventArgs { Value = "gemini" });

        _mediador.Consultas[^1].Should().Be(new ObtenerAuditoriaIaQuery("gemini", Pagina: 1, TamanoPagina: 30));
        Navegacion.Uri.Should().Contain("proveedor=gemini");
        cut.FindAll("table.tabla-datos tbody tr").Should().ContainSingle()
            .Which.TextContent.Should().Contain("TC2");
    }

    [Fact]
    public async Task Navegar_a_una_url_sin_proveedor_recarga_las_filas_de_todos_los_proveedores()
    {
        _mediador.Filas.AddRange([Fila("Certificado", "anthropic"), Fila("TC2", "gemini")]);
        var cut = Renderizar(proveedor: "anthropic");

        await cut.InvokeAsync(() => Navegacion.NavigateTo("auditoria-ia"));

        cut.WaitForAssertion(() =>
        {
            _mediador.Consultas[^1].Should().Be(new ObtenerAuditoriaIaQuery(null, Pagina: 1, TamanoPagina: 30));
            cut.FindAll("table.tabla-datos tbody tr:not(.fila-detalle-auditoria-ia)").Should().HaveCount(2);
            FilaDe(cut, "Certificado").TextContent.Should().Contain("Certificado");
            FilaDe(cut, "TC2").TextContent.Should().Contain("TC2");
        });
    }

    [Fact]
    public async Task Cambiar_el_proveedor_desde_el_desplegable_hace_una_sola_consulta_nueva()
    {
        var cut = Renderizar();
        var consultasAntesDelCambio = _mediador.Consultas.Count;

        await cut.Find("select").ChangeAsync(new ChangeEventArgs { Value = "gemini" });

        cut.WaitForAssertion(() => _mediador.Consultas.Should().HaveCount(consultasAntesDelCambio + 1));
    }

    [Fact]
    public async Task Paginar_pide_la_pagina_siguiente_sin_perder_el_filtro()
    {
        _mediador.Filas.Add(Fila("Certificado", "mistral-ocr"));
        _mediador.TotalDeclarado = 45;
        var cut = Renderizar(proveedor: "mistral-ocr");

        await Boton(cut, "Siguiente").ClickAsync(new MouseEventArgs());

        _mediador.Consultas[^1].Should().Be(new ObtenerAuditoriaIaQuery("mistral-ocr", Pagina: 2, TamanoPagina: 30));
    }

    /// <summary>
    /// La carga inicial (sin filtro) sigue en vuelo cuando se filtra por
    /// «gemini»; la respuesta nueva llega primero y la vieja después. Si la
    /// vieja se pintara, la tabla enseñaría filas de Anthropic bajo un
    /// desplegable que dice «Gemini».
    ///
    /// <para>
    /// Cada respuesta se resuelve DENTRO del dispatcher del renderer: la
    /// continuación de la página corre en línea y, al volver el
    /// <c>InvokeAsync</c>, ya ha escrito (o descartado) su estado — es la
    /// barrera que evita un verde vacío en la aserción de ausencia.
    /// </para>
    /// </summary>
    [Fact]
    public async Task Una_respuesta_tardia_de_la_carga_anterior_no_pisa_la_del_filtro_vigente()
    {
        var pendientes = new List<TaskCompletionSource<ResultadoPaginado<RegistroAuditoriaIaDto>>>();
        _mediador.Responder = _ =>
        {
            var pendiente = new TaskCompletionSource<ResultadoPaginado<RegistroAuditoriaIaDto>>();
            pendientes.Add(pendiente);
            return pendiente.Task;
        };
        var cut = Renderizar();
        pendientes.Should().HaveCount(1, "la carga inicial queda en vuelo");

        var cambio = cut.Find("select").ChangeAsync(new ChangeEventArgs { Value = "gemini" });
        pendientes.Should().HaveCount(2);
        _mediador.Consultas[^1].ProveedorCodigo.Should().Be("gemini");

        await cut.InvokeAsync(() => pendientes[1].SetResult(
            new ResultadoPaginado<RegistroAuditoriaIaDto>([Fila("Seguro RC", "gemini")], 1, 1, 30)));
        await cambio;
        await cut.InvokeAsync(() => pendientes[0].SetResult(
            new ResultadoPaginado<RegistroAuditoriaIaDto>([Fila("Reconocimiento médico", "anthropic")], 1, 1, 30)));

        var filas = cut.FindAll("table.tabla-datos tbody tr");
        filas.Should().ContainSingle("solo cuenta la respuesta de la carga vigente");
        filas[0].TextContent.Should().Contain("Seguro RC").And.NotContain("Reconocimiento médico");
    }

    /// <summary>
    /// Mismo orden, pero la carga vieja FALLA al llegar la última: su error no
    /// es de la pantalla que se está viendo y no puede tapar la tabla vigente.
    /// </summary>
    [Fact]
    public async Task Un_fallo_tardio_de_la_carga_anterior_no_tapa_la_tabla_vigente()
    {
        var pendientes = new List<TaskCompletionSource<ResultadoPaginado<RegistroAuditoriaIaDto>>>();
        _mediador.Responder = _ =>
        {
            var pendiente = new TaskCompletionSource<ResultadoPaginado<RegistroAuditoriaIaDto>>();
            pendientes.Add(pendiente);
            return pendiente.Task;
        };
        var cut = Renderizar();

        var cambio = cut.Find("select").ChangeAsync(new ChangeEventArgs { Value = "gemini" });
        await cut.InvokeAsync(() => pendientes[1].SetResult(
            new ResultadoPaginado<RegistroAuditoriaIaDto>([Fila("Seguro RC", "gemini")], 1, 1, 30)));
        await cambio;
        await cut.InvokeAsync(() => pendientes[0].SetException(new InvalidOperationException("respuesta vieja")));

        cut.Markup.Should().NotContain("No pudimos cargar la auditoría de IA");
        cut.FindAll("table.tabla-datos tbody tr").Should().ContainSingle()
            .Which.TextContent.Should().Contain("Seguro RC");
    }

    [Fact]
    public async Task Quitar_el_filtro_limpia_tambien_la_url_y_vuelve_a_consultar_sin_filtro()
    {
        var cut = Renderizar(proveedor: "ninguno");
        Navegacion.Uri.Should().Contain("proveedor=ninguno", "es el punto de partida");

        await Boton(cut, "Quitar el filtro").ClickAsync(new MouseEventArgs());

        Navegacion.Uri.Should().NotContain("proveedor=");
        _mediador.Consultas[^1].Should().Be(new ObtenerAuditoriaIaQuery(null, Pagina: 1, TamanoPagina: 30));
    }

    [Fact]
    public void El_badge_de_proveedor_dice_el_nombre_legible_y_un_codigo_desconocido_se_muestra_tal_cual()
    {
        _mediador.Filas.AddRange([
            Fila("Certificado", "mistral-ocr"),
            Fila("TC2", "ninguno"),
            Fila("Seguro RC", "proveedor-nuevo")]);
        var cut = Renderizar();

        FilaDe(cut, "Certificado").QuerySelectorAll("td")[2].TextContent.Trim().Should().Be("Mistral OCR");
        FilaDe(cut, "TC2").QuerySelectorAll("td")[2].TextContent.Trim().Should().Be("Sin proveedor (fallo)");
        FilaDe(cut, "Seguro RC").QuerySelectorAll("td")[2].TextContent.Trim().Should().Be("proveedor-nuevo",
            "inventarle un nombre a un código que la pantalla no conoce sería peor que enseñarlo");
    }

    [Fact]
    public void Un_proveedor_de_la_url_fuera_del_desplegable_se_ofrece_seleccionado()
    {
        var cut = Renderizar(proveedor: "proveedor-nuevo");

        cut.FindAll("select option[value='proveedor-nuevo']").Should().ContainSingle();
        cut.Find("select").GetAttribute("value").Should().Be("proveedor-nuevo");
        _mediador.Consultas[^1].ProveedorCodigo.Should().Be("proveedor-nuevo");
    }

    [Fact]
    public void Un_proveedor_del_desplegable_no_se_duplica()
    {
        var cut = Renderizar(proveedor: "gemini");

        cut.FindAll("select option[value='gemini']").Should().ContainSingle();
    }

    [Fact]
    public void Las_columnas_numericas_llevan_la_clase_de_celda_numerica_y_el_tiempo_lleva_separador_de_miles()
    {
        _mediador.Filas.Add(Fila("Evaluación de riesgos", ms: 12040));
        var cut = Renderizar();

        // bUnit observa que las celdas llevan la clase; no evalúa su alineación visual.
        var cabeceras = cut.FindAll("table.tabla-datos thead th");
        cabeceras.Where(th => th.ClassList.Contains("celda-numerica-auditoria-ia")).Select(th => th.TextContent)
            .Should().Equal("Páginas", "Confianza", "Coste de lectura", "Coste extracción", "Tiempo (ms)");

        var tiempo = FilaDe(cut, "Evaluación de riesgos").QuerySelectorAll("td")[7];
        tiempo.ClassList.Should().Contain("celda-numerica-auditoria-ia");
        tiempo.TextContent.Should().Be("12.040");
    }

    [Fact]
    public void El_coste_de_cada_extraccion_se_rotula_en_USD_y_sin_dato_es_una_raya()
    {
        _mediador.Filas.Add(Fila("Evaluación de riesgos"));
        var celdas = FilaDe(Renderizar(), "Evaluación de riesgos").QuerySelectorAll("td");

        celdas[5].TextContent.Should().Be("—", "esa fila no tiene coste de OCR");
        celdas[6].TextContent.Should().Be("0,0100 USD");
    }

    [Fact]
    public void Una_lectura_sin_terminar_y_un_listado_de_personal_no_ensenan_confianza_ni_decision_pendiente()
    {
        _mediador.Filas.AddRange([
            Fila("Evaluación de riesgos", AuditoriaExtraccionIa.ProveedorReserva, documentoId: Guid.NewGuid()),
            Fila(AuditoriaExtraccionIa.TipoListadoDePersonal, documentoId: Guid.NewGuid())]);
        var cut = Renderizar();

        var sinTerminar = FilaDe(cut, "Evaluación de riesgos").QuerySelectorAll("td");
        sinTerminar[2].TextContent.Trim().Should().Be("En curso o interrumpida");
        sinTerminar[4].TextContent.Trim().Should().Be("—");
        sinTerminar[8].TextContent.Trim().Should().Be("—");
        var listado = FilaDe(cut, AuditoriaExtraccionIa.TipoListadoDePersonal).QuerySelectorAll("td");
        listado[4].TextContent.Trim().Should().Be("—");
        listado[8].TextContent.Trim().Should().Be("—");
    }

    [Fact]
    public void Sin_documento_la_decision_es_una_raya_explicada_y_con_documento_sin_decision_es_Pendiente()
    {
        _mediador.Filas.AddRange([
            Fila("Triaje", documentoId: null),
            Fila("En revisión", documentoId: Guid.NewGuid(), decision: null)]);
        var cut = Renderizar();

        var triaje = FilaDe(cut, "Triaje").QuerySelectorAll("td")[8];
        triaje.TextContent.Trim().Should().Be("—");
        triaje.QuerySelector(".sin-decision-auditoria-ia")!.GetAttribute("title").Should().Contain("sin Documento enlazado");

        FilaDe(cut, "En revisión").QuerySelectorAll("td")[8].TextContent.Trim().Should().Be("Pendiente");
    }

    [Fact]
    public async Task Ver_abre_el_detalle_con_la_huella_la_fecha_de_decision_y_el_enlace_al_documento()
    {
        var documentoId = Guid.NewGuid();
        var hash = "9f0ef40e1234" + new string('b', 52);
        var decididaUtc = new DateTime(2026, 9, 4, 8, 22, 0, DateTimeKind.Utc);
        _mediador.Filas.Add(Fila("Certificado", documentoId: documentoId,
            decision: DecisionHumanaIa.ConfirmadaManual, fechaDecisionUtc: decididaUtc, hash: hash));
        var cut = Renderizar();
        cut.FindAll(".fila-detalle-auditoria-ia").Should().BeEmpty("el detalle solo se monta al abrirlo");

        await Boton(cut, "Ver").ClickAsync(new MouseEventArgs());

        var detalle = cut.Find(".fila-detalle-auditoria-ia");
        detalle.QuerySelector("td")!.GetAttribute("colspan").Should().Be("11", "ocupa todas las columnas de la tabla");
        detalle.QuerySelector(".detalle-auditoria-ia-codigo")!.TextContent.Should().Be("9f0ef40e1234…");
        detalle.QuerySelector(".detalle-auditoria-ia-codigo")!.GetAttribute("title").Should().Be(hash);
        cut.FindComponents<BotonCopiar>().Should().ContainSingle()
            .Which.Instance.Valor.Should().Be(hash, "el componente recibe la huella completa del registro");
        detalle.TextContent.Should().Contain(decididaUtc.EnHoraPeninsular().ToString("dd/MM/yyyy HH:mm"));
        detalle.QuerySelector("a")!.GetAttribute("href").Should().Be($"/documentos?documentoId={documentoId}");
        Boton(cut, "Cerrar").GetAttribute("aria-expanded").Should().Be("true");

        await Boton(cut, "Cerrar").ClickAsync(new MouseEventArgs());

        cut.FindAll(".fila-detalle-auditoria-ia").Should().BeEmpty();
        Boton(cut, "Ver").GetAttribute("aria-expanded").Should().Be("false");
    }

    [Fact]
    public async Task El_detalle_enseña_version_de_pipeline_modelo_peticion_y_proveedores_intentados()
    {
        _mediador.Filas.Add(Fila("Certificado",
            versionPipeline: "2026-08-30.1", modeloExacto: "claude-sonnet-5-20260115",
            requestId: "req_9f0ef40e1234abcd", proveedoresInvocados: "anthropic,gemini"));
        var cut = Renderizar();

        await Boton(cut, "Ver").ClickAsync(new MouseEventArgs());

        var detalle = cut.Find(".fila-detalle-auditoria-ia");
        detalle.TextContent.Should().Contain("2026-08-30.1");
        detalle.TextContent.Should().Contain("claude-sonnet-5-20260115");
        detalle.TextContent.Should().Contain("req_9f0ef40e1234abcd");
        detalle.TextContent.Should().Contain("Anthropic → Gemini",
            "traduce los códigos a nombre legible y conserva el orden en que se probaron");
    }

    [Fact]
    public async Task Sin_modelo_peticion_ni_proveedores_el_detalle_muestra_una_raya()
    {
        _mediador.Filas.Add(Fila("Triaje", modeloExacto: null, requestId: null, proveedoresInvocados: null));
        var cut = Renderizar();

        await Boton(cut, "Ver").ClickAsync(new MouseEventArgs());

        var detalle = cut.Find(".fila-detalle-auditoria-ia");
        detalle.QuerySelectorAll("dd")[3].TextContent.Trim().Should().Be("—", "modelo exacto null cuando no se llegó a llamar a ningún proveedor");
        detalle.QuerySelectorAll("dd")[4].TextContent.Trim().Should().Be("—", "id de petición null cuando no se llegó a llamar a ningún proveedor");
        detalle.QuerySelectorAll("dd")[5].TextContent.Trim().Should().Be("—", "proveedores intentados null cuando no se intentó ninguno");
    }

    [Fact]
    public async Task Sin_documento_enlazado_el_detalle_no_ofrece_enlace()
    {
        _mediador.Filas.Add(Fila("Triaje", documentoId: null));
        var cut = Renderizar();

        await Boton(cut, "Ver").ClickAsync(new MouseEventArgs());

        var detalle = cut.Find(".fila-detalle-auditoria-ia");
        detalle.QuerySelector("a").Should().BeNull();
        detalle.TextContent.Should().Contain("Sin Documento enlazado.");
    }

    [Fact]
    public async Task Cambiar_de_filtro_cierra_el_detalle_abierto()
    {
        _mediador.Filas.AddRange([Fila("Certificado", "anthropic"), Fila("TC2", "gemini")]);
        var cut = Renderizar();
        await FilaDe(cut, "TC2").QuerySelector("button")!.ClickAsync(new MouseEventArgs());
        cut.FindAll(".fila-detalle-auditoria-ia").Should().ContainSingle("es el punto de partida");

        await cut.Find("select").ChangeAsync(new ChangeEventArgs { Value = "gemini" });

        cut.FindAll("table.tabla-datos tbody tr").Should().ContainSingle("la fila de TC2 vuelve cerrada")
            .Which.TextContent.Should().Contain("TC2");
        cut.FindAll(".fila-detalle-auditoria-ia").Should().BeEmpty();
    }

    // ------------------------------------------------ atajos de lista (I-13)

    private static Task Atajo(IRenderedComponent<Features.AuditoriaIa.Pages.AuditoriaIa> cut, string tecla) =>
        cut.InvokeAsync(() => cut.FindComponent<AtajosListaTeclado>().Instance.RecibirAtajo(tecla));

    private static List<string> TiposEnfocados(IRenderedComponent<Features.AuditoriaIa.Pages.AuditoriaIa> cut) =>
        cut.FindAll("table.tabla-datos tbody tr.fila-enfocada")
            .Select(tr => tr.QuerySelectorAll("td")[1].TextContent).ToList();

    /// <summary>I-13: "j" y "k" recorren la página visible sin desplegar nada.</summary>
    [Fact]
    public async Task j_y_k_recorren_el_registro_de_auditoria_ia()
    {
        _mediador.Filas.AddRange([Fila("Certificado", "anthropic"), Fila("TC2", "gemini")]);
        var cut = Renderizar();

        TiposEnfocados(cut).Should().BeEmpty();

        await Atajo(cut, "j");
        TiposEnfocados(cut).Should().Equal(["Certificado"]);

        await Atajo(cut, "j");
        TiposEnfocados(cut).Should().Equal(["TC2"]);

        await Atajo(cut, "j");
        TiposEnfocados(cut).Should().Equal(["TC2"], "la última fila es el tope");

        await Atajo(cut, "k");
        TiposEnfocados(cut).Should().Equal(["Certificado"]);

        cut.FindAll("tr.fila-detalle-auditoria-ia").Should().BeEmpty("recorrer no despliega ningún detalle");
    }

    /// <summary>
    /// Aquí "Enter" SÍ tiene qué abrir: despliega y pliega el detalle de la
    /// fila enfocada, la misma acción que su botón "Detalle". Es la única de
    /// las cinco pantallas de este bloque con algo que abrir.
    /// </summary>
    [Fact]
    public async Task Enter_despliega_y_pliega_el_detalle_de_la_fila_enfocada()
    {
        _mediador.Filas.AddRange([Fila("Certificado", "anthropic"), Fila("TC2", "gemini")]);
        var cut = Renderizar();

        await Atajo(cut, "j");
        await Atajo(cut, "j");
        await Atajo(cut, "Enter");

        cut.FindAll("tr.fila-detalle-auditoria-ia").Should().ContainSingle();
        FilaDe(cut, "TC2").ClassList.Should().Contain("fila-abierta-auditoria-ia",
            "el detalle desplegado es el de la fila enfocada, no el del primero de la lista");

        await Atajo(cut, "Enter");

        cut.FindAll("tr.fila-detalle-auditoria-ia").Should().BeEmpty("la segunda pulsación lo pliega");
    }

    /// <summary>"x" no marca nada: la pantalla no tiene selección múltiple.</summary>
    [Fact]
    public async Task x_no_tiene_efecto_en_auditoria_ia()
    {
        _mediador.Filas.AddRange([Fila("Certificado", "anthropic"), Fila("TC2", "gemini")]);
        var cut = Renderizar();
        await Atajo(cut, "j");

        await Atajo(cut, "x");

        TiposEnfocados(cut).Should().Equal(["Certificado"]);
        cut.FindAll("table.tabla-datos tbody input[type=checkbox]").Should().BeEmpty();
        cut.FindAll("tr.fila-detalle-auditoria-ia").Should().BeEmpty();
    }
}
