using CaeManager.Web.Tests.Email;
using AngleSharp.Dom;
using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Retencion;
using CaeManager.Application.Retencion.Commands;
using CaeManager.Application.Retencion.Queries;
using CaeManager.Domain.Common;
using CaeManager.Domain.Retencion;
using CaeManager.Web.Components.DesignSystem;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RetencionPage = CaeManager.Web.Features.Retencion.Pages.Retencion;

namespace CaeManager.Web.Tests;

/// <summary>
/// Pantalla de Retención (/retencion) tras alinearla con el mockup Gen 2.
///
/// <para>
/// <b>Lo que esto SÍ observa:</b> qué peticiones llegan al mediador —y cuántas
/// veces— según la política de retención y lo que se pulse, y qué cuenta la
/// pantalla. Las propiedades destructivas («nada se destruye sin confirmar»,
/// «el diagnóstico no propone nada») se comprueban en el mediador, no en el
/// marcado.
/// </para>
///
/// <para>
/// <b>Lo que NO observa:</b> la autorización real de los comandos (handlers y
/// <c>AutorizacionEscrituraBehavior</c>, en Application), la política de
/// verdad (aquí es un <see cref="IOptions{TOptions}"/> fijado a mano), el
/// aspecto visual, ni el doble clic sobre la confirmación: esa guarda vive en
/// <see cref="DialogoConfirmacion"/> y la prueba <c>DialogoConfirmacionTests</c>.
/// </para>
/// </summary>
public class RetencionTests : BunitContext
{
    /// <summary><see cref="Modal"/> importa módulos JS; queda fuera de lo observado.</summary>
    public RetencionTests() => JSInterop.Mode = JSRuntimeMode.Loose;

    private static readonly Guid SolicitudId = Guid.Parse("99999999-9999-9999-9999-999999999999");

    private sealed class MediatorRegistrador(Func<object, object> responder) : IMediator
    {
        public List<object> Enviados { get; } = [];

        /// <summary>Si está puesta, las respuestas esperan a que termine: deja una orden en vuelo.</summary>
        public Task? Retener { get; set; }

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Enviados.Add(request);
            if (Retener is { } retener) await retener;
            return (TResponse)responder(request);
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest
        {
            Enviados.Add(request!);
            return Task.CompletedTask;
        }

        public Task<object?> Send(object request, CancellationToken cancellationToken = default)
        {
            Enviados.Add(request);
            return Task.FromResult<object?>(null);
        }

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => Task.CompletedTask;
    }

    private readonly RegistroQueCapturaTodo<RetencionPage> _logger = new();

    private static SolicitudPurgaDto PendienteDeRevision() =>
        new(SolicitudId, TipoDatoPurgable.Documentos, EstadoSolicitudPurga.PendienteDeRevision, 42, new DateOnly(2020, 3, 31),
            DateTime.UtcNow.AddDays(-2), null, null, null, null, null, null, null);

    private static SolicitudPurgaDto ListaParaEjecutar(TipoDatoPurgable tipo = TipoDatoPurgable.Documentos) =>
        new(SolicitudId, tipo, EstadoSolicitudPurga.Programada, 42, new DateOnly(2020, 3, 31),
            DateTime.UtcNow.AddDays(-40), DateTime.UtcNow.AddDays(-35),
            DiaDeNegocio.Hoy(), null, null, null, null, null);

    /// <summary>
    /// Sin ResultadoEjecucion a propósito: representa una solicitud ejecutada
    /// antes de que ese eje existiera (SolicitudPurga.RegistrarResultadoEjecucion).
    /// </summary>
    private static SolicitudPurgaDto Ejecutada() =>
        new(Guid.NewGuid(), TipoDatoPurgable.Documentos, EstadoSolicitudPurga.Ejecutada, 311, new DateOnly(2018, 12, 31),
            DateTime.UtcNow.AddDays(-90), DateTime.UtcNow.AddDays(-80),
            DiaDeNegocio.Hoy().AddDays(-70), DateTime.UtcNow.AddDays(-70), null, null, null, null);

    private (IRenderedComponent<RetencionPage> Cut, MediatorRegistrador Mediator) Renderizar(
        bool politicaActiva,
        IReadOnlyList<SolicitudPurgaDto>? solicitudes = null,
        int? aniosTrabajadores = 5,
        ResultadoDiagnosticoPurgaDto? diagnostico = null,
        Func<EjecutarPurgaCommand, object>? alEjecutar = null,
        Func<ProgramarPurgaCommand, object>? alProgramar = null)
    {
        var mediator = new MediatorRegistrador(peticion => peticion switch
        {
            ObtenerSolicitudesPurgaQuery => (object)new ResumenRetencionDto(solicitudes ?? [], null),
            BuscarDatosPurgablesCommand => Result.Exito(0),
            DiagnosticarDatosPurgablesCommand => Result.Exito(diagnostico ?? new ResultadoDiagnosticoPurgaDto(128, 14, 142)),
            EjecutarPurgaCommand c => (alEjecutar ?? (_ => Result.Exito(42)))(c),
            ProgramarPurgaCommand c => (alProgramar ?? (_ => Result.Exito()))(c),
            CancelarPurgaCommand => Result.Exito(),
            MarcarTenantAvisadoCommand => Result.Exito(),
            _ => throw new NotSupportedException($"Petición no prevista en este test: {peticion.GetType().Name}.")
        });

        Services.AddScoped<IMediator>(_ => mediator);
        Services.AddScoped<ToastService>();
        // Los textos del aviso de cambios sin guardar (TextosComunes) se leen de los .resx.
        Services.AddLocalization();
        Services.AddSingleton<ILogger<RetencionPage>>(_logger);
        Services.AddSingleton<IOptions<RetencionDatosOptions>>(Options.Create(
            new RetencionDatosOptions { Activa = politicaActiva, AniosRetencionTrabajadores = aniosTrabajadores }));

        return (Render<RetencionPage>(), mediator);
    }

    private static IElement BotonConTexto(IRenderedComponent<RetencionPage> cut, string texto) =>
        cut.FindAll("button").Single(b => b.TextContent.Trim() == texto);

    private static IElement BotonDelDialogo(IRenderedComponent<RetencionPage> cut, string texto) =>
        cut.FindAll(".modal-pie button").Single(b => b.TextContent.Trim() == texto);

