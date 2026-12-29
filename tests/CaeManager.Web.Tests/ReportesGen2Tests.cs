using System.Globalization;
using AngleSharp.Dom;
using Bunit;
using CaeManager.Application.Centros.Queries.ObtenerCentrosParaSelector;
using CaeManager.Application.Clientes.Queries.ObtenerClientesParaSelector;
using CaeManager.Application.Common;
using CaeManager.Application.Reportes.Commands.RegistrarHistorialInforme;
using CaeManager.Application.Reportes.Queries;
using CaeManager.Application.Reportes.Queries.ObtenerHistorialInformes;
using CaeManager.Application.Usuarios.Queries.ObtenerNombreCuenta;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.DesignSystem;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using ReportesPagina = CaeManager.Web.Features.Reportes.Pages.Reportes;

namespace CaeManager.Web.Tests;

/// <summary>
/// Reportes contra su mockup Gen 2 («Reportes TALVEG.dc.html»).
///
/// <para>
/// <b>Lo que esto SÍ observa:</b> qué consultas y comandos llegan al mediador
/// y con qué parámetros —el doble responde según ellos: filtra filas por
/// Cliente empresarial, por centro y por «incluir vigentes», y rotula el alcance con el
/// cliente o centro pedido, así que una pantalla que no los enviara recibiría
/// otra cosa—, qué se pinta con lo que vuelve, la URL que queda, y qué pasa
/// cuando las respuestas llegan fuera de orden (mediador controlado por
/// <see cref="TaskCompletionSource{TResult}"/>).
/// </para>
///
/// <para>
/// <b>Lo que NO observa:</b> la autorización de la ruta (el
/// <c>[Authorize]</c> lo fija <c>PaginasInternasExcluyenAlRolClienteTests</c>)
/// ni el acotado por cartera de las consultas (<c>AlcanceDeCarteraEnReportesTests</c>,
/// en Application); el contenido de los PDF/Excel; ni el aspecto (CSS).
/// </para>
/// </summary>
public class ReportesGen2Tests : BunitContext
{
    /// <summary><see cref="TextoFechaCopiable"/> importa clipboard.js al pintarse.</summary>
    public ReportesGen2Tests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        // Los disparadores de escritura van en SoloConEscritura (AuthorizeView): por
        // defecto un rol que escribe; los tests de Consulta lo sustituyen.
        this.ConRolDeEscritura();
    }

    private static readonly Guid ClienteA = Guid.Parse("a1a1a1a1-0000-0000-0000-000000000001");
    private static readonly Guid ClienteB = Guid.Parse("b2b2b2b2-0000-0000-0000-000000000002");
    private static readonly Guid CentroA1 = Guid.Parse("a1a1a1a1-0000-0000-0000-0000000000c1");
    private static readonly Guid CentroA2 = Guid.Parse("a1a1a1a1-0000-0000-0000-0000000000c2");
    private static readonly Guid CentroB1 = Guid.Parse("b2b2b2b2-0000-0000-0000-0000000000c1");
    private static readonly Guid UsuarioMarta = Guid.Parse("99999999-0000-0000-0000-000000000001");

    private const string NombreA = "Refrielectric S.A.";
    private const string NombreB = "Montajes Ebro S.L.";

    // ---------------------------------------------------------------- dobles

    private sealed class MediadorControlado(Func<object, Task<object?>> responder) : IMediator
    {
        public List<object> Enviados { get; } = [];

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Enviados.Add(request);
            return (TResponse)(await responder(request))!;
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

    private sealed record FilaDe(Guid ClienteId, Guid CentroId, FilaReporteDocumentoDto Fila);

    /// <summary>
    /// Datos que ve el mediador. Todo se responde <b>según los parámetros de
    /// la consulta</b>: un doble que los ignorase dejaría en verde una
    /// pantalla que no los envía.
    /// </summary>
    private sealed class Escenario
    {
        public List<ClienteSelectorDto> Clientes { get; } = [new(ClienteA, NombreA), new(ClienteB, NombreB)];

        public Dictionary<Guid, List<CentroSelectorDto>> Centros { get; } = new()
        {
            [ClienteA] = [new(CentroA1, "Nave Norte", NombreA, NombreA), new(CentroA2, "Nave Sur", NombreA, NombreA)],
            [ClienteB] = [new(CentroB1, "Planta Zaragoza", NombreB, NombreB)]
        };

        /// <summary>
        /// Nuria Salas es la única de Refrielectric en la Nave Sur: filtrar
        /// por la Nave Norte tiene que dejarla fuera, y es la fila que delata
        /// una pantalla que no envía el centro.
        /// </summary>
        public List<FilaDe> Documentos { get; } =
        [
            new(ClienteA, CentroA1, Documento("Juan Pérez", "Formación PRL — 20 h", new DateOnly(2026, 8, 2), EstadoDocumento.Vencido)),
            new(ClienteA, CentroA2, Documento("Nuria Salas", "Certificado de aptitud", new DateOnly(2026, 9, 21), EstadoDocumento.Urgente)),
            new(ClienteA, CentroA1, Documento("Iker Mena", "Formación trabajos en altura", new DateOnly(2026, 11, 14), EstadoDocumento.Vigente)),
            new(ClienteA, CentroA1, Documento("David Rey", "Alta en Seguridad Social", null, EstadoDocumento.SinCaducidad)),
            new(ClienteB, CentroB1, Documento("Laura Ortiz", "Reconocimiento médico", new DateOnly(2026, 7, 30), EstadoDocumento.Vencido)),
        ];

        public List<HistorialInformeDto> Historial { get; } = [];

        /// <summary>Si devuelve null, la consulta de vigencia responde con <see cref="Documentos"/> filtrados.</summary>
        public Func<GenerarInformeVigenciaQuery, InformeVigenciaDto?>? Vigencia { get; set; }

        public Func<ObtenerHistorialInformesQuery, IReadOnlyList<HistorialInformeDto>>? HistorialConsulta { get; set; }

        /// <summary>Si devuelve una tarea, esa petición se resuelve cuando el test lo diga.</summary>
        public Func<object, Task<object?>?> Interceptar { get; set; } = _ => null;

        public Task<object?> Responder(object peticion) =>
            Interceptar(peticion) ?? Task.FromResult<object?>(peticion switch
            {
                ObtenerClientesParaSelectorQuery => Clientes,
                ObtenerCentrosParaSelectorQuery q => q.ClienteId is { } id && Centros.TryGetValue(id, out var centros)
                    ? centros.ToList()
                    : new List<CentroSelectorDto>(),
                GenerarInformeVigenciaQuery q => Vigencia is null ? VigenciaSegun(q) : Vigencia(q),
                GenerarInformeAsignacionesQuery q => AsignacionesSegun(q),
                ObtenerHistorialInformesQuery q => HistorialConsulta is null ? Historial.ToList() : HistorialConsulta(q),
                RegistrarHistorialInformeCommand c => Registrar(c),
                ObtenerNombreCuentaQuery q => q.UsuarioId == UsuarioMarta ? new NombreCuentaDto("Marta Rodríguez", null) : null,
                _ => throw new NotSupportedException($"Petición no prevista en este test: {peticion.GetType().Name}.")
            });

        public InformeVigenciaDto VigenciaSegun(GenerarInformeVigenciaQuery q) => new(
            Alcance(q.ClienteId, q.CentroId),
            Documentos
                .Where(d => q.ClienteId is null || d.ClienteId == q.ClienteId)
                .Where(d => q.CentroId is null || d.CentroId == q.CentroId)
                .Select(d => d.Fila)
                .Where(f => q.IncluirVigentes || f.Estado is EstadoDocumento.Vencido or EstadoDocumento.Urgente)
                .ToList());

        private InformeAsignacionesDto AsignacionesSegun(GenerarInformeAsignacionesQuery q) => new(
            Alcance(q.ClienteId, q.CentroId),
            q.ClienteId == ClienteB
                ? [new FilaInformeAsignacionDto("Laura Ortiz", "Planta Zaragoza", new DateOnly(2026, 3, 1))]
                : [new FilaInformeAsignacionDto("Juan Pérez", "Nave Norte", new DateOnly(2026, 1, 15))]);

        private string Alcance(Guid? clienteId, Guid? centroId) =>
            centroId is { } c ? $"Solo centro: {Centros.Values.SelectMany(l => l).Single(x => x.Id == c).Nombre}"
            : clienteId is { } id ? $"{Clientes.Single(x => x.Id == id).RazonSocial} · todo el Cliente"
            : "Toda la cartera (sin filtrar por Cliente)";

        private Result Registrar(RegistrarHistorialInformeCommand c)
        {
            Historial.Insert(0, new HistorialInformeDto(Guid.NewGuid(), c.TipoInforme, c.ClienteNombre, DateTime.UtcNow, UsuarioMarta));
            return Result.Exito();
        }
    }

    private static FilaReporteDocumentoDto Documento(string trabajador, string documento, DateOnly? vence, EstadoDocumento estado) =>
        new(Guid.NewGuid(), trabajador, "Instalaciones Vega S.L.", documento, vence, estado);

    // ---------------------------------------------------------------- arnés

    private NavigationManager Navegacion => Services.GetRequiredService<NavigationManager>();

    private (IRenderedComponent<ReportesPagina> Cut, MediadorControlado Mediador) Renderizar(Escenario escenario, string ruta = "reportes")
    {
        // La aplicación fija es-ES en Program.cs; aquí se fija en el flujo del
        // propio test, que es donde renderiza bUnit.
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("es-ES");
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("es-ES");

        var mediador = new MediadorControlado(escenario.Responder);
        Services.AddScoped<IMediator>(_ => mediador);
        Services.AddScoped<ToastService>();
        Services.AddScoped<PuertaAccesoDatos>();

        // [SupplyParameterFromQuery]: se llega navegando, igual que en el producto.
        Navegacion.NavigateTo(ruta);

        return (Render<ReportesPagina>(), mediador);
    }

    private static Task Generar(IRenderedComponent<ReportesPagina> cut) =>
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Generar vista previa").ClickAsync(new MouseEventArgs());

    private static Task ElegirInforme(IRenderedComponent<ReportesPagina> cut, string titulo) =>
        cut.FindAll("[role=radio]").Single(b => b.QuerySelector(".titulo-item-informe")!.TextContent == titulo).ClickAsync(new MouseEventArgs());

    /// <summary>Elige el Cliente empresarial como una persona: lo busca en el combobox y pulsa su opción.</summary>
    private static Task EscribirCliente(IRenderedComponent<ReportesPagina> cut, string razonSocial) =>
        AyudasCampoBuscarSelect.ElegirAsync(cut.FindComponent<CampoBuscarSelect>(), razonSocial);

    private static string Texto(IElement elemento) => elemento.TextContent.Trim();

    private static IReadOnlyList<string> Celdas(IElement fila) => fila.QuerySelectorAll("td").Select(Texto).ToList();

    private static IReadOnlyList<IElement> FilasHoja(IRenderedComponent<ReportesPagina> cut) =>
        cut.FindAll(".tabla-hoja-informe tbody tr");

    private static IReadOnlyList<string> Descargas(IRenderedComponent<ReportesPagina> cut) =>
        cut.FindAll("a.boton-exportar-informe").Select(a => a.GetAttribute("href")!).ToList();

    private static IElement EnviarPorComunicaciones(IRenderedComponent<ReportesPagina> cut) =>
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Enviar por Comunicaciones…");

    /// <summary>Títulos de la biblioteca en su orden visual, el que siguen las flechas.</summary>
    private static readonly string[] OrdenBiblioteca = ["Vigencia documental", "Incidencias", "Asignaciones activas"];

    private static IElement OpcionInforme(IRenderedComponent<ReportesPagina> cut, string titulo) =>
        cut.FindAll("[role=radiogroup] [role=radio]").Single(b => b.QuerySelector(".titulo-item-informe")!.TextContent == titulo);

    /// <summary>
    /// Las referencias que la página capturó con <c>@ref</c> para sus opciones,
    /// en el orden de la biblioteca. bUnit 2.9 pinta el atributo
    /// <c>blazor:elementreference</c> vacío, así que el marcado no permite
    /// saber a qué botón apunta una llamada a <c>FocusAsync</c>: se lee el campo
    /// privado de la página, que es exactamente lo que ella enfoca.
    /// </summary>
    private static ElementReference[] ReferenciasInformes(IRenderedComponent<ReportesPagina> cut)
    {
        var campo = typeof(ReportesPagina).GetField("_referenciasInformes",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        campo.Should().NotBeNull("si el campo cambia de nombre, esta prueba tiene que enterarse, no pasar en falso");
        return (ElementReference[])campo!.GetValue(cut.Instance)!;
    }

    private IEnumerable<JSRuntimeInvocation> PeticionesDeFoco() =>
        JSInterop.Invocations.Where(i => i.Identifier.Contains("focus", StringComparison.OrdinalIgnoreCase));

    // ---------------------------------------------------------------- generar

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Si_falla_un_selector_no_se_genera_ni_descarga_un_informe_mas_amplio(
        bool fallaCliente, bool asignaciones)
    {
        var escenario = new Escenario();
        escenario.Interceptar = q => (fallaCliente ? q is ObtenerClientesParaSelectorQuery : q is ObtenerCentrosParaSelectorQuery)
            ? Task.FromException<object?>(new InvalidOperationException()) : null;
        var (cut, mediador) = Renderizar(escenario, $"reportes?clienteId={ClienteA}&centroId={CentroA1}");
        if (asignaciones) await ElegirInforme(cut, "Asignaciones activas");

        await Generar(cut);
        mediador.Enviados.OfType<GenerarInformeVigenciaQuery>().Should().BeEmpty();
        mediador.Enviados.OfType<GenerarInformeAsignacionesQuery>().Should().BeEmpty();
        mediador.Enviados.OfType<RegistrarHistorialInformeCommand>().Should().BeEmpty();
        Descargas(cut).Should().BeEmpty();
        Navegacion.Uri.Should().Contain($"centroId={CentroA1}");

        escenario.Interceptar = _ => null;
        await cut.Find("[role=alert] .estado-vacio-accion button").ClickAsync(new MouseEventArgs());

        if (asignaciones)
            mediador.Enviados.OfType<GenerarInformeAsignacionesQuery>().Should().ContainSingle()
                .Which.Should().Be(new GenerarInformeAsignacionesQuery(ClienteA, CentroA1));
        else
            mediador.Enviados.OfType<GenerarInformeVigenciaQuery>().Should().ContainSingle()
                .Which.Should().Be(new GenerarInformeVigenciaQuery(ClienteA, CentroA1, true));
        Descargas(cut).Should().HaveCount(2).And.OnlyContain(url =>
            url.Contains($"clienteId={ClienteA}") && url.Contains($"centroId={CentroA1}"));
    }

    [Fact]
    public async Task Otro_enlace_en_la_misma_pagina_retira_las_descargas_anteriores_hasta_validar_el_Centro()
    {
        var escenario = new Escenario();
        var (cut, mediador) = Renderizar(escenario);
        await Generar(cut);
        Descargas(cut).Should().HaveCount(2);

        escenario.Interceptar = q => q is ObtenerCentrosParaSelectorQuery
            ? Task.FromException<object?>(new InvalidOperationException()) : null;
        await cut.InvokeAsync(() => Navegacion.NavigateTo($"reportes?clienteId={ClienteA}&centroId={CentroA1}"));
        cut.WaitForAssertion(() => Descargas(cut).Should().BeEmpty());
        await Generar(cut);
        mediador.Enviados.OfType<GenerarInformeVigenciaQuery>().Should().ContainSingle();
        mediador.Enviados.OfType<RegistrarHistorialInformeCommand>().Should().ContainSingle();

        escenario.Interceptar = _ => null;
        await Generar(cut);
        mediador.Enviados.OfType<GenerarInformeVigenciaQuery>().Last().Should()
            .Be(new GenerarInformeVigenciaQuery(ClienteA, CentroA1, true));
        Descargas(cut).Should().HaveCount(2).And.OnlyContain(url =>
            url.Contains($"clienteId={ClienteA}") && url.Contains($"centroId={CentroA1}"));
    }

    [Fact]
    public async Task Generar_mientras_se_valida_el_Centro_del_enlace_no_pide_todos_los_Centros()
    {
        var centros = new TaskCompletionSource<object?>();
        var escenario = new Escenario { Interceptar = q => q is ObtenerCentrosParaSelectorQuery ? centros.Task : null };
        var (cut, mediador) = Renderizar(escenario, $"reportes?clienteId={ClienteA}&centroId={CentroA1}");

        await Generar(cut);
        mediador.Enviados.OfType<GenerarInformeVigenciaQuery>().Should().BeEmpty();
        Descargas(cut).Should().BeEmpty();

        await cut.InvokeAsync(() => centros.SetResult(escenario.Centros[ClienteA].ToList()));
        cut.WaitForAssertion(() => mediador.Enviados.OfType<ObtenerHistorialInformesQuery>().Should().ContainSingle());
        await Generar(cut);
        mediador.Enviados.OfType<GenerarInformeVigenciaQuery>().Should().ContainSingle()
            .Which.CentroId.Should().Be(CentroA1);
    }

    [Fact]
    public async Task Generar_vigencia_envia_el_cliente_y_el_centro_del_enlace_y_pinta_lo_que_devuelve()
    {
        var (cut, mediador) = Renderizar(new Escenario(), $"reportes?clienteId={ClienteA}&centroId={CentroA1}");

        await Generar(cut);

        // Las filas se comprueban ANTES que el parámetro: el doble filtra por
        // centro, así que una pantalla que no enviara el centro caería aquí,
        // por pintar la fila de la Nave Sur, y no solo por la consulta.
        var filas = FilasHoja(cut);
        filas.Select(f => Celdas(f)[0]).Should().Equal(["Juan Pérez", "Iker Mena", "David Rey"],
            "con la Nave Norte elegida solo se pintan sus filas; Nuria Salas es de la Nave Sur");
        Celdas(filas[0]).Should().Equal("Juan Pérez", "Instalaciones Vega S.L.", "Formación PRL — 20 h", "02/08/2026", "Vencido");
        Celdas(filas[2]).Should().Equal("David Rey", "Instalaciones Vega S.L.", "Alta en Seguridad Social", "Sin caducidad", "Sin caducidad");

        Texto(cut.Find(".titulo-hoja-informe")).Should().Be($"Informe de vigencia documental — {NombreA}");
        cut.FindAll(".metadato-hoja-informe").Select(Texto).Last()
            .Should().Be("Abarca: Solo centro: Nave Norte · incluye los vigentes · 3 documentos");
        mediador.Enviados.OfType<GenerarInformeVigenciaQuery>().Should().ContainSingle()
            .Which.Should().Be(new GenerarInformeVigenciaQuery(ClienteA, CentroA1, true),
                "el enlace profundo desde Centro 360 preselecciona Cliente y centro");
    }

    [Fact]
    public async Task La_nota_de_la_hoja_no_promete_que_las_descargas_lleven_las_mismas_filas()
    {
        var (cut, _) = Renderizar(new Escenario(), $"reportes?clienteId={ClienteA}");

        await Generar(cut);

        // Cada descarga vuelve a ejecutar su consulta (ReportesEndpoints), no
        // descarga una instantánea de la vista previa: si los datos cambian
        // entre medias, las filas pueden diferir.
        var nota = Texto(cut.Find(".nota-vista-previa-informe"));
        nota.Should().Be("Vista previa · el PDF y el Excel se generan con estos mismos filtros en el momento de descargarlos; "
            + "si los datos cambiaron desde la vista previa, pueden no coincidir con ella");
        nota.Should().NotContain("mismas filas");
    }

    [Fact]
    public async Task Incidencias_pide_solo_vencidos_y_urgentes_y_no_ofrece_la_casilla_de_vigentes()
    {
        var (cut, mediador) = Renderizar(new Escenario(), $"reportes?clienteId={ClienteA}");

        await ElegirInforme(cut, "Incidencias");

        cut.FindAll("[role=radio]").Single(b => b.GetAttribute("aria-checked") == "true")
            .QuerySelector(".titulo-item-informe")!.TextContent.Should().Be("Incidencias");
        cut.FindAll(".opcion-checkbox-informe input").Should().BeEmpty();

        await Generar(cut);

        mediador.Enviados.OfType<GenerarInformeVigenciaQuery>().Single().IncluirVigentes.Should().BeFalse();
        Texto(cut.Find(".titulo-hoja-informe")).Should().Be($"Informe de incidencias — {NombreA}");
        FilasHoja(cut).Select(f => Celdas(f)[4]).Should().Equal("Vencido", "Por vencer");
    }

    [Fact]
    public async Task Desmarcar_vigentes_en_vigencia_se_envia_y_la_hoja_lo_dice()
    {
        var (cut, mediador) = Renderizar(new Escenario(), $"reportes?clienteId={ClienteA}");

        await cut.Find(".opcion-checkbox-informe input").ChangeAsync(new ChangeEventArgs { Value = false });
        await Generar(cut);

        mediador.Enviados.OfType<GenerarInformeVigenciaQuery>().Single()
            .Should().Be(new GenerarInformeVigenciaQuery(ClienteA, null, false));
        cut.FindAll(".metadato-hoja-informe").Select(Texto).Last()
            .Should().Be($"Abarca: {NombreA} · todo el Cliente · solo vencidos y por vencer (urgente) · 2 documentos");
        Descargas(cut).Should().Contain($"/reportes/vigencia.pdf?clienteId={ClienteA}&incluirVigentes=false");
    }

    [Fact]
    public async Task Asignaciones_pide_su_propia_consulta_y_descarga_sin_incluirVigentes()
    {
        var (cut, mediador) = Renderizar(new Escenario(), $"reportes?clienteId={ClienteB}");

        await ElegirInforme(cut, "Asignaciones activas");
        await Generar(cut);

        mediador.Enviados.OfType<GenerarInformeAsignacionesQuery>().Should().ContainSingle()
            .Which.Should().Be(new GenerarInformeAsignacionesQuery(ClienteB, null));
        mediador.Enviados.OfType<GenerarInformeVigenciaQuery>().Should().BeEmpty();
        Celdas(FilasHoja(cut).Single()).Should().Equal("Laura Ortiz", "Planta Zaragoza", "01/03/2026");
        Descargas(cut).Should().Equal(
            $"/reportes/asignaciones.pdf?clienteId={ClienteB}",
            $"/reportes/asignaciones.xlsx?clienteId={ClienteB}");
    }

    // ---------------------------------------------------------------- biblioteca con teclado

    [Fact]
    public void La_biblioteca_es_un_radiogroup_con_nombre_y_una_sola_parada_de_tabulador()
    {
        var (cut, _) = Renderizar(new Escenario());

        var grupo = cut.Find("[role=radiogroup]");
        var idTitulo = grupo.GetAttribute("aria-labelledby");
        idTitulo.Should().NotBeNullOrEmpty();
        Texto(cut.Find($"#{idTitulo}")).Should().Be("Biblioteca");

        OrdenBiblioteca.Select(t => OpcionInforme(cut, t).GetAttribute("tabindex"))
            .Should().Equal(["0", "-1", "-1"], "solo la opción marcada entra en el orden de tabulación");
    }

    /// <summary>
    /// Abajo/derecha van a la siguiente opción y arriba/izquierda a la
    /// anterior, dando la vuelta en los extremos. Del foco solo se observa que
    /// la página LLAMA a <c>FocusAsync</c> con la referencia del botón destino
    /// (bUnit registra la invocación); que el navegador lo mueva de verdad
    /// sería un E2E.
    /// </summary>
    [Theory]
    [InlineData("Vigencia documental", "ArrowDown", "Incidencias")]
    [InlineData("Vigencia documental", "ArrowRight", "Incidencias")]
    [InlineData("Incidencias", "ArrowDown", "Asignaciones activas")]
    [InlineData("Asignaciones activas", "ArrowDown", "Vigencia documental")]
    [InlineData("Asignaciones activas", "ArrowRight", "Vigencia documental")]
    [InlineData("Vigencia documental", "ArrowUp", "Asignaciones activas")]
    [InlineData("Vigencia documental", "ArrowLeft", "Asignaciones activas")]
    [InlineData("Asignaciones activas", "ArrowUp", "Incidencias")]
    [InlineData("Incidencias", "ArrowLeft", "Vigencia documental")]
    public async Task Cada_flecha_marca_la_opcion_destino_y_le_pide_el_foco(string inicio, string tecla, string destino)
    {
        var (cut, _) = Renderizar(new Escenario());
        if (inicio != OrdenBiblioteca[0])
            await OpcionInforme(cut, inicio).ClickAsync(new MouseEventArgs());
        PeticionesDeFoco().Should().BeEmpty("el clic marca, pero no pide el foco por su cuenta");

        await OpcionInforme(cut, inicio).KeyDownAsync(new KeyboardEventArgs { Key = tecla });

        foreach (var titulo in OrdenBiblioteca)
        {
            var opcion = OpcionInforme(cut, titulo);
            var esDestino = titulo == destino;
            opcion.GetAttribute("aria-checked").Should().Be(esDestino ? "true" : "false", $"{tecla} desde «{inicio}» lleva a «{destino}»");
            opcion.GetAttribute("tabindex").Should().Be(esDestino ? "0" : "-1");
        }

        var foco = PeticionesDeFoco().Should().ContainSingle().Subject;
        var referenciaDestino = ReferenciasInformes(cut)[Array.IndexOf(OrdenBiblioteca, destino)];
        referenciaDestino.Id.Should().NotBeNullOrEmpty("sin @ref capturado la comparación no distinguiría nada");
        foco.Arguments[0].Should().BeOfType<ElementReference>()
            .Which.Id.Should().Be(referenciaDestino.Id, "el foco se pide para la opción destino, no para la de origen");
    }

    [Fact]
    public async Task Una_tecla_ajena_al_patron_no_cambia_de_informe_ni_mueve_el_foco()
    {
        var (cut, _) = Renderizar(new Escenario());

        await OpcionInforme(cut, "Vigencia documental").KeyDownAsync(new KeyboardEventArgs { Key = "Home" });

        OpcionInforme(cut, "Vigencia documental").GetAttribute("aria-checked").Should().Be("true");
        PeticionesDeFoco().Should().BeEmpty("sin opción destino no hay foco que pedir");
    }

    [Fact]
    public async Task Cambiar_de_informe_con_las_flechas_retira_la_vista_previa_igual_que_el_clic()
    {
        var (cut, _) = Renderizar(new Escenario(), $"reportes?clienteId={ClienteA}");
        await Generar(cut);
        cut.FindAll(".hoja-informe").Should().ContainSingle();

        await OpcionInforme(cut, "Vigencia documental").KeyDownAsync(new KeyboardEventArgs { Key = "ArrowDown" });

        OpcionInforme(cut, "Incidencias").GetAttribute("aria-checked").Should().Be("true");
        cut.FindAll(".hoja-informe").Should().BeEmpty("la hoja era de vigencia y el informe elegido ahora es Incidencias");
        cut.FindAll("a.boton-exportar-informe").Should().BeEmpty();
        EnviarPorComunicaciones(cut).HasAttribute("disabled").Should().BeTrue();
        cut.FindAll(".opcion-checkbox-informe input").Should().BeEmpty("Incidencias no ofrece la casilla de vigentes");
        Texto(cut.Find(".estado-vacio h3")).Should().Be("Genera una vista previa");
    }

    // ---------------------------------------------------------------- anuncios

    [Fact]
    public async Task El_progreso_se_anuncia_desde_una_region_de_estado_que_ya_existia_antes_de_generar()
    {
        var vigencia = new TaskCompletionSource<object?>();
        var escenario = new Escenario();
        escenario.Interceptar = p => p is GenerarInformeVigenciaQuery ? vigencia.Task : null;
        var (cut, _) = Renderizar(escenario, $"reportes?clienteId={ClienteA}");

        // La región tiene que estar en el DOM ANTES de que llegue el progreso:
        // un lector de pantalla no anuncia una región viva que nace con su contenido.
        var region = cut.Find(".region-progreso-informe");
        region.GetAttribute("role").Should().Be("status");
        region.GetAttribute("aria-live").Should().Be("polite");
        region.QuerySelectorAll(".progreso-carga").Should().BeEmpty();

        var generacion = Generar(cut);
        cut.WaitForAssertion(() =>
            cut.FindAll(".region-progreso-informe[role=status][aria-live=polite] .progreso-carga").Should().ContainSingle());
        cut.Find(".region-progreso-informe").ClassList.Should().NotContain("region-progreso-informe-vacia");

        await cut.InvokeAsync(() => vigencia.SetResult(escenario.VigenciaSegun(new GenerarInformeVigenciaQuery(ClienteA, null, true))));
        await generacion;

        FilasHoja(cut).Should().HaveCount(4);
        cut.Find(".region-progreso-informe").QuerySelectorAll(".progreso-carga").Should().BeEmpty();
        cut.Find(".region-progreso-informe").ClassList.Should().Contain("region-progreso-informe-vacia");
    }

    [Fact]
    public async Task El_error_de_generacion_se_anuncia_como_alerta_y_desaparece_al_reintentar_con_exito()
    {
        var llamadas = 0;
        var escenario = new Escenario();
        escenario.Vigencia = q =>
        {
            if (++llamadas == 1) throw new InvalidOperationException("Base de datos caída (simulada).");
            return escenario.VigenciaSegun(q);
        };
        var (cut, _) = Renderizar(escenario, $"reportes?clienteId={ClienteA}");
        cut.FindAll("[role=alert]").Should().BeEmpty("«Genera una vista previa» es un estado inicial, no un error");

        await Generar(cut);

        Texto(cut.Find("[role=alert] .estado-vacio h3")).Should().Be("No pudimos generar la vista previa");

        await cut.Find("[role=alert] .estado-vacio-accion button").ClickAsync(new MouseEventArgs());

        cut.FindAll("[role=alert]").Should().BeEmpty();
        FilasHoja(cut).Should().HaveCount(4);
    }

    // ---------------------------------------------------------------- descargas y filtros

    [Fact]
    public async Task Sin_vista_previa_no_hay_nada_que_descargar_ni_enviar()
    {
        var (cut, _) = Renderizar(new Escenario(), $"reportes?clienteId={ClienteA}");

        cut.FindAll("a.boton-exportar-informe").Should().BeEmpty(
            "antes eran enlaces con href atenuados solo por CSS: con el teclado se descargaban igual");
        cut.FindAll(".boton-exportar-informe[aria-disabled=true]").Should().HaveCount(2);
        EnviarPorComunicaciones(cut).HasAttribute("disabled").Should().BeTrue();

        // Los botones atenuados dicen por qué: una pista visible, enlazada con aria-describedby.
        cut.Find("#pista-descarga-informe").TextContent.Trim().Should().Be("Genera la vista previa para descargar el informe o enviarlo.");
        cut.FindAll(".boton-exportar-informe[aria-disabled=true]")
            .Should().OnlyContain(b => b.GetAttribute("aria-describedby") == "pista-descarga-informe");
        EnviarPorComunicaciones(cut).GetAttribute("aria-describedby").Should().Be("pista-descarga-informe");

        await Generar(cut);

        cut.FindAll("#pista-descarga-informe").Should().BeEmpty("con vista previa ya se puede descargar");
        EnviarPorComunicaciones(cut).HasAttribute("aria-describedby").Should().BeFalse();

        Descargas(cut).Should().Equal(
            $"/reportes/vigencia.pdf?clienteId={ClienteA}&incluirVigentes=true",
            $"/reportes/vigencia.xlsx?clienteId={ClienteA}&incluirVigentes=true");
        EnviarPorComunicaciones(cut).HasAttribute("disabled").Should().BeFalse();
    }

    [Fact]
    public async Task El_envio_del_informe_se_etiqueta_como_informe_en_el_rastro_de_salida()
    {
        var (cut, _) = Renderizar(new Escenario(), $"reportes?clienteId={ClienteA}");
        await Generar(cut);

        cut.FindComponent<CaeManager.Web.Components.DesignSystem.RedactarMensajeDrawer>().Instance.Origen
            .Should().Be(CaeManager.Application.Comunicaciones.OrigenSalidaComunicacion.Informe);
    }

    [Fact]
    public async Task Consulta_genera_y_descarga_el_informe_sin_que_se_le_ofrezca_enviarlo_por_comunicaciones()
    {
        // Enviar abre el redactor, que manda EnviarMensajeNuevoCommand: ICommand que
        // AutorizacionEscrituraBehavior deniega a Consulta. Generar y descargar son lectura.
        this.ConRolDeEscritura(Roles.Consulta);
        var (cut, _) = Renderizar(new Escenario(), $"reportes?clienteId={ClienteA}");

        await Generar(cut);

        Descargas(cut).Should().HaveCount(2, "las descargas son lectura: se ofrecen");
        cut.FindAll("button").Select(b => b.TextContent.Trim()).Should().NotContain("Enviar por Comunicaciones…");
    }

    [Fact]
    public async Task Cambiar_de_cliente_tras_generar_retira_la_hoja_y_sus_descargas_y_lo_escribe_en_la_url()
    {
        var (cut, _) = Renderizar(new Escenario(), $"reportes?clienteId={ClienteA}");
        await Generar(cut);
        cut.FindAll(".hoja-informe").Should().ContainSingle();

        await EscribirCliente(cut, NombreB);

        cut.FindAll(".hoja-informe").Should().BeEmpty(
            "la hoja era de Refrielectric y el filtro dice ahora Montajes Ebro: antes seguía en pantalla y «Descargar PDF» bajaba otro informe");
        cut.FindAll("a.boton-exportar-informe").Should().BeEmpty();
        EnviarPorComunicaciones(cut).HasAttribute("disabled").Should().BeTrue();
        Texto(cut.Find(".estado-vacio h3")).Should().Be("Genera una vista previa");
        Navegacion.Uri.Should().Contain($"clienteId={ClienteB}").And.NotContain(ClienteA.ToString());
    }

    [Fact]
    public async Task Quitar_el_filtro_de_cliente_limpia_la_url_y_avisa_de_que_abarca_toda_la_cartera()
    {
        var (cut, mediador) = Renderizar(new Escenario(), $"reportes?clienteId={ClienteA}&centroId={CentroA1}");
        cut.FindAll(".aviso-sin-cliente-informe").Should().BeEmpty();
        cut.Find(".campo-centro-informe select").GetAttribute("value").Should().Be(CentroA1.ToString());

        await cut.Find("button.quitar-filtro-cliente").ClickAsync(new MouseEventArgs());

        Navegacion.Uri.Should().NotContain("clienteId").And.NotContain("centroId",
            "con el clienteId viejo en la URL, recargar la página volvía a filtrar por el cliente quitado");
        Texto(cut.Find(".aviso-sin-cliente-informe")).Should().Be("Sin filtrar por Cliente: la vista previa abarca toda tu cartera");
        cut.FindAll(".campo-cliente-informe .csa-valor:not(.csa-marcador)").Should().BeEmpty("el combobox vuelve al marcador: ningún Cliente elegido");
        cut.Find(".campo-centro-informe select").HasAttribute("disabled").Should().BeTrue();
        cut.FindAll("button.quitar-filtro-cliente").Should().BeEmpty();

        await Generar(cut);

        mediador.Enviados.OfType<GenerarInformeVigenciaQuery>().Single()
            .Should().Be(new GenerarInformeVigenciaQuery(null, null, true));
        Texto(cut.Find(".titulo-hoja-informe")).Should().Be("Informe de vigencia documental");
    }

    [Fact]
    public async Task Elegir_un_centro_lo_envia_y_lo_escribe_en_la_url()
    {
        var (cut, mediador) = Renderizar(new Escenario(), $"reportes?clienteId={ClienteB}");

        cut.FindAll(".campo-centro-informe option").Select(Texto)
            .Should().Equal("Todos los centros del Cliente", "Solo centro: Planta Zaragoza");
        await cut.Find(".campo-centro-informe select").ChangeAsync(new ChangeEventArgs { Value = CentroB1.ToString() });
        Navegacion.Uri.Should().Contain($"centroId={CentroB1}").And.Contain($"clienteId={ClienteB}");

        await Generar(cut);

        mediador.Enviados.OfType<GenerarInformeVigenciaQuery>().Single()
            .Should().Be(new GenerarInformeVigenciaQuery(ClienteB, CentroB1, true));
    }

    // ---------------------------------------------------------------- carreras

    [Fact]
    public async Task Una_vista_previa_pedida_con_el_cliente_anterior_no_se_pinta_bajo_el_nuevo()
    {
        var vigenciaA = new TaskCompletionSource<object?>();
        var escenario = new Escenario();
        escenario.Interceptar = p => p is GenerarInformeVigenciaQuery q && q.ClienteId == ClienteA ? vigenciaA.Task : null;
        var (cut, mediador) = Renderizar(escenario, $"reportes?clienteId={ClienteA}");

        var primera = Generar(cut);
        cut.WaitForAssertion(() => mediador.Enviados.OfType<GenerarInformeVigenciaQuery>().Should().ContainSingle());

        await EscribirCliente(cut, NombreB);
        await Generar(cut);
        FilasHoja(cut).Select(f => Celdas(f)[0]).Should().Equal("Laura Ortiz");

        // La de Refrielectric llega ahora, tarde.
        await cut.InvokeAsync(() => vigenciaA.SetResult(escenario.VigenciaSegun(new GenerarInformeVigenciaQuery(ClienteA, null, true))));
        await primera;

        Texto(cut.Find(".titulo-hoja-informe")).Should().Be($"Informe de vigencia documental — {NombreB}");
        FilasHoja(cut).Select(f => Celdas(f)[0]).Should().Equal(["Laura Ortiz"],
            "la respuesta de Refrielectric llegó después de pedir la de Montajes Ebro y ya no es la vigente");
        mediador.Enviados.OfType<RegistrarHistorialInformeCommand>().Should().ContainSingle()
            .Which.ClienteId.Should().Be(ClienteB, "un informe descartado no se anota en el historial");
    }

    [Fact]
    public async Task Quitar_el_filtro_mientras_genera_descarta_lo_que_llegue_despues()
    {
        var vigenciaA = new TaskCompletionSource<object?>();
        var escenario = new Escenario();
        escenario.Interceptar = p => p is GenerarInformeVigenciaQuery ? vigenciaA.Task : null;
        var (cut, mediador) = Renderizar(escenario, $"reportes?clienteId={ClienteA}");

        var generacion = Generar(cut);
        cut.WaitForAssertion(() => cut.FindAll(".progreso-carga").Should().ContainSingle());

        await cut.Find("button.quitar-filtro-cliente").ClickAsync(new MouseEventArgs());
        cut.FindAll(".progreso-carga").Should().BeEmpty("cambiar el filtro deja de esperar la vista previa anterior");

        await cut.InvokeAsync(() => vigenciaA.SetResult(escenario.VigenciaSegun(new GenerarInformeVigenciaQuery(ClienteA, null, true))));
        await generacion;

        cut.FindAll(".hoja-informe").Should().BeEmpty();
        cut.FindAll("a.boton-exportar-informe").Should().BeEmpty();
        mediador.Enviados.OfType<RegistrarHistorialInformeCommand>().Should().BeEmpty();
    }

    [Fact]
    public async Task Los_centros_del_cliente_anterior_que_llegan_tarde_se_descartan()
    {
        var centrosA = new TaskCompletionSource<object?>();
        var escenario = new Escenario();
        escenario.Interceptar = p => p is ObtenerCentrosParaSelectorQuery { ClienteId: var id } && id == ClienteA ? centrosA.Task : null;
        var (cut, mediador) = Renderizar(escenario);

        var eleccionA = EscribirCliente(cut, NombreA);
        cut.WaitForAssertion(() => mediador.Enviados.OfType<ObtenerCentrosParaSelectorQuery>().Should().ContainSingle());
        await EscribirCliente(cut, NombreB);

        await cut.InvokeAsync(() => centrosA.SetResult(escenario.Centros[ClienteA].ToList()));
        await eleccionA;

        cut.FindAll(".campo-centro-informe option").Select(Texto)
            .Should().Equal(["Todos los centros del Cliente", "Solo centro: Planta Zaragoza"],
                "los centros de Refrielectric llegaron tarde y el cliente elegido es Montajes Ebro");
    }

    // ---------------------------------------------------------------- estados

    [Fact]
    public async Task Si_la_generacion_revienta_lo_dice_y_reintentar_la_recupera()
    {
        var llamadas = 0;
        var escenario = new Escenario();
        escenario.Vigencia = q =>
        {
            if (++llamadas == 1) throw new InvalidOperationException("Base de datos caída (simulada).");
            return escenario.VigenciaSegun(q);
        };
        var (cut, _) = Renderizar(escenario, $"reportes?clienteId={ClienteA}");

        await Generar(cut);

        Texto(cut.Find(".estado-vacio h3")).Should().Be("No pudimos generar la vista previa");
        cut.FindAll(".progreso-carga").Should().BeEmpty();

        await cut.Find(".estado-vacio-accion button").ClickAsync(new MouseEventArgs());

        llamadas.Should().Be(2);
        FilasHoja(cut).Should().HaveCount(4);
    }

    [Fact]
    public async Task Un_filtro_fuera_de_cartera_no_pinta_informe_ni_se_anota_en_el_historial()
    {
        var escenario = new Escenario { Vigencia = _ => null };
        var (cut, mediador) = Renderizar(escenario, $"reportes?clienteId={ClienteA}");

        await Generar(cut);

        Texto(cut.Find(".estado-vacio h3")).Should().Be("No hay informe que mostrar para ese filtro");
        cut.FindAll("a.boton-exportar-informe").Should().BeEmpty();
        mediador.Enviados.OfType<RegistrarHistorialInformeCommand>().Should().BeEmpty();
    }

    [Fact]
    public async Task Sin_filas_la_hoja_lo_dice_en_vez_de_pintar_una_tabla_vacia()
    {
        var escenario = new Escenario();
        escenario.Documentos.RemoveAll(d => d.Fila.Estado is EstadoDocumento.Vencido or EstadoDocumento.Urgente);
        var (cut, _) = Renderizar(escenario, $"reportes?clienteId={ClienteA}");
        await ElegirInforme(cut, "Incidencias");

        await Generar(cut);

        cut.FindAll(".tabla-hoja-informe").Should().BeEmpty();
        Texto(cut.Find(".vacio-hoja-informe")).Should().Be("Ningún documento vencido ni por vencer (urgente) con estos filtros.");
        cut.FindAll(".metadato-hoja-informe").Select(Texto).Last().Should().EndWith("· 0 documentos");
    }

    /// <summary>
    /// Con exactamente una fila, la cabecera usa el singular de su recurso
    /// (<c>ConteoDocumentosUno</c>, <c>ConteoAsignacionesActivasUno</c>); los
    /// demás tests solo ven el plural. El Cliente empresarial B tiene una sola fila
    /// de vigencia (Laura Ortiz) y una sola asignación.
    /// </summary>
    [Fact]
    public async Task Con_una_sola_fila_la_cabecera_cuenta_en_singular()
    {
        var (cut, _) = Renderizar(new Escenario(), $"reportes?clienteId={ClienteB}");

        await Generar(cut);
        cut.FindAll(".metadato-hoja-informe").Select(Texto).Last()
            .Should().Be($"Abarca: {NombreB} · todo el Cliente · incluye los vigentes · 1 documento");

        await ElegirInforme(cut, "Asignaciones activas");
        await Generar(cut);
        cut.FindAll(".metadato-hoja-informe").Select(Texto).Last()
            .Should().Be($"Abarca: {NombreB} · todo el Cliente · 1 asignación activa");
    }

    /// <summary>
    /// Sin fecha no siempre es «Sin caducidad»: si nadie ha confirmado la vigencia,
    /// la celda no afirma que el documento no caduque, pero tampoco la deja en «—»:
    /// «—» oculta un estado conocido, así que dice «Sin confirmar» (decisión del
    /// propietario, 2026-10-03; la misma función que Centro 360, Trabajador 360 y
    /// Subcontrata 360). Un estado sin fecha que no es ni «Sin caducidad» ni
    /// «Sin confirmar» sigue en «—».
    /// </summary>
    [Fact]
    public async Task Un_documento_sin_vigencia_confirmada_dice_Sin_confirmar_y_no_se_pinta_como_que_no_caduca_ni_como_raya()
    {
        var escenario = new Escenario();
        escenario.Documentos.Add(new(ClienteB, CentroB1,
            Documento("Marta Gil", "Formación en espacios confinados", null, EstadoDocumento.SinConfirmar)));
        var (cut, _) = Renderizar(escenario, $"reportes?clienteId={ClienteB}");

        await Generar(cut);

        var fila = FilasHoja(cut).Single(f => Celdas(f)[0] == "Marta Gil");
        Celdas(fila)[3].Should().Be("Sin confirmar");
        Celdas(fila)[3].Should().NotContain("caduca", "sin fecha no es «no caduca»: nadie ha anotado hasta cuándo vale");
        Celdas(fila)[4].Should().Be("Sin confirmar");
    }

    /// <summary>
    /// Control del otro lado: un estado sin fecha que no es «Sin caducidad» ni «Sin confirmar» (aquí un hueco) no
    /// tiene vigencia que rotular y sigue en «—»; el informe no lo convierte en «Sin confirmar».
    /// </summary>
    [Fact]
    public async Task Un_estado_sin_fecha_que_no_es_ni_sin_caducidad_ni_sin_confirmar_sigue_en_raya()
    {
        var escenario = new Escenario();
        escenario.Documentos.Add(new(ClienteB, CentroB1,
            Documento("Marta Gil", "Formación en espacios confinados", null, EstadoDocumento.Faltante)));
        var (cut, _) = Renderizar(escenario, $"reportes?clienteId={ClienteB}");

        await Generar(cut);

        var fila = FilasHoja(cut).Single(f => Celdas(f)[0] == "Marta Gil");
        Celdas(fila)[3].Should().Be("—");
    }

    /// <summary>
    /// La hoja es la vista previa del archivo: para cada estado sin fecha, la celda «Vence» de la hoja y la columna
    /// «Vencimiento» del PDF que se genera con las mismas filas dicen lo mismo (la fecha, «Sin caducidad», «Sin confirmar» o «—»).
    /// </summary>
    [Fact]
    public async Task La_celda_Vence_de_la_hoja_coincide_con_la_columna_Vencimiento_del_PDF_en_cada_estado_sin_fecha()
    {
        var escenario = new Escenario();
        escenario.Documentos.Clear();
        FilaReporteDocumentoDto[] filas =
        [
            Documento("Ana Con Fecha", "Reconocimiento médico", new DateOnly(2027, 3, 1), EstadoDocumento.Vigente),
            Documento("Bea Sin Confirmar", "Reconocimiento médico", null, EstadoDocumento.SinConfirmar),
            Documento("Carlos Sin Caducidad", "Reconocimiento médico", null, EstadoDocumento.SinCaducidad),
            Documento("Dora Falta", "Reconocimiento médico", null, EstadoDocumento.Faltante)
        ];
        foreach (var fila in filas)
            escenario.Documentos.Add(new(ClienteB, CentroB1, fila));
        var (cut, _) = Renderizar(escenario, $"reportes?clienteId={ClienteB}");

        await Generar(cut);

        var hoja = FilasHoja(cut).ToDictionary(f => Celdas(f)[0], f => Celdas(f)[3]);
        var pdf = LectorInformeVigenciaExportado.FilasDelPdf(new InformeVigenciaDto("x", filas))
            .ToDictionary(f => f[1], f => f[4]);

        hoja.Should().Equal(new Dictionary<string, string>
        {
            ["Ana Con Fecha"] = "01/03/2027",
            ["Bea Sin Confirmar"] = "Sin confirmar",
            ["Carlos Sin Caducidad"] = "Sin caducidad",
            ["Dora Falta"] = "—"
        });
        pdf.Should().Equal(hoja, "lo que se ve y lo que se descarga tienen que decir lo mismo");
    }

    // ---------------------------------------------------------------- historial

    [Fact]
    public async Task Generar_anota_el_informe_en_el_historial_y_lo_recarga_con_el_nombre_de_quien_lo_genero()
    {
        var (cut, mediador) = Renderizar(new Escenario(), $"reportes?clienteId={ClienteA}");
        Texto(cut.Find(".vacio-historial-informes")).Should().Be("Todavía no se ha generado ningún informe.");

        await Generar(cut);

        mediador.Enviados.OfType<RegistrarHistorialInformeCommand>().Should().ContainSingle()
            .Which.Should().Be(new RegistrarHistorialInformeCommand("Vigencia documental", ClienteA, NombreA));
        var item = cut.Find(".item-historial-informes");
        Texto(item.QuerySelector(".nombre-item-historial-informes")!).Should().Be("Vigencia documental");
        Texto(item.QuerySelector(".detalle-item-historial-informes")!).Should().Be($"{NombreA} · Marta Rodríguez");
    }

    [Fact]
    public async Task Si_el_historial_no_carga_no_dice_que_no_hay_informes_y_reintentar_lo_recupera()
    {
        var llamadas = 0;
        var escenario = new Escenario();
        escenario.Historial.Add(new HistorialInformeDto(Guid.NewGuid(), "Incidencias", null, DateTime.UtcNow, UsuarioMarta));
        escenario.HistorialConsulta = _ =>
        {
            if (++llamadas == 1) throw new InvalidOperationException("Base de datos caída (simulada).");
            return escenario.Historial.ToList();
        };
        var (cut, _) = Renderizar(escenario);

        cut.Markup.Should().NotContain("Todavía no se ha generado ningún informe",
            "antes el fallo se tragaba y el panel afirmaba que no había informes");
        Texto(cut.Find(".error-historial-informes")).Should().StartWith("No pudimos cargar el historial.");

        await cut.Find(".error-historial-informes button").ClickAsync(new MouseEventArgs());

        llamadas.Should().Be(2);
        Texto(cut.Find(".detalle-item-historial-informes")).Should().Be("Toda la cartera · Marta Rodríguez");
    }

    // ---------------------------------------------------------------- vista previa acotada

    private const string ModuloVistaPrevia = "./js/vista-previa-informe.js";

    private BunitJSModuleInterop ModuloDeLaVistaPrevia()
    {
        var modulo = JSInterop.SetupModule(ModuloVistaPrevia);
        modulo.Mode = JSRuntimeMode.Loose;
        return modulo;
    }

    private static IElement BotonDeDesplazamiento(IRenderedComponent<ReportesPagina> cut, string etiqueta) =>
        cut.FindAll(".botones-desplazamiento-informe button").Single(b => b.GetAttribute("aria-label") == etiqueta);

    private static string LeerCssDeLaPagina()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "CaeManager.slnx")))
            dir = Path.GetDirectoryName(dir);
        dir.Should().NotBeNull("se necesita la raíz del repositorio");
        return File.ReadAllText(Path.Combine(dir!, "src", "CaeManager.Web", "Features", "Reportes", "Pages", "Reportes.razor.css"));
    }

    private static IEnumerable<string> CuerposCss(string css, string selector) =>
        System.Text.RegularExpressions.Regex.Matches(css, @"(?<![\w-])" + System.Text.RegularExpressions.Regex.Escape(selector) + @"\s*\{([^}]*)\}")
            .Select(m => m.Groups[1].Value);

    [Fact]
    public async Task La_hoja_va_en_un_panel_con_su_propio_desplazamiento_y_los_botones_quedan_fuera_de_lo_que_desplaza()
    {
        ModuloDeLaVistaPrevia();
        var (cut, _) = Renderizar(new Escenario(), $"reportes?clienteId={ClienteA}");

        await Generar(cut);

        var panel = cut.Find(".panel-vista-previa-informe");
        var mesa = panel.Children.SingleOrDefault(c => c.ClassList.Contains("mesa-vista-previa-informe"));
        mesa.Should().NotBeNull("la mesa con la hoja es lo que desplaza dentro del panel");
        mesa!.HasAttribute("tabindex").Should().BeFalse("si la hoja cabe no hay nada que desplazar: no es una parada de tabulador sin función");
        await cut.InvokeAsync(() => cut.Instance.CambiarDesbordamientoVistaPrevia(true));
        cut.Find(".mesa-vista-previa-informe").GetAttribute("tabindex").Should().Be("0",
            "una zona con desplazamiento tiene que poder recibir el foco para desplazarla con el teclado");
        mesa = cut.Find(".mesa-vista-previa-informe");
        mesa.GetAttribute("role").Should().Be("region");
        mesa.GetAttribute("aria-label").Should().Be("Vista previa del informe, con desplazamiento");
        mesa.QuerySelector("article.hoja-informe").Should().NotBeNull();
        mesa.QuerySelector(".nota-vista-previa-informe").Should().NotBeNull();
        mesa.QuerySelector(".botones-desplazamiento-informe").Should().BeNull(
            "los botones flotan sobre el panel; dentro de la mesa se irían con el contenido al desplazar");
        panel.Children.Should().Contain(c => c.ClassList.Contains("botones-desplazamiento-informe"));
    }

    [Fact]
    public void El_css_acota_la_altura_del_panel_y_da_desplazamiento_vertical_a_la_mesa()
    {
        var css = LeerCssDeLaPagina();

        CuerposCss(css, ".panel-vista-previa-informe").Should().Contain(c => c.Contains("max-height:") && c.Contains("100dvh"),
            "sin altura máxima ligada al viewport un informe de 131 documentos alarga la página sin fin");
        CuerposCss(css, ".mesa-vista-previa-informe").Should().Contain(c => System.Text.RegularExpressions.Regex.IsMatch(c, @"overflow-y\s*:\s*auto"),
            "la barra de desplazamiento vertical es de la hoja, no de la página");
        CuerposCss(css, ".mesa-vista-previa-informe").Should().Contain(c => c.Contains("min-height: 0"),
            "sin min-height:0 el hijo flex no encoge por debajo de su contenido y no llega a desplazar");
        CuerposCss(css, ".botones-desplazamiento-informe").Should().Contain(c => c.Contains("position: absolute"));
    }

    [Fact]
    public async Task Los_botones_de_desplazamiento_tienen_aria_label_y_estan_desactivados_mientras_la_hoja_no_desborda()
    {
        ModuloDeLaVistaPrevia();
        var (cut, _) = Renderizar(new Escenario(), $"reportes?clienteId={ClienteA}");

        await Generar(cut);

        foreach (var etiqueta in new[] { "Ir al principio", "Ir al final" })
        {
            var boton = BotonDeDesplazamiento(cut, etiqueta);
            boton.TagName.Should().Be("BUTTON", "un botón nativo responde a Intro y Espacio sin código");
            boton.GetAttribute("type").Should().Be("button");
            boton.HasAttribute("disabled").Should().BeTrue($"«{etiqueta}» no hace nada si la hoja cabe en el panel");
            boton.QuerySelector("svg")!.GetAttribute("aria-hidden").Should().Be("true", "el nombre accesible es el aria-label, no el dibujo");
        }
    }

    [Fact]
    public async Task Sin_vista_previa_no_hay_panel_ni_botones_y_cambiar_de_informe_los_retira()
    {
        var modulo = ModuloDeLaVistaPrevia();
        var (cut, _) = Renderizar(new Escenario(), $"reportes?clienteId={ClienteA}");
        cut.FindAll(".panel-vista-previa-informe").Should().BeEmpty();
        cut.FindAll(".botones-desplazamiento-informe").Should().BeEmpty();

        await Generar(cut);
        cut.WaitForAssertion(() => modulo.Invocations["observarDesbordamiento"].Should().ContainSingle());
        await cut.InvokeAsync(() => cut.Instance.CambiarDesbordamientoVistaPrevia(true));
        BotonDeDesplazamiento(cut, "Ir al final").HasAttribute("disabled").Should().BeFalse();

        await ElegirInforme(cut, "Incidencias");

        cut.FindAll(".panel-vista-previa-informe").Should().BeEmpty("cambiar de informe invalida la vista previa");
        cut.WaitForAssertion(() => modulo.Invocations["desconectar"].Should().ContainSingle(
            "el observador de una mesa que ya no está en el DOM sobra"));

        await Generar(cut);
        BotonDeDesplazamiento(cut, "Ir al final").HasAttribute("disabled").Should().BeTrue(
            "el «desborda» de la hoja anterior no vale para la siguiente: hasta que el navegador lo mida, desactivado");
    }

    [Fact]
    public async Task Cuando_la_hoja_desborda_los_botones_se_activan_y_desplazan_el_panel()
    {
        var modulo = ModuloDeLaVistaPrevia();
        var (cut, _) = Renderizar(new Escenario(), $"reportes?clienteId={ClienteA}");
        await Generar(cut);
        cut.WaitForAssertion(() => modulo.Invocations["observarDesbordamiento"].Should().ContainSingle());

        await cut.InvokeAsync(() => cut.Instance.CambiarDesbordamientoVistaPrevia(true));

        var alFinal = BotonDeDesplazamiento(cut, "Ir al final");
        var alPrincipio = BotonDeDesplazamiento(cut, "Ir al principio");
        alFinal.HasAttribute("disabled").Should().BeFalse();
        alPrincipio.HasAttribute("disabled").Should().BeFalse();

        await alFinal.ClickAsync(new MouseEventArgs());
        await alPrincipio.ClickAsync(new MouseEventArgs());

        modulo.Invocations["desplazar"].Select(i => i.Arguments[1]).Should().Equal(new object?[] { "final", "inicio" },
            "cada botón desplaza el panel a su extremo");
        modulo.Invocations["desplazar"].Should().OnlyContain(i => i.Arguments[0] is ElementReference);

        await cut.InvokeAsync(() => cut.Instance.CambiarDesbordamientoVistaPrevia(false));
        BotonDeDesplazamiento(cut, "Ir al final").HasAttribute("disabled").Should().BeTrue("si la hoja vuelve a caber, no hay a dónde desplazar");
    }

    [Fact]
    public async Task Un_boton_desactivado_no_desplaza_nada()
    {
        var modulo = ModuloDeLaVistaPrevia();
        var (cut, _) = Renderizar(new Escenario(), $"reportes?clienteId={ClienteA}");
        await Generar(cut);

        // bUnit no impide el clic sobre un botón disabled: la guarda de la página es la que sostiene la propiedad.
        await BotonDeDesplazamiento(cut, "Ir al final").ClickAsync(new MouseEventArgs());

        modulo.Invocations["desplazar"].Should().BeEmpty();
    }

    /// <summary>
    /// El módulo se simula en modo Loose y la página traga los JSException: sin esto, renombrar el
    /// fichero o un export dejaría los botones desactivados para siempre con todos los tests en verde.
    /// </summary>
    [Fact]
    public void El_modulo_js_existe_y_exporta_lo_que_la_pagina_invoca()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "CaeManager.slnx")))
            dir = Path.GetDirectoryName(dir);
        var js = File.ReadAllText(Path.Combine(dir!, "src", "CaeManager.Web", "wwwroot", "js", "vista-previa-informe.js"));

        foreach (var nombre in new[] { "observarDesbordamiento", "desconectar", "desplazar" })
            js.Should().MatchRegex($@"export\s+function\s+{nombre}\s*\(", $"la página invoca «{nombre}»");
        js.Should().Contain("'CambiarDesbordamientoVistaPrevia'", "es el [JSInvokable] de la página");
        typeof(ReportesPagina).GetMethod("CambiarDesbordamientoVistaPrevia")!
            .GetCustomAttributes(typeof(Microsoft.JSInterop.JSInvokableAttribute), false).Should().NotBeEmpty();
    }

    [Fact]
    public void Los_textos_de_los_botones_existen_tambien_en_catalan_y_no_son_el_castellano()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "CaeManager.slnx")))
            dir = Path.GetDirectoryName(dir);
        var recursos = Path.Combine(dir!, "src", "CaeManager.Web", "Features", "Reportes", "Recursos");
        var neutral = File.ReadAllText(Path.Combine(recursos, "TextosReportes.resx"));
        var catalan = File.ReadAllText(Path.Combine(recursos, "TextosReportes.ca-ES.resx"));

        foreach (var clave in new[] { "AriaIrAlPrincipio", "AriaIrAlFinal", "AriaZonaDesplazableVistaPrevia" })
        {
            neutral.Should().Contain($"name=\"{clave}\"");
            catalan.Should().Contain($"name=\"{clave}\"");
        }
        catalan.Should().Contain("<value>Anar al principi</value>").And.Contain("<value>Anar al final</value>");
    }
}
