using AngleSharp.Dom;
using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Contactos;
using CaeManager.Application.Contactos.Commands.GuardarContactoAgenda;
using CaeManager.Application.Reclamaciones;
using CaeManager.Application.Reclamaciones.Commands.EnviarReclamacion;
using CaeManager.Application.Reclamaciones.Commands.EnviarReclamacionEmpresa;
using CaeManager.Application.Reclamaciones.Commands.EnviarReclamacionEmpresaEmpleadora;
using CaeManager.Application.Reclamaciones.Queries.ObtenerLoteReclamacion;
using CaeManager.Application.Reclamaciones.Queries.ObtenerLoteReclamacionPorFiltro;
using CaeManager.Application.Reclamaciones.Queries.ObtenerReclamacionesEnviadas;
using CaeManager.Application.Reclamaciones.Commands.PrepararVistaPreviaReclamacion;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Infrastructure.Comunicaciones;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Documentos.Components;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace CaeManager.Web.Tests;

/// <summary>
/// <c>ReclamacionesTab</c> quedó fuera a propósito del incremento que llevó
/// <c>/documentos</c> a su mockup Gen 2 (ver <c>DocumentosGen2Tests</c>) y
/// arrastraba los mismos tres defectos de concurrencia que allí se cerraron:
/// sin generación de carga vigente, sin <see cref="CancellationTokenSource"/>
/// de ciclo de vida, y guardas de reentrada comprobadas al salir en vez de al
/// entrar. Esta clase prueba solo eso — el contrato de concurrencia de la
/// pestaña, no su fidelidad a ningún mockup.
///
/// <para>
/// <b>Lo que esto SÍ observa:</b> que la respuesta de una página del
/// historial ya abandonada no pisa a la vigente; que las consultas viajan con
/// el token del ciclo y que retirar la pestaña cancela la que sigue en vuelo;
/// que <c>Dispose</c> es idempotente; y que dos clics en "Reclamar de nuevo" o
/// en "Enviar reclamación" mandan un solo comando.
/// </para>
///
/// <para>
/// <b>Lo que NO observa:</b> la autorización real de los handlers, el
/// contenido exacto de los correos, ni el aspecto (CSS).
/// </para>
/// </summary>
public class ReclamacionesTabTests : BunitContext
{
    /// <summary>La pestaña monta ModalContactoAgenda (panel lateral con JS interop para el foco), aunque Visible empiece en false.</summary>
    public ReclamacionesTabTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        this.ConRolDeEscritura();
        Services.AddLocalization();
    }

    // ---------------------------------------------------------------- dobles

    /// <summary>
    /// Mediador que responde por tipo, apunta lo enviado <b>y el token con el
    /// que llegó</b>, y permite retener una respuesta para provocar una
    /// carrera de verdad en vez de simularla. Mismo patrón que
    /// <c>DocumentosGen2Tests.MediadorControlado</c>.
    /// </summary>
    private sealed class MediadorControlado : IMediator
    {
        public ListaSegura<object> Enviadas { get; } = [];
        public List<CancellationToken> Tokens { get; } = [];

        /// <summary>Lo que devuelve <see cref="ObtenerReclamacionesEnviadasQuery"/> — puede depender de la página/tamaño pedidos.</summary>
        public Func<ObtenerReclamacionesEnviadasQuery, ResultadoPaginado<ReclamacionEnviadaDto>> Historial { get; set; } =
            q => new ResultadoPaginado<ReclamacionEnviadaDto>([], 0, q.Pagina, q.TamanoPagina);

        /// <summary>Lo que devuelve <see cref="ObtenerLoteReclamacionPorFiltroQuery"/> (vista de componer/enviar), ya reagrupado por Empresa empleadora.</summary>
        public Func<ObtenerLoteReclamacionPorFiltroQuery, IReadOnlyList<LoteReclamacionAgrupadoDto>> Lotes { get; set; } = _ => [];

        /// <summary>Lo que devuelve la vista previa del reenvío; por defecto, un destinatario, asunto y texto reconocibles.</summary>
        public Func<PrepararVistaPreviaReclamacionCommand, Result<ReclamacionPreparada>> Previa { get; set; } =
            q => Result.Exito(new ReclamacionPreparada(
                q.TitularId, "Refrielectric SL", q.DocumentoIds, ["contacto@refrielectric.example"],
                [new DestinatarioAgendaDto(Guid.NewGuid(), "Contacto Refri", "contacto@refrielectric.example", ["RLC"]) { Idioma = IdiomaPreferido.Catalan }],
                "Asunto de la vista previa", "<p>Texto de la vista previa</p>")
            { Idioma = IdiomaPreferido.Catalan });

        public Func<EnviarReclamacionCommand, Result<EnvioReclamacionResultado>>? AlEnviar { get; set; }

        public Func<EnviarReclamacionEmpresaCommand, Result<EnvioReclamacionResultado>>? AlEnviarEmpresa { get; set; }

        /// <summary>Si devuelve una tarea, esa consulta se queda esperando a que el test la suelte.</summary>
        public Func<object, Task<object?>?>? Interceptar { get; set; }

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Enviadas.Add(request);
            Tokens.Add(cancellationToken);

            if (Interceptar?.Invoke(request) is { } retenida)
                return (TResponse)(await retenida)!;

            return (TResponse)Responder(request)!;
        }

        private object? Responder(object request) => request switch
        {
            ObtenerReclamacionesEnviadasQuery q => Historial(q),
            ObtenerLoteReclamacionPorFiltroQuery q => Lotes(q),
            PrepararVistaPreviaReclamacionCommand q => Previa(q),
            EnviarReclamacionCommand c => AlEnviar?.Invoke(c) ?? Result.Exito(new EnvioReclamacionResultado(c.DocumentoIds, [])),
            EnviarReclamacionEmpresaCommand c => AlEnviarEmpresa?.Invoke(c) ?? Result.Exito(new EnvioReclamacionResultado(c.DocumentoIds, [])),
            EnviarReclamacionEmpresaEmpleadoraCommand c => Result.Exito(new EnvioReclamacionResultado(c.DocumentoIds, [])),
            // La usa ModalContactoAgenda ("Añadir contacto"), que ReclamacionesTab monta siempre.
            GuardarContactoAgendaCommand => Result.Exito(Guid.NewGuid()),
            _ => throw new NotSupportedException($"Consulta no prevista en este test: {request.GetType().Name}.")
        };

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            Task.CompletedTask;

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) =>
            Task.FromResult<object?>(null);

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => Task.CompletedTask;
    }

    // ---------------------------------------------------------------- datos

    private static ReclamacionEnviadaDto ReclamacionEnviada(string razonSocial = "Refrielectric SL") => new(
        Guid.NewGuid(), Guid.NewGuid(), razonSocial, AmbitoAplicacion.Cliente, "contacto@refrielectric.example",
        DateTime.UtcNow.AddDays(-1), 1, null, null, [Guid.NewGuid()]);

    private static LoteReclamacionAgrupadoDto LoteConTodoPreseleccionado(string razonSocial = "Arcos SPA") => new(
        Guid.NewGuid(), razonSocial, AmbitoAplicacion.Trabajador, UltimaReclamacionFechaUtc: null,
        UltimaReclamacionConversacionId: null,
        Documentos:
        [
            new DocumentoReclamableDto(
                Guid.NewGuid(), Guid.NewGuid(), "Salas Moreno, Javier", Guid.NewGuid(), "Reconocimiento médico",
                new DateOnly(2026, 1, 15), EstadoDocumento.Vigente)
        ],
        Destinatarios: [new DestinatarioAgendaDto(Guid.NewGuid(), "Marta Ruiz", "marta@arcos.example", ["RLC/TC1"])]);

    private static MediadorControlado ConHistorial(params ReclamacionEnviadaDto[] items) =>
        new() { Historial = q => new ResultadoPaginado<ReclamacionEnviadaDto>(items, items.Length, q.Pagina, q.TamanoPagina) };

    // ---------------------------------------------------------------- arnés

    private (IRenderedComponent<ReclamacionesTab> Cut, MediadorControlado Mediador) Renderizar(MediadorControlado? mediador = null)
    {
        mediador ??= new MediadorControlado();

        Services.AddScoped<IMediator>(_ => mediador);
        Services.AddScoped<ToastService>();

        return (Render<ReclamacionesTab>(), mediador);
    }

    private static IElement BotonPorTexto(IRenderedComponent<ReclamacionesTab> cut, string texto) =>
        cut.FindAll("button").Single(b => b.TextContent.Trim() == texto);

    private static async Task<IRenderedComponent<ReclamacionesTab>> AbrirComponerAsync(IRenderedComponent<ReclamacionesTab> cut)
    {
        await BotonPorTexto(cut, "+ Nueva reclamación").ClickAsync(new MouseEventArgs());
        return cut;
    }

    // ------------------------------------------------- D-30: subvistas como pestañas

    /// <summary>
    /// «Enviadas» (subvista) y «+ Nueva reclamación» eran dos botones primarios o secundarios
    /// idénticos entre sí. Son subvistas, no acciones: van como pestañas, y ninguna es un botón
    /// de acción.
    /// </summary>
    [Fact]
    public async Task Las_subvistas_son_pestanas_y_no_botones_de_accion()
    {
        var (cut, _) = Renderizar();

        var pestanas = cut.FindAll("[role=tab]");
        pestanas.Select(t => t.TextContent.Trim()).Should().Equal("Enviadas", "+ Nueva reclamación");
        pestanas[0].GetAttribute("aria-selected").Should().Be("true");
        cut.FindAll("button.boton").Where(b => b.TextContent.Trim() is "Enviadas" or "+ Nueva reclamación")
            .Should().BeEmpty("una subvista no es un botón de acción");

        await pestanas[1].ClickAsync(new MouseEventArgs());

        cut.FindAll("[role=tab]")[1].GetAttribute("aria-selected").Should().Be("true");
    }

    [Fact]
    public void Un_rol_de_solo_lectura_solo_ve_la_subvista_Enviadas()
    {
        this.ConRolDeEscritura(CaeManager.Infrastructure.Identity.Roles.Consulta);
        var (cut, _) = Renderizar();

        cut.FindAll("[role=tab]").Select(t => t.TextContent.Trim()).Should().Equal("Enviadas");
    }

    // ------------------------------------------------- fallo de entrega del correo

    /// <summary>
    /// Un fallo de entrega por SMTP llega como <c>Result</c> fallido: el Gestor
    /// CAE lo ve en un aviso de error y nunca como «Reclamación enviada».
    /// Si la entrega fue parcial, la parte entregada ya está en el historial
    /// —<c>RegistroEnvioReclamacionService.CodigoEnvioParcial</c>—, y si falló el
    /// registro puede estarlo sin que se sepa —<c>CodigoRegistroFallido</c>—, así
    /// que el historial se recarga aunque el resultado sea un fallo.
    /// </summary>
    [Theory]
    [InlineData("Reclamacion.EnvioFallido", 1)]
    [InlineData(RegistroEnvioReclamacionService.CodigoEnvioParcial, 2)]
    [InlineData(RegistroEnvioReclamacionService.CodigoRegistroFallido, 2)]
    public async Task Un_fallo_de_entrega_del_correo_se_muestra_como_error_y_si_algo_salio_se_recarga_el_historial(
        string codigo, int cargasDeHistorialEsperadas)
    {
        var reclamacion = ReclamacionEnviada("Refrielectric SL");
        var mediador = ConHistorial(reclamacion);
        mediador.AlEnviar = _ => Result.Fallo<EnvioReclamacionResultado>(
            Error.Crear(codigo, "No pudimos enviarla a prl@refrielectric.example."));

        var (cut, _) = Renderizar(mediador);
        await BotonPorTexto(cut, "Reclamar de nuevo").ClickAsync(new MouseEventArgs());
        await BotonPorTexto(cut, "Enviar reclamación").ClickAsync(new MouseEventArgs());

        var toasts = Services.GetRequiredService<ToastService>().Mensajes;
        toasts.Should().ContainSingle().Which.Should().Match<ToastMensaje>(
            t => t.Tono == TonoToast.Error && t.Mensaje.Contains("prl@refrielectric.example"));
        mediador.Enviadas.OfType<ObtenerReclamacionesEnviadasQuery>().Should().HaveCount(cargasDeHistorialEsperadas);
    }

    /// <summary>
    /// La reclamación quedó guardada, pero se perdió la respuesta y no se pudo comprobar: con la lista anterior al envío en
    /// pantalla parecería que no consta y se mandaría otra vez. Se vuelve a pedir desde la primera página, que es donde sale la más
    /// reciente, se envíe desde el historial o desde «+ Nueva reclamación», y el aviso sigue a la vista aunque esa carga falle.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Si_no_se_sabe_si_quedo_registrada_el_historial_se_recarga_y_el_aviso_no_se_pierde(bool desdeComponer, bool fallaLaRecarga)
    {
        var enviada = false;
        var lote = LoteConTodoPreseleccionado("Arcos SPA");
        var mediador = new MediadorControlado
        {
            Lotes = _ => [lote],
            Historial = q => enviada && fallaLaRecarga
                ? throw new InvalidOperationException("fallo de prueba")
                : new ResultadoPaginado<ReclamacionEnviadaDto>(
                    [ReclamacionEnviada(enviada && q.Pagina == 1 ? "Recién registrada SL" : "Anterior SL")], 40, q.Pagina, q.TamanoPagina),
            AlEnviar = _ =>
            {
                enviada = true;
                return FalloDeRegistro();
            }
        };
        var (cut, _) = Renderizar(mediador);
        await cut.InvokeAsync(() => cut.FindComponent<PaginadorSimple>().Instance.PaginaActualChanged.InvokeAsync(2));
        mediador.Enviadas.OfType<ObtenerReclamacionesEnviadasQuery>().Last().Pagina.Should().Be(2, "control: se envía con otra página a la vista");

        if (desdeComponer)
        {
            await AbrirComponerAsync(cut);
            await BotonPorTexto(cut, $"Enviar reclamación ({lote.Documentos.Count})").ClickAsync(new MouseEventArgs());
            await BotonPorTexto(cut, "Confirmar y enviar").ClickAsync(new MouseEventArgs());
            mediador.Enviadas.OfType<ObtenerLoteReclamacionPorFiltroQuery>().Should().ContainSingle("recargarlos perdería la selección");
            await BotonPorTexto(cut, "Enviadas").ClickAsync(new MouseEventArgs());
        }
        else
        {
            await BotonPorTexto(cut, "Reclamar de nuevo").ClickAsync(new MouseEventArgs());
            await BotonPorTexto(cut, "Enviar reclamación").ClickAsync(new MouseEventArgs());
        }

        if (fallaLaRecarga)
            cut.Find(".estado-vacio h3").TextContent.Should().Be("No se ha podido cargar el historial.");
        else
            cut.Markup.Should().Contain("Recién registrada SL").And.NotContain("Anterior SL");
        Services.GetRequiredService<ToastService>().Mensajes.Should().ContainSingle().Which.Should().Match<ToastMensaje>(
            t => t.Tono == TonoToast.Error && t.Mensaje == "No hemos podido comprobar si quedó registrada.");
        mediador.Enviadas.OfType<EnviarReclamacionCommand>().Should().ContainSingle();
    }

    /// <summary>
    /// El aviso puede pedir que se repita, y solo se reconoce como la misma reclamación si lleva los mismos documentos y
    /// contactos. Recargar los lotes los marcaba todos otra vez: el reintento mandaba otro correo, también a quien se había desmarcado.
    /// </summary>
    [Fact]
    public async Task Tras_un_fallo_de_registro_repetir_la_reclamacion_nueva_manda_la_misma_seleccion()
    {
        var completo = LoteConTodoPreseleccionado("Arcos SPA");
        var lote = completo with
        {
            Documentos = [.. completo.Documentos, completo.Documentos[0] with { DocumentoId = Guid.NewGuid(), TipoDocumentoNombre = "Formación PRL" }],
            Destinatarios = [.. completo.Destinatarios!, new DestinatarioAgendaDto(Guid.NewGuid(), "Luis Prats", "luis@arcos.example", ["RLC/TC1"])]
        };
        var mediador = new MediadorControlado { Lotes = _ => [lote], AlEnviar = _ => FalloDeRegistro() };
        var (cut, _) = Renderizar(mediador);
        await AbrirComponerAsync(cut);
        await cut.Find("input[aria-label*='Formación PRL']").ChangeAsync(new ChangeEventArgs { Value = false });
        await cut.FindAll(".reclamacion-destinatarios label").Single(l => l.TextContent.Contains("luis@arcos.example"))
            .QuerySelector("input")!.ChangeAsync(new ChangeEventArgs { Value = false });

        for (var vez = 0; vez < 2; vez++)
        {
            await cut.FindAll("button").Single(b => b.TextContent.Trim().StartsWith("Enviar reclamación (", StringComparison.Ordinal))
                .ClickAsync(new MouseEventArgs());
            await BotonPorTexto(cut, "Confirmar y enviar").ClickAsync(new MouseEventArgs());
        }

        var enviados = mediador.Enviadas.OfType<EnviarReclamacionCommand>().ToList();
        enviados.Should().HaveCount(2);
        enviados[0].DocumentoIds.Should().Equal([lote.Documentos[0].DocumentoId], "control: el otro se desmarcó");
        enviados[0].ContactoIdsSeleccionados.Should().Equal([lote.Destinatarios![0].ContactoId], "control: el otro se desmarcó");
        enviados[1].DocumentoIds.Should().Equal(enviados[0].DocumentoIds);
        enviados[1].ContactoIdsSeleccionados.Should().Equal(enviados[0].ContactoIdsSeleccionados);
    }

    private static Result<EnvioReclamacionResultado> FalloDeRegistro() => Result.Fallo<EnvioReclamacionResultado>(Error.Crear(
        RegistroEnvioReclamacionService.CodigoRegistroFallido, "No hemos podido comprobar si quedó registrada."));

    // ------------------------------------------------- contrato 1: concurrencia (historial)

    /// <summary>
    /// El historial oculta su propio paginador mientras carga (pasa a la
    /// rejilla de esqueleto), así que la única forma real de que dos cargas
    /// del historial se superpongan es que una la dispare el paginador y la
    /// otra la dispare <c>ReclamarDeNuevoAsync</c> al terminar — dos disparadores
    /// distintos, no el mismo control pulsado dos veces.
    ///
    /// <para>
    /// Orden real: se pide la página 2 (queda retenida), luego se reenvía una
    /// reclamación de la página 1 (también retenida). El reenvío termina
    /// PRIMERO y dispara su propia recarga de la página 2 (más reciente); la
    /// carga de página 2 que pidió el paginador —más antigua— responde
    /// DESPUÉS. Antes de esto, <c>ReclamacionesTab</c> no tenía ninguna
    /// generación de carga: la que respondiera último ganaba, llegara o no en
    /// orden, y la respuesta vieja podía pisar a la que sí vale.
    /// </para>
    /// </summary>
    [Fact]
    public async Task El_historial_de_una_recarga_ya_superada_no_pisa_a_la_que_la_supero()
    {
        var reclamacion = ReclamacionEnviada("Refrielectric SL");
        var mediador = new MediadorControlado
        {
            // Historial de 25 (dos páginas de 20) para que "Siguiente" esté activo.
            Historial = q => new ResultadoPaginado<ReclamacionEnviadaDto>([reclamacion], 25, q.Pagina, q.TamanoPagina)
        };

        var (cut, _) = Renderizar(mediador);
        cut.Markup.Should().Contain("Refrielectric SL", "es el punto de partida de este caso: la carga inicial ya respondió");

        // Las dos recargas del historial (página 2, y la que dispara el
        // reenvío al terminar) se retienen EN EL ORDEN en que se piden, sin
        // que su contenido dependa de la Página/TamañoPágina —da igual quién
        // llegue tarde, lo que se comprueba es la generación, no el dato—.
        var colaHistorial = new Queue<TaskCompletionSource<object?>>();
        var tcsPagina2 = new TaskCompletionSource<object?>();
        var tcsPostReenvio = new TaskCompletionSource<object?>();
        colaHistorial.Enqueue(tcsPagina2);
        colaHistorial.Enqueue(tcsPostReenvio);

        var tcsEnvio = new TaskCompletionSource<object?>();
        mediador.Interceptar = p => p switch
        {
            EnviarReclamacionCommand => tcsEnvio.Task,
            ObtenerReclamacionesEnviadasQuery when colaHistorial.Count > 0 => colaHistorial.Dequeue().Task,
            _ => null
        };

        await BotonPorTexto(cut, "Reclamar de nuevo").ClickAsync(new MouseEventArgs());
        var reenvio = BotonPorTexto(cut, "Enviar reclamación").ClickAsync(new MouseEventArgs());
        var siguiente = cut.FindAll(".paginador button").Single(b => b.TextContent.Contains("Siguiente"))
            .ClickAsync(new MouseEventArgs());

        // El reenvío termina primero y dispara su propia recarga (más
        // reciente); se resuelve con datos distintos de los de "página 2".
        await cut.InvokeAsync(() => tcsEnvio.SetResult(Result.Exito(new EnvioReclamacionResultado(reclamacion.DocumentoIds, []))));
        await cut.InvokeAsync(() => tcsPostReenvio.SetResult(
            new ResultadoPaginado<ReclamacionEnviadaDto>([ReclamacionEnviada("Post-reenvío SL")], 99, 2, 20)));
        await reenvio;

        cut.Markup.Should().Contain("Post-reenvío SL", "es la recarga vigente: la disparó lo último que terminó");

        // La recarga de "página 2" que pidió el paginador —más antigua—
        // responde AHORA, tarde: no puede pisar a la que ya se pintó.
        await cut.InvokeAsync(() => tcsPagina2.SetResult(
            new ResultadoPaginado<ReclamacionEnviadaDto>([ReclamacionEnviada("Página 2 SL")], 2, 2, 20)));
        await siguiente;

        cut.Markup.Should().Contain("Post-reenvío SL", "sigue siendo la vigente tras la respuesta tardía");
        cut.Markup.Should().NotContain("Página 2 SL", "su respuesta llegó tarde y ya no es la pregunta vigente");
    }

    /// <summary>
    /// Mismo contrato que el anterior, pero en la vista de componer/enviar:
    /// la vista también oculta sus tarjetas mientras carga, así que los dos
    /// disparadores que pueden solaparse son, de nuevo, dos distintos —el
    /// que dispara <c>EnviarAsync</c> al terminar y el que dispara
    /// "Añadir contacto" (<c>ModalContactoAgenda.OnGuardado</c>) al guardar—,
    /// no el mismo botón pulsado dos veces.
    /// </summary>
    [Fact]
    public async Task Los_lotes_de_una_recarga_ya_superada_no_pisan_a_la_que_la_supero()
    {
        var lote = LoteConTodoPreseleccionado("Arcos SPA");
        var mediador = new MediadorControlado { Lotes = _ => [lote] };

        var (cut, _) = Renderizar(mediador);
        await AbrirComponerAsync(cut);
        cut.Markup.Should().Contain("Arcos SPA", "es el punto de partida de este caso: la carga inicial ya respondió");

        var colaLotes = new Queue<TaskCompletionSource<object?>>();
        var tcsRecargaModal = new TaskCompletionSource<object?>();
        var tcsRecargaEnvio = new TaskCompletionSource<object?>();
        colaLotes.Enqueue(tcsRecargaModal);
        colaLotes.Enqueue(tcsRecargaEnvio);

        var tcsEnvio = new TaskCompletionSource<object?>();
        mediador.Interceptar = p => p switch
        {
            EnviarReclamacionCommand => tcsEnvio.Task,
            ObtenerLoteReclamacionPorFiltroQuery when colaLotes.Count > 0 => colaLotes.Dequeue().Task,
            _ => null
        };

        // Primero se envía la reclamación del lote (queda retenida)...
        await BotonPorTexto(cut, $"Enviar reclamación ({lote.Documentos.Count})").ClickAsync(new MouseEventArgs());
        var envio = BotonPorTexto(cut, "Confirmar y enviar").ClickAsync(new MouseEventArgs());

        // ...y, con el envío todavía en vuelo, se da de alta un contacto —
        // ruta de código totalmente distinta que también recarga los lotes.
        // Su recarga (ObtenerLoteReclamacionPorFiltroQuery, dequeue #1) queda retenida
        // en tcsRecargaModal: no se puede esperar a que "Guardar" termine
        // todavía, o el test se bloquearía contra esa misma tarea.
        await BotonPorTexto(cut, "Añadir contacto").ClickAsync(new MouseEventArgs());
        var campoNombre = cut.FindComponents<CampoTexto>().Single(c => c.Instance.Etiqueta == "Nombre");
        var campoEmail = cut.FindComponents<CampoTexto>().Single(c => c.Instance.Etiqueta == "Email");
        await cut.InvokeAsync(() => campoNombre.Instance.ValorChanged.InvokeAsync("Marta Ruiz"));
        await cut.InvokeAsync(() => campoEmail.Instance.ValorChanged.InvokeAsync("marta@arcos.example"));
        var altaContacto = cut.FindAll(".drawer-pie button").Single(b => b.TextContent.Trim() == "Guardar y terminar")
            .ClickAsync(new MouseEventArgs());

        // El envío termina el ÚLTIMO y dispara la recarga más reciente
        // (dequeue #2, tcsRecargaEnvio).
        await cut.InvokeAsync(() => tcsEnvio.SetResult(Result.Exito(new EnvioReclamacionResultado(
            lote.Documentos.Select(d => d.DocumentoId).ToList(), []))));
        await cut.InvokeAsync(() => tcsRecargaEnvio.SetResult(new List<LoteReclamacionAgrupadoDto> { LoteConTodoPreseleccionado("Post-envío SPA") }));
        await envio;

        cut.Markup.Should().Contain("Post-envío SPA", "es la recarga vigente: la disparó lo último que terminó");

        // La recarga que disparó el alta de contacto —más antigua— responde
        // ahora, tarde: no puede pisar a la que ya se pintó.
        await cut.InvokeAsync(() => tcsRecargaModal.SetResult(new List<LoteReclamacionAgrupadoDto> { LoteConTodoPreseleccionado("Post-modal SPA") }));
        await altaContacto;

        cut.Markup.Should().Contain("Post-envío SPA", "sigue siendo la vigente tras la respuesta tardía");
        cut.Markup.Should().NotContain("Post-modal SPA", "su respuesta llegó tarde y ya no es la pregunta vigente");
    }

    // ------------------------------------------------- contrato 2: ciclo de vida

    /// <summary>
    /// Toda consulta de la pestaña viaja con un token cancelable, y retirar la
    /// pestaña corta la que siga en vuelo. Sin lo primero, lo segundo no sirve
    /// de nada: un <c>CancellationToken.None</c> no se entera de que la
    /// pestaña se fue.
    /// </summary>
    [Fact]
    public async Task Las_consultas_viajan_con_un_token_cancelable_y_retirar_la_pestana_corta_la_que_sigue_en_vuelo()
    {
        var mediador = ConHistorial(ReclamacionEnviada());
        var (cut, _) = Renderizar(mediador);

        mediador.Tokens.Should().NotBeEmpty("es el punto de partida de este caso");
        mediador.Tokens.Should().OnlyContain(t => t.CanBeCanceled,
            "una consulta con CancellationToken.None sigue trabajando para una pestaña que ya no existe");
        mediador.Tokens.Should().OnlyContain(t => !t.IsCancellationRequested);

        var enVuelo = new TaskCompletionSource<object?>();
        mediador.Interceptar = p => p is ObtenerReclamacionesEnviadasQuery ? enVuelo.Task : null;

        var recarga = cut.Find(".paginador-tamano-select").ChangeAsync(new ChangeEventArgs { Value = "50" });

        var tokenEnVuelo = mediador.Tokens[^1];
        tokenEnVuelo.IsCancellationRequested.Should().BeFalse("todavía no se ha retirado nada");

        cut.Instance.Dispose();

        tokenEnVuelo.IsCancellationRequested.Should().BeTrue(
            "retirar la pestaña corta la consulta que seguía trabajando para ella");

        mediador.Interceptar = null;
        enVuelo.SetResult(mediador.Historial(new ObtenerReclamacionesEnviadasQuery(1, 50)));
        await recarga;
    }

    /// <summary>
    /// Retirar la pestaña dos veces no puede reventar: <c>Dispose</c> es
    /// idempotente y no vuelve a tocar un <c>CancellationTokenSource</c> ya
    /// desechado.
    /// </summary>
    [Fact]
    public void Retirar_la_pestana_dos_veces_no_lanza()
    {
        var (cut, _) = Renderizar();

        var repetir = () => { cut.Instance.Dispose(); cut.Instance.Dispose(); };

        repetir.Should().NotThrow();
    }

    // ------------------------------------------------- contrato 3: reentrada

    /// <summary>
    /// Dos clics en "Reclamar de nuevo" mandan UN comando. El botón
    /// deshabilitado no basta: el segundo clic ya viajaba cuando se
    /// deshabilitó — la guarda tiene que comprobarse al entrar al método, no
    /// solo apagarse al salir.
    /// </summary>
    [Fact]
    public async Task Dos_clics_en_Reclamar_de_nuevo_mandan_un_solo_comando()
    {
        var reclamacion = ReclamacionEnviada();
        var mediador = ConHistorial(reclamacion);

        var retenido = new TaskCompletionSource<object?>();
        mediador.Interceptar = p => p is EnviarReclamacionCommand ? retenido.Task : null;

        var (cut, _) = Renderizar(mediador);

        // El botón cambia de delegado en cada render (la lambda del @foreach
        // cierra sobre "reclamacion"): capturarlo una sola vez y disparar dos
        // clics sobre esa misma referencia falla en bUnit con un event id ya
        // invalidado por el primer render, no con el defecto que se prueba.
        // Volver a buscarlo simula el clic real que sí llega tras ese primer
        // render — la guarda de entrada es la que tiene que pararlo.
        await BotonPorTexto(cut, "Reclamar de nuevo").ClickAsync(new MouseEventArgs());
        var primero = BotonPorTexto(cut, "Enviar reclamación").ClickAsync(new MouseEventArgs());
        var segundo = BotonPorTexto(cut, "Enviar reclamación").ClickAsync(new MouseEventArgs());

        await cut.InvokeAsync(() => retenido.SetResult(Result.Exito(new EnvioReclamacionResultado(reclamacion.DocumentoIds, []))));
        await primero;
        await segundo;

        mediador.Enviadas.OfType<EnviarReclamacionCommand>().Should().ContainSingle(
            "el segundo clic llegó con el primero todavía en vuelo");
    }

    // ------------------------------------------------- D-01 / D-02: revisión previa

    /// <summary>
    /// D-01: pulsar "Enviar reclamación" no manda nada; enseña destinatarios,
    /// asunto y texto, y solo "Confirmar y enviar" despacha el comando. "Volver"
    /// cierra sin enviar.
    /// </summary>
    [Fact]
    public async Task Enviar_reclamacion_pide_revision_y_solo_confirmar_despacha_el_comando()
    {
        var lote = LoteConTodoPreseleccionado("Arcos SPA");
        var mediador = new MediadorControlado { Lotes = _ => [lote] };
        var (cut, _) = Renderizar(mediador);
        await AbrirComponerAsync(cut);

        await BotonPorTexto(cut, $"Enviar reclamación ({lote.Documentos.Count})").ClickAsync(new MouseEventArgs());

        mediador.Enviadas.OfType<EnviarReclamacionCommand>().Should().BeEmpty("el primer clic solo abre la revisión");
        cut.Markup.Should().Contain("marta@arcos.example").And.Contain(EnviarReclamacionCommandHandler.ConstruirAsunto("Arcos SPA"))
            .And.Contain("Reconocimiento médico");

        await BotonPorTexto(cut, "Volver").ClickAsync(new MouseEventArgs());
        mediador.Enviadas.OfType<EnviarReclamacionCommand>().Should().BeEmpty("Volver no envía");
        cut.Markup.Should().NotContain("Revisar antes de enviar", "Volver cierra la revisión");

        await BotonPorTexto(cut, $"Enviar reclamación ({lote.Documentos.Count})").ClickAsync(new MouseEventArgs());
        await BotonPorTexto(cut, "Confirmar y enviar").ClickAsync(new MouseEventArgs());
        mediador.Enviadas.OfType<EnviarReclamacionCommand>().Should().ContainSingle();
    }

    /// <summary>La vista previa pinta el cuerpo con MarkupString: los datos del lote deben ir codificados.</summary>
    [Fact]
    public async Task La_revision_codifica_los_datos_del_lote_en_el_cuerpo()
    {
        var lote = LoteConTodoPreseleccionado("Arcos <script>alert(1)</script> SPA");
        var (cut, _) = Renderizar(new MediadorControlado { Lotes = _ => [lote] });
        await AbrirComponerAsync(cut);

        await BotonPorTexto(cut, $"Enviar reclamación ({lote.Documentos.Count})").ClickAsync(new MouseEventArgs());

        cut.FindAll(".reclamacion-revision-cuerpo script").Should().BeEmpty();
        cut.Find(".reclamacion-revision-cuerpo").TextContent.Should().Contain("<script>alert(1)</script>");
    }

    /// <summary>D-01: "Reclamar de nuevo" también pide confirmación antes de mandar el correo.</summary>
    [Fact]
    public async Task Reclamar_de_nuevo_no_envia_hasta_confirmar()
    {
        var mediador = ConHistorial(ReclamacionEnviada());
        var (cut, _) = Renderizar(mediador);

        await BotonPorTexto(cut, "Reclamar de nuevo").ClickAsync(new MouseEventArgs());
        mediador.Enviadas.OfType<EnviarReclamacionCommand>().Should().BeEmpty();

        // La revisión enseña lo que resolvió la vista previa: destinatario, asunto y texto.
        var consulta = mediador.Enviadas.OfType<PrepararVistaPreviaReclamacionCommand>().Should().ContainSingle().Subject;
        consulta.DocumentoIds.Should().NotBeEmpty();
        cut.Markup.Should().Contain("contacto@refrielectric.example").And.Contain("Asunto de la vista previa")
            .And.Contain("Texto de la vista previa");

        await BotonPorTexto(cut, "Enviar reclamación").ClickAsync(new MouseEventArgs());
        var envio = mediador.Enviadas.OfType<EnviarReclamacionCommand>().Should().ContainSingle().Subject;
        envio.ContactoIdsSeleccionados.Should().NotBeNullOrEmpty("se envía a quien enseñó la revisión, no a lo que la agenda resuelva después");
        envio.CorreosConfirmados.Should().Equal("contacto@refrielectric.example");
        envio.IdiomaConfirmado.Should().Be(IdiomaPreferido.Catalan);
    }

    /// <summary>
    /// «Pedir» un documento que falta (2026-10-04): «Reclamar de nuevo» una reclamación que pidió lo que faltaba reenvía los mismos
    /// pendientes en la vista previa Y en el envío (el envío los revalida), aunque no quede ningún documento con vencimiento.
    /// </summary>
    [Fact]
    public async Task Reclamar_de_nuevo_reenvia_lo_que_faltaba_en_la_vista_previa_y_en_el_envio()
    {
        var pendientes = new[]
        {
            PendienteSinFecha.Ausente(Guid.NewGuid(), Guid.NewGuid()),
            PendienteSinFecha.SinConfirmar(Guid.NewGuid()),
        };
        var fila = ReclamacionEnviada() with { DocumentoIds = [], Pendientes = pendientes, TotalDocumentos = 2 };
        var mediador = ConHistorial(fila);
        var (cut, _) = Renderizar(mediador);

        await BotonPorTexto(cut, "Reclamar de nuevo").ClickAsync(new MouseEventArgs());
        await BotonPorTexto(cut, "Enviar reclamación").ClickAsync(new MouseEventArgs());

        var consulta = mediador.Enviadas.OfType<PrepararVistaPreviaReclamacionCommand>().Should().ContainSingle().Subject;
        consulta.DocumentoIds.Should().BeEmpty();
        consulta.Pendientes.Should().Equal(pendientes);
        var envio = mediador.Enviadas.OfType<EnviarReclamacionCommand>().Should().ContainSingle().Subject;
        envio.DocumentoIds.Should().BeEmpty();
        envio.Pendientes.Should().Equal(pendientes);
    }

    [Fact]
    public async Task Reclamar_de_nuevo_de_titular_Empresa_reenvia_tambien_sus_pendientes()
    {
        var pendientes = new[] { PendienteSinFecha.Ausente(null, Guid.NewGuid()) };
        var fila = ReclamacionEnviada("Contraparte SL") with { AmbitoTitular = AmbitoAplicacion.Empresa, DocumentoIds = [], Pendientes = pendientes };
        var mediador = ConHistorial(fila);
        var (cut, _) = Renderizar(mediador);

        await BotonPorTexto(cut, "Reclamar de nuevo").ClickAsync(new MouseEventArgs());
        await BotonPorTexto(cut, "Enviar reclamación").ClickAsync(new MouseEventArgs());

        mediador.Enviadas.OfType<PrepararVistaPreviaReclamacionCommand>().Should().ContainSingle().Which.Pendientes.Should().Equal(pendientes);
        mediador.Enviadas.OfType<EnviarReclamacionEmpresaCommand>().Should().ContainSingle().Which.Pendientes.Should().Equal(pendientes);
    }

    /// <summary>«Volver» en la revisión del reenvío cierra sin enviar.</summary>
    [Fact]
    public async Task Volver_en_la_revision_del_reenvio_cierra_sin_enviar()
    {
        var mediador = ConHistorial(ReclamacionEnviada());
        var (cut, _) = Renderizar(mediador);

        await BotonPorTexto(cut, "Reclamar de nuevo").ClickAsync(new MouseEventArgs());
        await BotonPorTexto(cut, "Cancelar").ClickAsync(new MouseEventArgs());

        cut.Markup.Should().NotContain("Enviar reclamación");
        mediador.Enviadas.OfType<EnviarReclamacionCommand>().Should().BeEmpty();
    }

    /// <summary>Una reclamación de titular Empresa pide la vista previa de Empresa y se envía por el comando de Empresa, con los contactos mostrados.</summary>
    [Fact]
    public async Task Reclamar_de_nuevo_de_titular_Empresa_usa_el_ambito_Empresa_en_la_vista_previa_y_en_el_envio()
    {
        var fila = ReclamacionEnviada("Contraparte SL") with { AmbitoTitular = AmbitoAplicacion.Empresa };
        var mediador = ConHistorial(fila);
        var (cut, _) = Renderizar(mediador);

        await BotonPorTexto(cut, "Reclamar de nuevo").ClickAsync(new MouseEventArgs());
        await BotonPorTexto(cut, "Enviar reclamación").ClickAsync(new MouseEventArgs());

        var consulta = mediador.Enviadas.OfType<PrepararVistaPreviaReclamacionCommand>().Should().ContainSingle().Subject;
        consulta.Ambito.Should().Be(AmbitoAplicacion.Empresa);
        consulta.TitularId.Should().Be(fila.TitularId);
        var envio = mediador.Enviadas.OfType<EnviarReclamacionEmpresaCommand>().Should().ContainSingle().Subject;
        envio.ContactoIdsSeleccionados.Should().NotBeNullOrEmpty();
        mediador.Enviadas.OfType<EnviarReclamacionCommand>().Should().BeEmpty();
    }

    /// <summary>
    /// Hallazgo ALTA de la revisión de la PR #1454: una reclamación que pidió a una Empresa los documentos de sus Trabajadores
    /// no se reenvía por el comando de documentos de Empresa (que exige ámbito Empresa y fallaba), sino por el de Empresa
    /// empleadora, con la Delegación derivada, tanto en la vista previa como en el envío.
    /// </summary>
    [Fact]
    public async Task Reclamar_de_nuevo_lo_pedido_a_la_Empresa_empleadora_usa_su_comando_con_la_Delegacion()
    {
        var delegacionEmpresaId = Guid.NewGuid();
        var fila = ReclamacionEnviada("Contraparte SL") with
        {
            AmbitoTitular = AmbitoAplicacion.Empresa,
            EmpresaEmpleadora = new DestinoDeReclamacionEnviadaDto(delegacionEmpresaId, true),
        };
        var mediador = ConHistorial(fila);
        var (cut, _) = Renderizar(mediador);

        await BotonPorTexto(cut, "Reclamar de nuevo").ClickAsync(new MouseEventArgs());
        await BotonPorTexto(cut, "Enviar reclamación").ClickAsync(new MouseEventArgs());

        mediador.Enviadas.OfType<PrepararVistaPreviaReclamacionCommand>().Should().ContainSingle()
            .Which.EmpresaEmpleadora.Should().Be(fila.EmpresaEmpleadora);
        var envio = mediador.Enviadas.OfType<EnviarReclamacionEmpresaEmpleadoraCommand>().Should().ContainSingle().Subject;
        envio.EmpresaId.Should().Be(fila.TitularId);
        envio.DelegacionEmpresaId.Should().Be(delegacionEmpresaId);
        envio.DocumentoIds.Should().Equal(fila.DocumentoIds);
        envio.ContactoIdsSeleccionados.Should().NotBeNullOrEmpty("se envía a quien enseñó la revisión");
        mediador.Enviadas.OfType<EnviarReclamacionEmpresaCommand>().Should().BeEmpty();
        mediador.Enviadas.OfType<EnviarReclamacionCommand>().Should().BeEmpty();
    }

    [Fact]
    public void Una_reclamacion_cuyo_destino_ya_no_se_puede_determinar_no_ofrece_Reclamar_de_nuevo()
    {
        var indeterminada = ReclamacionEnviada("Indeterminada SL") with
        {
            AmbitoTitular = AmbitoAplicacion.Empresa,
            EmpresaEmpleadora = new DestinoDeReclamacionEnviadaDto(null, false),
        };
        var (cut, _) = Renderizar(ConHistorial(indeterminada, ReclamacionEnviada("Control SL")));

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Indeterminada SL").And.Contain("Control SL"));
        cut.FindAll("button").Count(b => b.TextContent.Trim() == "Reclamar de nuevo")
            .Should().Be(1, "solo la fila de control se puede reenviar");
    }

    /// <summary>Si la vista previa falla (el envío fallaría igual), se avisa y no se abre ninguna revisión ni se envía.</summary>
    [Fact]
    public async Task Reclamar_de_nuevo_con_vista_previa_fallida_avisa_y_no_abre_la_revision()
    {
        var mediador = ConHistorial(ReclamacionEnviada());
        mediador.Previa = _ => Result.Fallo<ReclamacionPreparada>(Error.Crear("Reclamacion.SinDestinatario", "No hay ningún contacto."));
        var (cut, _) = Renderizar(mediador);

        await BotonPorTexto(cut, "Reclamar de nuevo").ClickAsync(new MouseEventArgs());

        cut.Markup.Should().NotContain("Enviar reclamación");
        mediador.Enviadas.OfType<EnviarReclamacionCommand>().Should().BeEmpty();
        Services.GetRequiredService<ToastService>().Mensajes.Should().ContainSingle(t => t.Tono == TonoToast.Error);
    }

    /// <summary>D-02: sin contacto en la agenda el botón deshabilitado explica el motivo.</summary>
    [Fact]
    public async Task El_boton_deshabilitado_por_falta_de_contacto_lleva_title_con_el_motivo()
    {
        var sinContacto = LoteConTodoPreseleccionado() with { Destinatarios = [] };
        var (cut, _) = Renderizar(new MediadorControlado { Lotes = _ => [sinContacto] });
        await AbrirComponerAsync(cut);

        var boton = cut.FindAll("button").Single(b => b.TextContent.Trim().StartsWith("Enviar reclamación"));
        boton.HasAttribute("disabled").Should().BeTrue();
        boton.GetAttribute("title").Should().Contain("contacto");
    }

    /// <summary>
    /// Mismo contrato en la vista de componer/enviar: dos clics en "Enviar
    /// reclamación" mandan UN comando, no dos.
    /// </summary>
    [Fact]
    public async Task Dos_clics_en_Enviar_reclamacion_mandan_un_solo_comando()
    {
        var lote = LoteConTodoPreseleccionado();
        var mediador = new MediadorControlado { Lotes = _ => [lote] };

        var retenido = new TaskCompletionSource<object?>();
        mediador.Interceptar = p => p is EnviarReclamacionCommand ? retenido.Task : null;

        var (cut, _) = Renderizar(mediador);
        await AbrirComponerAsync(cut);

        // Mismo motivo que en el caso de "Reclamar de nuevo": el delegado del
        // botón cambia en cada render porque su lambda cierra sobre "lote".
        await BotonPorTexto(cut, $"Enviar reclamación ({lote.Documentos.Count})").ClickAsync(new MouseEventArgs());
        var primero = BotonPorTexto(cut, "Confirmar y enviar").ClickAsync(new MouseEventArgs());
        var segundo = BotonPorTexto(cut, "Confirmar y enviar").ClickAsync(new MouseEventArgs());

        cut.Markup.Should().Contain("Revisar antes de enviar", "el segundo clic no cierra la revisión con el envío en vuelo");

        await cut.InvokeAsync(() => retenido.SetResult(Result.Exito(new EnvioReclamacionResultado(
            lote.Documentos.Select(d => d.DocumentoId).ToList(), []))));
        await primero;
        await segundo;

        mediador.Enviadas.OfType<EnviarReclamacionCommand>().Should().ContainSingle(
            "el segundo clic llegó con el primero todavía en vuelo");
    }

    // ------------------------------------------------- C4: enlaces a Comunicaciones

    /// <summary>
    /// Defecto C4 del piloto Outbound (2026-10-08). Con el módulo apagado (<c>Comunicaciones:Activo</c>) la página
    /// <c>/comunicaciones</c> responde «no encontrado» y el menú no la ofrece; estos dos enlaces la seguían ofreciendo.
    /// Mismo criterio que la entrada del menú: el valor de <see cref="ComunicacionesOptions.Activo"/>.
    /// </summary>
    private void ConComunicaciones(bool activo) =>
        Services.AddSingleton<IOptions<ComunicacionesOptions>>(Options.Create(new ComunicacionesOptions { Activo = activo }));

    [Fact]
    public void El_historial_en_catalan_identifica_las_acciones_por_destinatario_y_fecha()
    {
        using var cultura = new CulturaTemporal("ca-ES");
        ConComunicaciones(true);
        var enviada = ReclamacionEnviada() with
        {
            ConversacionId = Guid.NewGuid(),
            FechaEnvioUtc = new DateTime(2026, 12, 24, 9, 30, 0, DateTimeKind.Utc)
        };
        var (cut, _) = Renderizar(ConHistorial(enviada));

        var tabla = cut.Find(".reclamaciones-enviadas");
        tabla.GetAttribute("aria-label").Should().Be("Reclamacions enviades");
        tabla.QuerySelectorAll("[role=columnheader]").Select(e => e.TextContent).Should()
            .Equal("Destinatari", "Enviada", "Documents", "Estat", "Acció");
        tabla.QuerySelectorAll("button").Select(e => e.GetAttribute("aria-label")).Should().Equal(
            "Reclama de nou · contacto@refrielectric.example · 24/12/2026 10:30",
            "Mostra el fil · contacto@refrielectric.example · 24/12/2026 10:30");
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public void Ver_hilo_solo_se_ofrece_con_el_modulo_de_Comunicaciones_activo(bool activo, int esperados)
    {
        ConComunicaciones(activo);
        var (cut, _) = Renderizar(ConHistorial(ReclamacionEnviada() with { ConversacionId = Guid.NewGuid() }));

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Refrielectric SL", "control: la reclamación con hilo está pintada"));
        cut.FindAll("button").Count(b => b.TextContent.Trim() == "Ver hilo").Should().Be(esperados);
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task Ver_en_Comunicaciones_solo_se_ofrece_con_el_modulo_activo(bool activo, int esperados)
    {
        ConComunicaciones(activo);
        var lote = LoteConTodoPreseleccionado() with
        {
            UltimaReclamacionFechaUtc = DateTime.UtcNow.AddDays(-3),
            UltimaReclamacionConversacionId = Guid.NewGuid(),
        };
        var (cut, _) = Renderizar(new MediadorControlado { Lotes = _ => [lote] });
        await AbrirComponerAsync(cut);

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Última reclamación:", "control: el lote con reclamación previa está pintado"));
        cut.FindAll("a").Count(a => a.TextContent.Trim() == "Ver en Comunicaciones").Should().Be(esperados);
    }

    // ------------------------------------------------- Empresa empleadora (decisión del 2026-10-18)

    private static LoteReclamacionAgrupadoDto LoteDeEmpresaEmpleadora(
        Guid empresaId, Guid? delegacionId, string? delegacion, string trabajador, bool conContacto = true) => new(
        empresaId, "Contratista SL", AmbitoAplicacion.Trabajador, null,
        [new DocumentoReclamableDto(Guid.NewGuid(), Guid.NewGuid(), trabajador, Guid.NewGuid(), "Ficha de riesgos", new DateOnly(2026, 1, 15), EstadoDocumento.Vigente)],
        UltimaReclamacionConversacionId: Guid.NewGuid(),
        Destinatarios: conContacto ? [new DestinatarioAgendaDto(delegacionId ?? Guid.NewGuid(), "Marta Sevilla", "sevilla@contratista.example", ["Contacto de reclamación"])] : [],
        EmpresaEmpleadora: new DestinoEmpresaEmpleadoraDto(delegacionId, delegacion));

    [Fact]
    public async Task La_pestana_pide_los_lotes_de_Trabajador_reagrupados_por_Empresa_empleadora()
    {
        var (cut, mediador) = Renderizar();

        await AbrirComponerAsync(cut);

        var consulta = mediador.Enviadas.OfType<ObtenerLoteReclamacionPorFiltroQuery>().Should().ContainSingle().Subject;
        consulta.PorEmpresaEmpleadora.Should().BeTrue("lo de un Trabajador de Empresa se reclama a la Empresa y no al Cliente");
        consulta.Filtro.Should().Be(new FiltroLoteDocumental(AmbitoAplicacion.Trabajador, [], null));
    }

    [Fact]
    public async Task Enviar_un_lote_de_Delegacion_despacha_el_comando_de_la_Empresa_empleadora_y_nunca_el_del_Cliente()
    {
        var empresa = Guid.NewGuid();
        var delegacion = Guid.NewGuid();
        var lote = LoteDeEmpresaEmpleadora(empresa, delegacion, "Sevilla", "Ana Pérez");
        var mediador = new MediadorControlado { Lotes = _ => [lote] };
        var (cut, _) = Renderizar(mediador);
        await AbrirComponerAsync(cut);

        cut.Markup.Should().Contain("Se reclama a la Delegación Sevilla, a su contacto de reclamación.");
        await BotonPorTexto(cut, "Enviar reclamación (1)").ClickAsync(new MouseEventArgs());
        await BotonPorTexto(cut, "Confirmar y enviar").ClickAsync(new MouseEventArgs());

        var envio = mediador.Enviadas.OfType<EnviarReclamacionEmpresaEmpleadoraCommand>().Should().ContainSingle().Subject;
        envio.EmpresaId.Should().Be(empresa);
        envio.DelegacionEmpresaId.Should().Be(delegacion);
        envio.DocumentoIds.Should().Equal(lote.Documentos.Select(d => d.DocumentoId));
        envio.ContactoIdsSeleccionados.Should().Equal(delegacion);
        mediador.Enviadas.OfType<EnviarReclamacionCommand>().Should().BeEmpty();
    }

    [Fact]
    public async Task Los_lotes_de_la_Delegacion_y_de_la_agenda_de_la_misma_Empresa_son_tarjetas_independientes()
    {
        var empresa = Guid.NewGuid();
        var deSevilla = LoteDeEmpresaEmpleadora(empresa, Guid.NewGuid(), "Sevilla", "Ana Pérez");
        var deLaAgenda = LoteDeEmpresaEmpleadora(empresa, null, null, "Carlos Pérez");
        var (cut, mediador) = Renderizar(new MediadorControlado { Lotes = _ => [deSevilla, deLaAgenda] });
        await AbrirComponerAsync(cut);

        cut.FindAll(".tarjeta-reclamacion").Should().HaveCount(2);
        cut.Markup.Should().Contain("Se reclama a la Delegación Sevilla").And.Contain("Se reclama a la Empresa que emplea a estos Trabajadores");

        var primeraTarjeta = cut.FindAll(".tarjeta-reclamacion")[0];
        primeraTarjeta.QuerySelector("tbody input[type=checkbox]")!.Change(false);
        cut.FindAll("button").Select(b => b.TextContent.Trim()).Where(t => t.StartsWith("Enviar reclamación"))
            .Should().Equal("Enviar reclamación (0)", "Enviar reclamación (1)");

        await BotonPorTexto(cut, "Enviar reclamación (1)").ClickAsync(new MouseEventArgs());
        await BotonPorTexto(cut, "Confirmar y enviar").ClickAsync(new MouseEventArgs());
        mediador.Enviadas.OfType<EnviarReclamacionEmpresaEmpleadoraCommand>().Should().ContainSingle()
            .Which.DelegacionEmpresaId.Should().BeNull("el lote que se envió es el de la agenda de la Empresa");
    }

    [Fact]
    public async Task Un_lote_de_Delegacion_sin_contacto_visible_lo_dice_y_no_ofrece_anadir_contacto_a_la_agenda()
    {
        var lote = LoteDeEmpresaEmpleadora(Guid.NewGuid(), Guid.NewGuid(), "Sevilla", "Ana Pérez", conContacto: false);
        var (cut, _) = Renderizar(new MediadorControlado { Lotes = _ => [lote] });
        await AbrirComponerAsync(cut);

        cut.Markup.Should().Contain("No puedes ver el contacto de reclamación de esta Delegación");
        cut.FindAll("button").Where(b => b.TextContent.Contains("Añadir contacto")).Should().BeEmpty();
    }

    [Fact]
    public async Task Un_lote_a_la_agenda_de_la_Empresa_sin_contactos_sigue_permitiendo_anadir_contacto_y_no_enlaza_a_Comunicaciones_por_Cliente()
    {
        ConComunicaciones(true);
        var lote = LoteDeEmpresaEmpleadora(Guid.NewGuid(), null, null, "Carlos Pérez", conContacto: false);
        var (cut, _) = Renderizar(new MediadorControlado { Lotes = _ => [lote] });
        await AbrirComponerAsync(cut);

        cut.FindAll("button").Count(b => b.TextContent.Contains("Añadir contacto")).Should().Be(1);
        cut.FindAll("a").Should().NotContain(a => a.TextContent.Trim() == "Ver en Comunicaciones",
            "el filtro de Comunicaciones es por Cliente y el titular de este lote es una Empresa");
    }

    // ------------------------------------------------- Flujos 04 (maqueta 20-10): estados y textos del historial

    [Fact]
    public void El_historial_se_presenta_con_su_titulo_y_su_linea_explicativa()
    {
        var (cut, _) = Renderizar(ConHistorial(ReclamacionEnviada()));

        cut.Find(".reclamaciones-historial-cabecera h3").TextContent.Should().Be("Historial de reclamaciones");
        cut.Find(".reclamaciones-historial-cabecera p").TextContent.Should().Be("Lo que se ha pedido y si ha contestado.");
    }

    [Fact]
    public void Sin_reclamaciones_el_historial_dice_Nunca_reclamado()
    {
        var (cut, _) = Renderizar();

        cut.Find(".estado-vacio h3").TextContent.Should().Be("Nunca reclamado");
        cut.Markup.Should().Contain("Todavía no se ha pedido nada desde TALVEG.");
        cut.Markup.Should().NotContain("Todavía no se ha enviado ninguna reclamación");
    }

    [Fact]
    public void Un_fallo_al_cargar_el_historial_lo_dice_y_ofrece_Reintentar()
    {
        var mediador = new MediadorControlado { Historial = _ => throw new InvalidOperationException("fallo de prueba") };
        var (cut, _) = Renderizar(mediador);

        cut.Find(".estado-vacio h3").TextContent.Should().Be("No se ha podido cargar el historial.");
        BotonPorTexto(cut, "Reintentar").Should().NotBeNull();
    }

    [Fact]
    public void Un_rol_de_solo_lectura_sin_reclamaciones_no_ve_la_pestana_que_no_tiene()
    {
        this.ConRolDeEscritura(CaeManager.Infrastructure.Identity.Roles.Consulta);
        var (cut, _) = Renderizar();

        cut.Find(".estado-vacio h3").TextContent.Should().Be("Nunca reclamado");
        cut.Markup.Should().NotContain("+ Nueva reclamación", "esa pestaña no existe para el rol de Consulta");
    }

    [Theory]
    [InlineData(true, "Revisa destinatario y texto. Al enviar queda en el historial y en Comunicaciones.")]
    [InlineData(false, "Revisa destinatario y texto. Al enviar queda en el historial.")]
    public async Task La_revision_del_reenvio_avisa_de_que_no_se_puede_deshacer_y_usa_Cancelar_y_Enviar_reclamacion(
        bool comunicacionesActivo, string textoEsperado)
    {
        ConComunicaciones(comunicacionesActivo);
        var (cut, _) = Renderizar(ConHistorial(ReclamacionEnviada()));

        await BotonPorTexto(cut, "Reclamar de nuevo").ClickAsync(new MouseEventArgs());

        var aviso = cut.Find(".aviso-irreversible");
        aviso.GetAttribute("role").Should().Be("note");
        aviso.TextContent.Should().Contain("Un correo enviado no se puede deshacer").And.Contain(textoEsperado);
        if (!comunicacionesActivo)
            aviso.TextContent.Should().NotContain("Comunicaciones", "sin el módulo no hay hilo donde quede");
        BotonPorTexto(cut, "Cancelar").Should().NotBeNull();
        BotonPorTexto(cut, "Enviar reclamación").Should().NotBeNull();
        cut.Markup.Should().NotContain("Confirmar y enviar");
    }

    [Fact]
    public void El_aviso_del_reenvio_no_aparece_hasta_abrir_la_revision()
    {
        var (cut, _) = Renderizar(ConHistorial(ReclamacionEnviada()));

        cut.FindAll(".aviso-irreversible").Should().BeEmpty();
    }

    [Fact]
    public async Task Tras_reclamar_de_nuevo_el_aviso_dice_a_quien_llego_y_no_ofrece_Deshacer()
    {
        var (cut, _) = Renderizar(ConHistorial(ReclamacionEnviada()));
        var avisos = Services.GetRequiredService<ToastService>();

        await BotonPorTexto(cut, "Reclamar de nuevo").ClickAsync(new MouseEventArgs());
        await BotonPorTexto(cut, "Enviar reclamación").ClickAsync(new MouseEventArgs());

        var toast = avisos.Mensajes.Should().ContainSingle().Subject;
        toast.Mensaje.Should().Be("Reclamación enviada a Contacto Refri.");
        toast.Tono.Should().Be(TonoToast.Exito);
        toast.TextoAccion.Should().BeNull("el correo ya ha salido: no hay «Deshacer»");
    }
}