    private static Dictionary<string, string> CifrasDelDiagnostico(IRenderedComponent<RetencionPage> cut) =>
        cut.FindAll(".diagnostico-retencion-cifra").ToDictionary(
            c => c.QuerySelector(".diagnostico-retencion-rotulo")!.TextContent.Trim(),
            c => c.QuerySelector(".diagnostico-retencion-valor")!.TextContent.Trim());

    // ---------------------------------------------------------------- Política de retención

    /// <summary>
    /// Sin política, <see cref="BuscarDatosPurgablesCommand"/> falla siempre.
    /// Antes el botón se podía pulsar solo para recibir ese error.
    /// </summary>
    [Fact]
    public void Sin_politica_el_boton_de_buscar_esta_deshabilitado_y_la_pantalla_dice_por_que()
    {
        var (cut, _) = Renderizar(politicaActiva: false);

        BotonConTexto(cut, "Buscar datos que hayan cumplido plazo").HasAttribute("disabled").Should().BeTrue(
            "sin política activa el comando de buscar falla siempre: no se ofrece un botón que solo lleva a un error");
        cut.Find(".aviso-politica-retencion").TextContent.Should().Contain("Política desactivada")
            .And.Contain("No se pueden crear propuestas");
    }

    [Fact]
    public async Task Con_politica_no_hay_aviso_y_buscar_llega_al_comando()
    {
        var (cut, mediator) = Renderizar(politicaActiva: true);

        cut.FindAll(".aviso-politica-retencion").Should().BeEmpty();
        var buscar = BotonConTexto(cut, "Buscar datos que hayan cumplido plazo");
        buscar.HasAttribute("disabled").Should().BeFalse();

        await buscar.ClickAsync(new MouseEventArgs());

        mediator.Enviados.OfType<BuscarDatosPurgablesCommand>().Should().ContainSingle();
    }

    [Fact]
    public async Task Dos_clics_en_He_avisado_mandan_una_sola_orden()
    {
        var (cut, mediator) = Renderizar(politicaActiva: true, solicitudes: [PendienteDeRevision()]);
        IElement HeAvisado() => cut.FindAll("button").Single(b => b.TextContent.Contains("He avisado a la organización"));
        var enVuelo = new TaskCompletionSource();
        mediator.Retener = enVuelo.Task;

        var primero = HeAvisado().ClickAsync(new MouseEventArgs());
        HeAvisado().HasAttribute("disabled").Should().BeTrue("la orden está en vuelo");
        var segundo = HeAvisado().ClickAsync(new MouseEventArgs());
        await cut.InvokeAsync(enVuelo.SetResult);
        await primero;
        await segundo;

        mediator.Enviados.OfType<MarcarTenantAvisadoCommand>().Should().ContainSingle();
        HeAvisado().HasAttribute("disabled").Should().BeFalse("al terminar se puede volver a usar");
    }

    /// <summary>
    /// La primera <see cref="ObtenerSolicitudesPurgaQuery"/> se queda en vuelo hasta que el test la suelta; el resto de
    /// peticiones responde en el acto.
    /// </summary>
    private sealed class MediatorConCargaInicialPendiente : IMediator
    {
        private bool _cargaInicialServida;

        public TaskCompletionSource<IReadOnlyList<SolicitudPurgaDto>> CargaInicial { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public List<object> Enviados { get; } = [];

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Enviados.Add(request);
            if (request is ObtenerSolicitudesPurgaQuery && !_cargaInicialServida)
            {
                _cargaInicialServida = true;
                return (TResponse)(object)new ResumenRetencionDto(await CargaInicial.Task, null);
            }

            return (TResponse)(request switch
            {
                ObtenerSolicitudesPurgaQuery => (object)new ResumenRetencionDto([PendienteDeRevision()], null),
                BuscarDatosPurgablesCommand => Result.Exito(1),
                _ => throw new NotSupportedException($"Petición no prevista en este test: {request.GetType().Name}.")
            });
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

    /// <summary>
    /// #2187: pulsar buscar durante la carga inicial lanzaba una segunda carga solapada con la primera. Si la consulta de
    /// la primera corría después del Command, la tabla salía con las propuestas nuevas y buscar todavía en curso, y el E2E
    /// actuaba sobre ella (pulsó «He avisado a la organización» a menos de 15 ms del Command, cuando la recarga de buscar
    /// tarda en llegar ~460 ms). Ahora buscar espera, deshabilitado, a que la lista termine de cargar.
    /// </summary>
    [Fact]
    public async Task Buscar_espera_deshabilitado_a_que_termine_la_carga_inicial_de_la_lista()
    {
        var mediator = new MediatorConCargaInicialPendiente();
        Services.AddScoped<IMediator>(_ => mediator);
        Services.AddScoped<ToastService>();
        Services.AddLocalization();
        Services.AddSingleton<ILogger<RetencionPage>>(_logger);
        Services.AddSingleton<IOptions<RetencionDatosOptions>>(Options.Create(
            new RetencionDatosOptions { Activa = true, AniosRetencionTrabajadores = 5 }));

        var cut = Render<RetencionPage>();

        BotonConTexto(cut, "Buscar datos que hayan cumplido plazo").HasAttribute("disabled").Should().BeTrue(
            "con la carga inicial en vuelo, buscar lanzaría una segunda carga solapada con ella");

        await cut.InvokeAsync(() => mediator.CargaInicial.SetResult(Array.Empty<SolicitudPurgaDto>()));
        cut.WaitForAssertion(() =>
            BotonConTexto(cut, "Buscar datos que hayan cumplido plazo").HasAttribute("disabled").Should().BeFalse());

        await BotonConTexto(cut, "Buscar datos que hayan cumplido plazo").ClickAsync(new MouseEventArgs());

        mediator.Enviados.OfType<BuscarDatosPurgablesCommand>().Should().ContainSingle();
        cut.WaitForAssertion(() => cut.FindAll(".tabla-datos tbody tr").Should().ContainSingle());
    }

    /// <summary>
    /// DEC-35: sin política solo se puede diagnosticar. El diagnóstico cuenta
    /// por categoría y no crea, programa ni ejecuta nada.
    /// </summary>
    [Fact]
    public async Task El_diagnostico_cuenta_por_categoria_sin_proponer_ni_destruir()
    {
        var (cut, mediator) = Renderizar(politicaActiva: false);

        await BotonConTexto(cut, "Ver diagnóstico").ClickAsync(new MouseEventArgs());

        mediator.Enviados.OfType<DiagnosticarDatosPurgablesCommand>().Should().ContainSingle();
        mediator.Enviados.Should().NotContain(p => p is BuscarDatosPurgablesCommand || p is ProgramarPurgaCommand
                                                   || p is EjecutarPurgaCommand,
            "diagnosticar solo cuenta: no puede proponer, autorizar ni destruir nada");

        CifrasDelDiagnostico(cut).Should().Equal(new Dictionary<string, string>
        {
            ["Documentos"] = "128",
            ["Trabajadores dados de baja"] = "14",
            ["Total"] = "142",
        });
        BotonConTexto(cut, "Volver a contar").Should().NotBeNull();
    }

    /// <summary>
    /// Sin plazo para trabajadores, <c>DiagnosticarAsync</c> devuelve 0 sin
    /// haber contado. La pantalla no puede presentar ese 0 como un recuento.
    /// </summary>
    [Fact]
    public async Task Sin_plazo_para_trabajadores_el_diagnostico_no_presenta_un_cero_que_no_conto()
    {
        var (cut, _) = Renderizar(
            politicaActiva: false, aniosTrabajadores: null, diagnostico: new ResultadoDiagnosticoPurgaDto(128, 0, 128));

        await BotonConTexto(cut, "Ver diagnóstico").ClickAsync(new MouseEventArgs());

        CifrasDelDiagnostico(cut)["Trabajadores dados de baja"].Should().Be("No aplica");
        cut.Find(".diagnostico-retencion-nota").TextContent.Should().Contain("no fija plazo para los trabajadores");
    }

    // ---------------------------------------------------------------- Ejecutar (irreversible)

    [Fact]
    public async Task Pulsar_ejecutar_ahora_no_envia_nada_y_abre_la_confirmacion()
    {
        var (cut, mediator) = Renderizar(politicaActiva: true, solicitudes: [ListaParaEjecutar()]);

        await BotonConTexto(cut, "Ejecutar ahora").ClickAsync(new MouseEventArgs());

        mediator.Enviados.OfType<EjecutarPurgaCommand>().Should().BeEmpty(
            "ejecutar anonimiza y borra archivos sin vuelta atrás: no puede salir de un solo clic");
        cut.Find("[role=dialog] h2").TextContent.Should().Contain("Ejecutar la destrucción");
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task El_reintento_exige_lote_politica_y_confirmacion(bool politica, bool lote)
    {
        var solicitud = Ejecutada() with { BorradoPendiente = lote };
        var (cut, mediator) = Renderizar(politicaActiva: politica, solicitudes: [solicitud]);
        if (!politica || !lote)
        {
            cut.Markup.Should().NotContain("Reintentar borrado");
            return;
        }

        await BotonConTexto(cut, "Reintentar borrado").ClickAsync(new MouseEventArgs());
        mediator.Enviados.OfType<EjecutarPurgaCommand>().Should().BeEmpty();
        cut.Find("[role=dialog]").TextContent.Should().Contain("ya se anonimizaron");
        await BotonDelDialogo(cut, "Destruir definitivamente").ClickAsync(new MouseEventArgs());
        mediator.Enviados.OfType<EjecutarPurgaCommand>().Should().ContainSingle()
            .Which.Should().Be(new EjecutarPurgaCommand(solicitud.Id));
    }

    [Fact]
    public async Task Confirmar_ejecuta_esa_purga_exactamente_una_vez_y_cierra_el_dialogo()
    {
        var (cut, mediator) = Renderizar(politicaActiva: true, solicitudes: [ListaParaEjecutar()]);

        await BotonConTexto(cut, "Ejecutar ahora").ClickAsync(new MouseEventArgs());
        await BotonDelDialogo(cut, "Destruir definitivamente").ClickAsync(new MouseEventArgs());

        mediator.Enviados.OfType<EjecutarPurgaCommand>().Should().ContainSingle()
            .Which.Should().Be(new EjecutarPurgaCommand(SolicitudId));
        cut.FindAll("[role=dialog]").Should().BeEmpty();
    }

    [Fact]
    public async Task Cancelar_la_confirmacion_no_ejecuta()
    {
        var (cut, mediator) = Renderizar(politicaActiva: true, solicitudes: [ListaParaEjecutar()]);

        await BotonConTexto(cut, "Ejecutar ahora").ClickAsync(new MouseEventArgs());
        await BotonDelDialogo(cut, "Cancelar").ClickAsync(new MouseEventArgs());

        mediator.Enviados.OfType<EjecutarPurgaCommand>().Should().BeEmpty();
        cut.FindAll("[role=dialog]").Should().BeEmpty();
    }

    /// <summary>
    /// Una excepción no dice qué pasó: <c>EjecucionPurgaService</c> borra
    /// archivos antes de guardar, así que puede haber efectos parciales. El
    /// aviso no puede ser concluyente («no se ha dado por hecha» lo era), el
    /// diagnóstico depurado queda en el registro y la lista se recarga para enseñar
    /// el estado real. El diálogo se cierra: dejar «Destruir definitivamente»
    /// delante invitaría a repetir sin mirar.
    /// </summary>
    [Fact]
    public async Task Si_la_ejecucion_revienta_no_afirma_el_resultado_registra_y_recarga_el_estado_real()
    {
        var (cut, mediator) = Renderizar(
            politicaActiva: true, solicitudes: [ListaParaEjecutar()],
            alEjecutar: _ => throw new InvalidOperationException(ComprobacionDeRegistroM9.CorreoDePrueba));

        await BotonConTexto(cut, "Ejecutar ahora").ClickAsync(new MouseEventArgs());
        await BotonDelDialogo(cut, "Destruir definitivamente").ClickAsync(new MouseEventArgs());

        var aviso = Services.GetRequiredService<ToastService>().Mensajes
            .Should().ContainSingle(m => m.Tono == TonoToast.Error).Which.Mensaje;
        aviso.Should().Contain("No pudimos confirmar el resultado")
            .And.Contain("Revisa el estado de la propuesta antes de volver a intentarlo")
            .And.NotContain("No se ha dado por hecha", "tras una excepción no se sabe si hubo efectos parciales");

        _logger.Entradas.Should().ContainSingle(entrada => entrada.Nivel == LogLevel.Error);
        _logger.ComprobarDiagnostico(LogLevel.Error, typeof(InvalidOperationException), $"Error al ejecutar la purga {SolicitudId}: resultado sin confirmar.",
            $"SolicitudId={SolicitudId}");

        mediator.Enviados.OfType<ObtenerSolicitudesPurgaQuery>().Should().HaveCount(2,
            "tras el fallo la lista se vuelve a pedir para que el estado mostrado sea el real");
        cut.FindAll("[role=dialog]").Should().BeEmpty(
            "con el resultado sin confirmar no se deja el botón de destruir delante");
    }

    /// <summary>
    /// <c>EjecucionPurgaService</c> solo borra archivos al purgar Documentos;
    /// anonimizar Trabajadores vacía sus datos identificativos y no toca
    /// ningún fichero. La confirmación no puede anunciar un borrado que la
    /// operación no hace, y para Trabajadores lo dice expresamente.
    /// </summary>
    [Theory]
    [InlineData(TipoDatoPurgable.Documentos, "y a borrar sus archivos asociados", "No se borra ningún archivo")]
    [InlineData(TipoDatoPurgable.TrabajadoresDadosDeBaja, "No se borra ningún archivo", "borrar sus archivos")]
    public async Task La_confirmacion_dice_que_pasa_con_los_archivos_segun_el_tipo(
        TipoDatoPurgable tipo, string dice, string noDice)
    {
        var (cut, _) = Renderizar(politicaActiva: true, solicitudes: [ListaParaEjecutar(tipo)]);

        await BotonConTexto(cut, "Ejecutar ahora").ClickAsync(new MouseEventArgs());

        var cuerpo = cut.Find("[role=dialog] .modal-cuerpo").TextContent;
        cuerpo.Should().Contain(dice).And.NotContain(noDice).And.Contain("no se puede deshacer");
    }

    /// <summary>
    /// R4: una propuesta de Documentos ejecuta su lista, no una fecha de corte. La confirmación dice cuántos Documentos
    /// se propusieron y que solo se purgan los que hoy sigan cumpliendo su plazo; no promete purgar «lo que cumplió
    /// plazo antes del» corte, que con plazos por tipo de documento ya no es el criterio.
    /// </summary>
    [Fact]
    public async Task La_confirmacion_de_Documentos_habla_de_los_Documentos_propuestos_y_no_de_la_fecha_de_corte()
    {
        var (cut, _) = Renderizar(politicaActiva: true, solicitudes: [ListaParaEjecutar(TipoDatoPurgable.Documentos)]);

        await BotonConTexto(cut, "Ejecutar ahora").ClickAsync(new MouseEventArgs());

        var cuerpo = cut.Find("[role=dialog] .modal-cuerpo").TextContent;
        cuerpo.Should().Contain("los 42 Documentos propuestos")
            .And.Contain("se conservan")
            .And.NotContain("cumplieron plazo antes del")
            .And.NotContain("31/03/2020");
    }

    /// <summary>
    /// Una propuesta de Documentos anterior a la lista de propuestos, o una de Trabajadores en la que hoy cumplen la regla
    /// más de los que registró, falla cerrada en el servicio, que el comando devuelve
    /// como <c>SolicitudPurga.NoEjecutable</c>. La pantalla lo trata como rechazo limpio: enseña el motivo, no anuncia
    /// nada anonimizado y deja el diálogo abierto para cancelar.
    /// </summary>
    [Theory]
    [InlineData(TipoDatoPurgable.Documentos, EjecucionPurgaService.SinListaDePropuestos)]
    [InlineData(TipoDatoPurgable.TrabajadoresDadosDeBaja, EjecucionPurgaService.MasTrabajadoresQueLosPropuestos)]
    public async Task Una_propuesta_que_no_acredita_lo_que_propuso_no_se_da_por_ejecutada_y_dice_por_que(
        TipoDatoPurgable tipoDato, string motivo)
    {
        var (cut, mediator) = Renderizar(
            politicaActiva: true, solicitudes: [ListaParaEjecutar(tipoDato)],
            alEjecutar: _ => Result.Fallo<int>(Error.Crear("SolicitudPurga.NoEjecutable", motivo)));

        await BotonConTexto(cut, "Ejecutar ahora").ClickAsync(new MouseEventArgs());
        await BotonDelDialogo(cut, "Destruir definitivamente").ClickAsync(new MouseEventArgs());

        var mensajes = Services.GetRequiredService<ToastService>().Mensajes;
        mensajes.Should().ContainSingle(m => m.Tono == TonoToast.Error)
            .Which.Mensaje.Should().Contain(motivo);
        mensajes.Should().NotContain(m => m.Tono == TonoToast.Exito);
        mediator.Enviados.OfType<EjecutarPurgaCommand>().Should().ContainSingle();
        cut.FindAll("[role=dialog]").Should().NotBeEmpty("un rechazo limpio deja el diálogo abierto para cancelar");
    }

    // ---------------------------------------------------------------- Autorizar y descartar

    /// <summary>
    /// Una propuesta que ya existía no avanza con la política apagada, ni la de Trabajadores sin plazo para ellos: los
    /// botones salen deshabilitados y «Descartar» no. La última fila de cada tipo es el control.
    /// </summary>
    [Theory]
    [InlineData(false, 5, TipoDatoPurgable.Documentos, false)]
    [InlineData(true, null, TipoDatoPurgable.TrabajadoresDadosDeBaja, false)]
    [InlineData(true, null, TipoDatoPurgable.Documentos, true)]
    [InlineData(true, 5, TipoDatoPurgable.TrabajadoresDadosDeBaja, true)]
    public void Autorizar_y_ejecutar_dependen_de_la_politica_y_descartar_no(
        bool politicaActiva, int? aniosTrabajadores, TipoDatoPurgable tipo, bool disponibles)
    {
        var (cut, _) = Renderizar(politicaActiva, aniosTrabajadores: aniosTrabajadores,
            solicitudes: [PendienteDeRevision() with { TipoDato = tipo }, ListaParaEjecutar(tipo) with { Id = Guid.NewGuid() }]);

        BotonConTexto(cut, "Autorizar").HasAttribute("disabled").Should().Be(!disponibles);
        BotonConTexto(cut, "Ejecutar ahora").HasAttribute("disabled").Should().Be(!disponibles);
        cut.FindAll("button").Where(b => b.TextContent.Trim() == "Descartar").Should().HaveCount(2)
            .And.OnlyContain(b => !b.HasAttribute("disabled"));
        cut.Markup.Contains("no fija plazo para los Trabajadores: sus propuestas").Should().Be(politicaActiva && !disponibles,
            "un botón deshabilitado dice por qué; con la política apagada ya lo dice su propio aviso");
    }

    /// <summary>Sin plazo para los Trabajadores, con propuestas de los dos tipos en la lista: solo se detiene la suya.</summary>
    [Fact]
    public void Sin_plazo_para_Trabajadores_una_lista_mixta_solo_detiene_la_suya()
    {
        var (cut, _) = Renderizar(politicaActiva: true, aniosTrabajadores: null,
            solicitudes:
            [
                PendienteDeRevision() with { TipoDato = TipoDatoPurgable.TrabajadoresDadosDeBaja },
                PendienteDeRevision() with { Id = Guid.NewGuid() }
            ]);

        cut.FindAll("button").Where(b => b.TextContent.Trim() == "Autorizar").Select(b => b.HasAttribute("disabled"))
            .Should().Equal(true, false);
        cut.Markup.Should().Contain("no fija plazo para los Trabajadores: sus propuestas");
    }

    /// <summary>Con un plazo más largo que el de la propuesta, el servidor la rechaza: los botones no se ofrecen y la pantalla dice por qué.</summary>
    [Fact]
    public void Con_el_plazo_de_Trabajadores_alargado_su_propuesta_solo_se_descarta()
    {
        var (cut, _) = Renderizar(politicaActiva: true, aniosTrabajadores: 6,
            solicitudes: [PendienteDeRevision() with
            {
                TipoDato = TipoDatoPurgable.TrabajadoresDadosDeBaja, FechaCorte = DiaDeNegocio.Hoy().AddYears(-5)
            }]);

        BotonConTexto(cut, "Autorizar").HasAttribute("disabled").Should().BeTrue();
        BotonConTexto(cut, "Descartar").HasAttribute("disabled").Should().BeFalse();
        cut.Markup.Should().Contain("es ahora más largo que al crear alguna de sus propuestas")
            .And.NotContain("no fija plazo para los Trabajadores: sus propuestas");
    }

    /// <summary>Una propuesta de Trabajadores ya resuelta no tiene nada que autorizar: no saca el aviso.</summary>
    [Fact]
    public void Sin_plazo_para_Trabajadores_una_propuesta_suya_ya_resuelta_no_saca_el_aviso()
    {
        var (cut, _) = Renderizar(politicaActiva: true, aniosTrabajadores: null,
            solicitudes: [Ejecutada() with { TipoDato = TipoDatoPurgable.TrabajadoresDadosDeBaja }]);

        cut.FindAll("tr.fila-resuelta").Should().ContainSingle();
        cut.Markup.Should().NotContain("no fija plazo para los Trabajadores: sus propuestas");
    }

    [Fact]
    public async Task Autorizar_envia_la_fecha_elegida_para_esa_propuesta()
    {
        var (cut, mediator) = Renderizar(politicaActiva: true, solicitudes: [PendienteDeRevision()]);

        await BotonConTexto(cut, "Autorizar").ClickAsync(new MouseEventArgs());
        await cut.Find("[role=dialog] input[data-campo-fecha]").InputAsync(new ChangeEventArgs { Value = "2031-05-20" });
        await BotonDelDialogo(cut, "Autorizar").ClickAsync(new MouseEventArgs());

        mediator.Enviados.OfType<ProgramarPurgaCommand>().Should().ContainSingle()
            .Which.Should().Be(new ProgramarPurgaCommand(SolicitudId, new DateOnly(2031, 5, 20)));
        cut.FindAll("[role=dialog]").Should().BeEmpty();
    }

    /// <summary>La pantalla solo filtra lo que no es una fecha; no llega al comando.</summary>
    [Fact]
    public async Task Autorizar_sin_fecha_valida_no_envia_nada_y_lo_dice()
    {
        var (cut, mediator) = Renderizar(politicaActiva: true, solicitudes: [PendienteDeRevision()]);

        await BotonConTexto(cut, "Autorizar").ClickAsync(new MouseEventArgs());
        await cut.Find("[role=dialog] input[data-campo-fecha]").InputAsync(new ChangeEventArgs { Value = "" });
        await BotonDelDialogo(cut, "Autorizar").ClickAsync(new MouseEventArgs());

        mediator.Enviados.OfType<ProgramarPurgaCommand>().Should().BeEmpty();
        cut.Find("[role=dialog] .alerta-formulario").TextContent.Should().Be("Indica una fecha válida.");
    }

    /// <summary>
    /// Ronda 2 de revisión, MEDIO: con la fecha a medias el padre aún tiene la propuesta; si el clic en Autorizar llega sin el
    /// blur previo (Safari no enfoca un botón), no puede autorizarse la destrucción con una fecha distinta de la que se ve.
    /// </summary>
    [Fact]
    public async Task Autorizar_con_la_fecha_a_medias_y_sin_blur_no_envia_nada()
    {
        var (cut, mediator) = Renderizar(politicaActiva: true, solicitudes: [PendienteDeRevision()]);

        await BotonConTexto(cut, "Autorizar").ClickAsync(new MouseEventArgs());
        await cut.Find("[role=dialog] input[data-campo-fecha]").InputAsync(new ChangeEventArgs { Value = "15/0" });
        await BotonDelDialogo(cut, "Autorizar").ClickAsync(new MouseEventArgs());

        mediator.Enviados.OfType<ProgramarPurgaCommand>().Should().BeEmpty("la fecha que se ve no es la propuesta que el padre aún tiene");
        cut.Find("[role=dialog] .alerta-formulario").TextContent.Should().Be("Indica una fecha válida.");
    }

    /// <summary>
    /// La fecha pasada NO la filtra la pantalla: la rechaza el dominio
    /// (<c>SolicitudPurga.Programar</c>) y el handler la devuelve como fallo.
    /// Lo que se observa aquí es que ese rechazo se enseña y el diálogo sigue
    /// abierto para corregirla.
    /// </summary>
    [Fact]
    public async Task Autorizar_con_fecha_pasada_ensena_el_rechazo_y_deja_el_dialogo_abierto()
    {
        const string rechazo = "La fecha de ejecución no puede ser anterior a hoy.";
        var (cut, mediator) = Renderizar(
            politicaActiva: true, solicitudes: [PendienteDeRevision()],
            alProgramar: _ => Result.Fallo(Error.Crear("SolicitudPurga.FechaNoValida", rechazo)));

        await BotonConTexto(cut, "Autorizar").ClickAsync(new MouseEventArgs());
        await cut.Find("[role=dialog] input[data-campo-fecha]").InputAsync(new ChangeEventArgs { Value = "2001-01-01" });
        await BotonDelDialogo(cut, "Autorizar").ClickAsync(new MouseEventArgs());

        mediator.Enviados.OfType<ProgramarPurgaCommand>().Should().ContainSingle()
            .Which.FechaEjecucion.Should().Be(new DateOnly(2001, 1, 1));
        cut.Find("[role=dialog] .alerta-formulario").TextContent.Should().Be(rechazo);
    }

    /// <summary>
    /// S12 (lote 3b): los dos formularios de Retención son <c>ModalFormulario</c>; el error del formulario sale en el aviso fijo, fuera del
    /// cuerpo desplazable (D-20), y escribir de nuevo lo retira. El primario de cada uno es único y sigue ahí tras el rechazo.
    /// </summary>
    [Fact]
    public async Task El_rechazo_de_Autorizar_sale_en_el_aviso_fijo_y_escribir_de_nuevo_lo_retira()
    {
        const string rechazo = "La fecha de ejecución no puede ser anterior a hoy.";
        var (cut, _) = Renderizar(
            politicaActiva: true, solicitudes: [PendienteDeRevision()],
            alProgramar: _ => Result.Fallo(Error.Crear("SolicitudPurga.FechaNoValida", rechazo)));

        await BotonConTexto(cut, "Autorizar").ClickAsync(new MouseEventArgs());
        await cut.Find("[role=dialog] input[data-campo-fecha]").InputAsync(new ChangeEventArgs { Value = "2001-01-01" });
        await BotonDelDialogo(cut, "Autorizar").ClickAsync(new MouseEventArgs());

        cut.Find(".modal-aviso .alerta-formulario").TextContent.Should().Be(rechazo);
        cut.FindAll(".modal-cuerpo .alerta-formulario").Should().BeEmpty("el aviso va fuera del cuerpo desplazable (D-20)");
        cut.FindAll("[role=dialog] .modal-pie button").Count(b => b.ClassList.Contains("boton-primario")).Should().Be(1);

        await cut.Find("[role=dialog] input[data-campo-fecha]").InputAsync(new ChangeEventArgs { Value = "2030-01-01" });

        cut.FindAll(".modal-aviso").Should().BeEmpty("escribir de nuevo retira el error anterior");
    }

    [Fact]
    public async Task El_motivo_que_falta_al_descartar_sale_en_el_aviso_fijo_y_escribirlo_lo_retira()
    {
        var (cut, _) = Renderizar(politicaActiva: true, solicitudes: [PendienteDeRevision()]);

        await BotonConTexto(cut, "Descartar").ClickAsync(new MouseEventArgs());
        await BotonDelDialogo(cut, "Descartar").ClickAsync(new MouseEventArgs());

        cut.Find(".modal-aviso .alerta-formulario").TextContent.Should().Be("Indica por qué se descarta esta purga.");
        cut.FindAll(".modal-cuerpo .alerta-formulario").Should().BeEmpty();

        await cut.Find("[role=dialog] input").InputAsync(new ChangeEventArgs { Value = "Política interna de 10 años" });

        cut.FindAll(".modal-aviso").Should().BeEmpty();
    }

    /// <summary>
    /// Espejo de <c>CancelarPurgaCommandValidator</c> (NotEmpty rechaza vacío y
    /// solo espacios): sin motivo no sale ningún comando.
    /// </summary>
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Descartar_sin_motivo_no_envia_nada_y_lo_pide(string motivo)
    {
        var (cut, mediator) = Renderizar(politicaActiva: true, solicitudes: [PendienteDeRevision()]);

        await BotonConTexto(cut, "Descartar").ClickAsync(new MouseEventArgs());
        await cut.Find("[role=dialog] input").InputAsync(new ChangeEventArgs { Value = motivo });
        await BotonDelDialogo(cut, "Descartar").ClickAsync(new MouseEventArgs());

        mediator.Enviados.OfType<CancelarPurgaCommand>().Should().BeEmpty(
            "descartar exige motivo: el histórico tiene que decir por qué se conservaron esos datos");
        cut.Find("[role=dialog] .alerta-formulario").TextContent.Should().Be("Indica por qué se descarta esta purga.");
    }

    [Fact]
    public async Task Descartar_con_motivo_envia_ese_motivo_para_esa_propuesta()
    {
        const string motivo = "La organización conserva estos documentos por política interna";
        var (cut, mediator) = Renderizar(politicaActiva: true, solicitudes: [PendienteDeRevision()]);

        await BotonConTexto(cut, "Descartar").ClickAsync(new MouseEventArgs());
        await cut.Find("[role=dialog] input").InputAsync(new ChangeEventArgs { Value = motivo });
        await BotonDelDialogo(cut, "Descartar").ClickAsync(new MouseEventArgs());

        mediator.Enviados.OfType<CancelarPurgaCommand>().Should().ContainSingle()
            .Which.Should().Be(new CancelarPurgaCommand(SolicitudId, motivo));
        cut.FindAll("[role=dialog]").Should().BeEmpty();
    }

    // ---------------------------------------------------------------- Histórico

    /// <summary>
    /// Comportamiento conservado: las resueltas se quedan como registro, sin
    /// ninguna acción, y la fila lo dice con un guion en vez de quedar vacía.
    /// </summary>
    [Fact]
    public void Una_propuesta_resuelta_se_conserva_sin_acciones()
    {
        var (cut, _) = Renderizar(politicaActiva: true, solicitudes: [Ejecutada()]);

        var fila = cut.Find("tr.fila-resuelta");
        fila.QuerySelectorAll(".acciones-purga button").Should().BeEmpty();
        fila.QuerySelector(".sin-acciones")!.TextContent.Should().Be("—");
        fila.TextContent.Should().Contain("Ejecutada el");
    }

    // ------------------------------------------------ atajos de lista (I-13)

    private static Task Atajo(IRenderedComponent<RetencionPage> cut, string tecla) =>
        cut.InvokeAsync(() => cut.FindComponent<AtajosListaTeclado>().Instance.RecibirAtajo(tecla));

    private static List<string> QueEnfocado(IRenderedComponent<RetencionPage> cut) =>
        cut.FindAll("tbody tr.fila-enfocada").Select(tr => tr.QuerySelector(".purga-tipo")!.TextContent.Trim()).ToList();

    /// <summary>I-13: "j" y "k" recorren las solicitudes de purga.</summary>
    [Fact]
    public async Task j_y_k_recorren_las_solicitudes_de_purga()
    {
        var (cut, _) = Renderizar(politicaActiva: true,
            solicitudes: [ListaParaEjecutar(TipoDatoPurgable.Documentos), Ejecutada()]);

        QueEnfocado(cut).Should().BeEmpty();

        await Atajo(cut, "j");
        var primera = QueEnfocado(cut);
        primera.Should().HaveCount(1);

        await Atajo(cut, "j");
        QueEnfocado(cut).Should().HaveCount(1);

        await Atajo(cut, "k");
        QueEnfocado(cut).Should().Equal(primera);

        await Atajo(cut, "k");
        QueEnfocado(cut).Should().Equal(primera, "la primera fila es el tope");
    }

    /// <summary>
    /// Hueco declarado: aqui NO hay "Enter" ni "x". Las acciones de la fila son
    /// avisar, programar o purgar (escrituras, y una de ellas irreversible),
    /// asi que ninguna puede colgar de una tecla que significa "abrir". El test
    /// fija que no se envia ningun comando ni se abre ninguna confirmacion.
    /// </summary>
    [Theory]
    [InlineData("Enter")]
    [InlineData("x")]
    public async Task Ni_Enter_ni_x_hacen_nada_en_retencion(string tecla)
    {
        var (cut, mediator) = Renderizar(politicaActiva: true,
            solicitudes: [ListaParaEjecutar(TipoDatoPurgable.Documentos), Ejecutada()]);
        await Atajo(cut, "j");
        var enfocadaAntes = QueEnfocado(cut);

        await Atajo(cut, tecla);

        QueEnfocado(cut).Should().Equal(enfocadaAntes, "el foco no se mueve");
        cut.FindAll("[role=dialog]").Should().BeEmpty("ninguna de las dos abre una confirmacion");
        mediator.Enviados.OfType<EjecutarPurgaCommand>().Should().BeEmpty();
        mediator.Enviados.OfType<ProgramarPurgaCommand>().Should().BeEmpty();
    }

    // ---------------------------------------------------------------- P1-E2b: aviso de cambios sin guardar

    private NavigationManager Navegacion => Services.GetRequiredService<NavigationManager>();

    [Fact]
    public async Task Aviso_autorizar_con_la_fecha_propuesta_no_pregunta_al_salir()
    {
        var (cut, _) = Renderizar(politicaActiva: true, solicitudes: [PendienteDeRevision()]);
        await BotonConTexto(cut, "Autorizar").ClickAsync(new MouseEventArgs());
        cut.Find("[role=dialog] input[data-campo-fecha]").GetAttribute("value").Should().NotBeNullOrEmpty(
            "el test necesita la fecha propuesta ya puesta");

        await cut.SalirYComprobarQueNoPreguntaAsync(Navegacion, "la fecha propuesta no es un cambio de quien autoriza");
    }

    /// <summary>D-05: «Cancelar» del diálogo de autorizar cierra como la X.</summary>
    [Fact]
    public async Task Cancelar_autorizar_con_otra_fecha_pregunta_y_sin_tocar_cierra()
    {
        var (cut, _) = Renderizar(politicaActiva: true, solicitudes: [PendienteDeRevision()]);
        await BotonConTexto(cut, "Autorizar").ClickAsync(new MouseEventArgs());
        await cut.ComprobarQueCancelarSinCambiosCierraAsync(".modal-pie", "[role=dialog]");

        await BotonConTexto(cut, "Autorizar").ClickAsync(new MouseEventArgs());
        await cut.Find("[role=dialog] input[data-campo-fecha]").InputAsync(new ChangeEventArgs { Value = "2031-05-20" });
        await cut.PulsarCancelarDelPieAsync(".modal-pie");

        await cut.ComprobarQuePreguntaYDescartarAsync("[role=dialog] input[data-campo-fecha]");
    }

    [Fact]
    public async Task Aviso_autorizar_con_otra_fecha_pregunta_al_salir()
    {
        var (cut, _) = Renderizar(politicaActiva: true, solicitudes: [PendienteDeRevision()]);
        await BotonConTexto(cut, "Autorizar").ClickAsync(new MouseEventArgs());

        await cut.Find("[role=dialog] input[data-campo-fecha]").InputAsync(new ChangeEventArgs { Value = "2031-05-20" });

        await cut.SalirYComprobarQuePreguntaAsync(Navegacion);
    }

    /// <summary>
    /// Ronda 2 de Codex, MEDIO: mientras la fecha está a medias el padre aún ve la propuesta y la instantánea no notaba nada,
    /// de modo que salir (o Escape) tiraba lo escrito sin avisar.
    /// </summary>
    [Fact]
    public async Task Aviso_autorizar_con_la_fecha_a_medias_pregunta_al_salir()
    {
        var (cut, _) = Renderizar(politicaActiva: true, solicitudes: [PendienteDeRevision()]);
        await BotonConTexto(cut, "Autorizar").ClickAsync(new MouseEventArgs());

        await cut.Find("[role=dialog] input[data-campo-fecha]").InputAsync(new ChangeEventArgs { Value = "15/0" });

        await cut.SalirYComprobarQuePreguntaAsync(Navegacion);
    }

    [Fact]
    public async Task Aviso_autorizar_con_otra_fecha_y_confirmar_deja_salir_sin_preguntar()
    {
        var (cut, mediator) = Renderizar(politicaActiva: true, solicitudes: [PendienteDeRevision()]);
        await BotonConTexto(cut, "Autorizar").ClickAsync(new MouseEventArgs());
        await cut.Find("[role=dialog] input[data-campo-fecha]").InputAsync(new ChangeEventArgs { Value = "2031-05-20" });

        await BotonDelDialogo(cut, "Autorizar").ClickAsync(new MouseEventArgs());

        mediator.Enviados.OfType<ProgramarPurgaCommand>().Should().ContainSingle("el caso solo vale si se autorizó");
        await cut.SalirYComprobarQueNoPreguntaAsync(Navegacion, "lo elegido ya está guardado");
    }

    [Fact]
    public async Task Aviso_descartar_con_motivo_escrito_pregunta_al_salir_y_sin_motivo_no()
    {
        var (cut, _) = Renderizar(politicaActiva: true, solicitudes: [PendienteDeRevision()]);
        await BotonConTexto(cut, "Descartar").ClickAsync(new MouseEventArgs());
        await cut.SalirYComprobarQueNoPreguntaAsync(Navegacion, "sin motivo escrito no hay nada que perder");

        await cut.InvokeAsync(() => Navegacion.NavigateTo("/"));
        await cut.Find("[role=dialog] input").InputAsync(new ChangeEventArgs { Value = "Política interna de 10 años" });

        await cut.SalirYComprobarQuePreguntaAsync(Navegacion);
    }

    // ---------------------------------------------------------------- D-05: «Volver» y la X de «Descartar la propuesta» preguntan con Motivo escrito

    private const string TextoDelMotivo = "Política interna de 10 años";

    private async Task<(IRenderedComponent<RetencionPage> Cut, MediatorRegistrador Mediator)> AbrirDescartarConMotivoAsync(string motivo)
    {
        var (cut, mediator) = Renderizar(politicaActiva: true, solicitudes: [PendienteDeRevision()]);
        await BotonConTexto(cut, "Descartar").ClickAsync(new MouseEventArgs());
        if (motivo.Length > 0)
            await cut.Find("[role=dialog] input").InputAsync(new ChangeEventArgs { Value = motivo });
        return (cut, mediator);
    }

    private static bool PreguntaDescartar(IRenderedComponent<RetencionPage> cut) =>
        cut.FindAll("h2").Any(h => h.TextContent.Trim() == "¿Descartar cambios?");

    /// <summary>
    /// D-05 (decisión de Chris, 2026-09-29: toda pérdida de edición pregunta): con el Motivo escrito, «Volver» ya no tira el texto
    /// sin aviso. «Seguir editando» conserva el Motivo (el comando que sale después lo lleva).
    /// </summary>
    [Fact]
    public async Task Volver_con_motivo_escrito_pregunta_y_seguir_editando_lo_conserva()
    {
        var (cut, mediator) = await AbrirDescartarConMotivoAsync(TextoDelMotivo);

        await BotonDelDialogo(cut, "Volver").ClickAsync(new MouseEventArgs());

        PreguntaDescartar(cut).Should().BeTrue("«Volver» con el Motivo escrito pregunta como la X");
        await cut.PulsarEnElAvisoAsync("Seguir editando");
        PreguntaDescartar(cut).Should().BeFalse();
        cut.FindAll("[role=dialog]").Should().NotBeEmpty("«Seguir editando» deja el diálogo abierto");
        await BotonDelDialogo(cut, "Descartar").ClickAsync(new MouseEventArgs());
        mediator.Enviados.OfType<CancelarPurgaCommand>().Should().ContainSingle(
            "«Seguir editando» conserva el Motivo: lo que viaja en el comando es lo que se había escrito")
            .Which.Motivo.Should().Be(TextoDelMotivo);
    }

    [Fact]
    public async Task La_X_con_motivo_escrito_pregunta_y_seguir_editando_lo_conserva()
    {
        var (cut, mediator) = await AbrirDescartarConMotivoAsync(TextoDelMotivo);

        await cut.Find(".modal-cerrar").ClickAsync(new MouseEventArgs());

        PreguntaDescartar(cut).Should().BeTrue();
        await cut.PulsarEnElAvisoAsync("Seguir editando");
        await BotonDelDialogo(cut, "Descartar").ClickAsync(new MouseEventArgs());
        mediator.Enviados.OfType<CancelarPurgaCommand>().Should().ContainSingle().Which.Motivo.Should().Be(TextoDelMotivo);
    }

    [Fact]
    public async Task Descartar_cambios_en_la_pregunta_de_Volver_cierra_sin_enviar_nada()
    {
        var (cut, mediator) = await AbrirDescartarConMotivoAsync(TextoDelMotivo);

        await BotonDelDialogo(cut, "Volver").ClickAsync(new MouseEventArgs());
        await cut.PulsarEnElAvisoAsync("Descartar cambios");

        cut.FindAll("[role=dialog]").Should().BeEmpty("al descartar se cierra");
        mediator.Enviados.OfType<CancelarPurgaCommand>().Should().BeEmpty("volver no descarta la propuesta");
        await cut.SalirYComprobarQueNoPreguntaAsync(Navegacion, "tras descartar los cambios no queda nada que perder");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Volver_y_la_X_sin_motivo_escrito_cierran_sin_preguntar(string motivo)
    {
        var (cut, _) = await AbrirDescartarConMotivoAsync(motivo);
        await BotonDelDialogo(cut, "Volver").ClickAsync(new MouseEventArgs());
        PreguntaDescartar(cut).Should().BeFalse("sin Motivo no hay nada que perder");
        cut.FindAll("[role=dialog]").Should().BeEmpty();

        await BotonConTexto(cut, "Descartar").ClickAsync(new MouseEventArgs());
        if (motivo.Length > 0)
            await cut.Find("[role=dialog] input").InputAsync(new ChangeEventArgs { Value = motivo });
        await cut.Find(".modal-cerrar").ClickAsync(new MouseEventArgs());
        PreguntaDescartar(cut).Should().BeFalse();
        cut.FindAll("[role=dialog]").Should().BeEmpty();
    }
}
