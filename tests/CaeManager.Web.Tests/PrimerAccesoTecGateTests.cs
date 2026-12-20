using AngleSharp.Dom;
using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Cumplimiento.AceptacionContractual;
using CaeManager.Application.Cumplimiento.Queries.ObtenerEstadoAceptacionTerminos;
using CaeManager.Application.Inbound.ConsentimientoLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.ContinuarSinAutorizarLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.DarConsentimientoLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura.Queries.ObtenerPrimerAccesoTec;
using CaeManager.Domain.Common;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Components.Layout;
using CaeManager.Web.Features.Cumplimiento;
using CaeManager.Web.Features.Inbound;
using CaeManager.Web.Features.Inbound.TenantTec.Components;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// La ventana del primer acceso de la Empresa contratista: la casilla nace sin marcar y es opcional, cerrarla no responde nada,
/// y solo dice que se guardó lo que el servidor confirmó.
/// </summary>
public class PrimerAccesoTecGateTests : BunitContext
{
    private static readonly PrimerAccesoTecDto Pendiente =
        new(TextoAutorizacionUnica.Vigente.Version, new EmpresaAutorizanteTec("Montajes Moncayo S.L.", "B10380186"));

    private readonly MediatorFalso _mediador = new();
    private readonly ToastService _toasts = new();
    private readonly VentanasObligatorias _obligatorias;

    public PrimerAccesoTecGateTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddLogging();
        Services.AddSingleton<IMediator>(_mediador);
        Services.AddSingleton(_toasts);
        _obligatorias = new VentanasObligatorias(_mediador);
        Services.AddSingleton(_obligatorias);
    }

    [Fact]
    public void Se_abre_sin_documentos_contractuales_pendientes_con_la_casilla_sin_marcar_y_el_texto_provisional_avisado()
    {
        var cut = Render<PrimerAccesoTecGate>();

        cut.Find(".au-casilla input").HasAttribute("checked").Should().BeFalse();
        cut.Find(".au-cuerpo .alerta-info").TextContent.Should().Contain("Texto provisional");
        cut.Find("[role=dialog]").TextContent.Should().Contain("Montajes Moncayo S.L.");
        Boton(cut, "Continuar sin autorizar").HasAttribute("disabled").Should().BeFalse("se puede continuar sin autorizar");
        _mediador.Enviados.Should().BeEmpty("abrirla no responde nada");
    }

    [Fact]
    public void Sin_marcar_continua_y_marcada_autoriza_con_lo_que_se_mostro()
    {
        // Mutante: enviar siempre la autorización, o perder el origen de la ventana.
        var cut = Render<PrimerAccesoTecGate>();
        Boton(cut, "Continuar sin autorizar").Click();
        _mediador.Enviados.Should().Equal(new ContinuarSinAutorizarLecturaCommand(Pendiente.VersionTexto, Pendiente.Autorizante));
        cut.FindAll("[role=dialog]").Should().BeEmpty();
        Toast().Should().Contain("Has continuado sin autorizar");

        _mediador.Enviados.Clear();
        var otra = Render<PrimerAccesoTecGate>();
        otra.Find(".au-casilla input").Change(true);
        Boton(otra, "Dar permiso").Click();
        _mediador.Enviados.Should().Equal(new DarConsentimientoLecturaCommand(Pendiente.VersionTexto, Pendiente.Autorizante, DesdePrimerAcceso: true));
        otra.FindAll("[role=dialog]").Should().BeEmpty();
        Toast().Should().Contain("Autorización guardada");
    }

    [Theory]
    [InlineData("Decidir más tarde")]
    [InlineData("X")]
    public void Cerrarla_no_responde_nada_y_no_vuelve_al_navegar_en_la_misma_sesion_abierta(string como)
    {
        // Mutante: contar el cierre como una negativa.
        var cut = Render<PrimerAccesoTecGate>();
        (como == "X" ? cut.Find(".modal-cerrar") : Boton(cut, como)).Click();

        cut.FindAll("[role=dialog]").Should().BeEmpty();
        Navegar();
        cut.FindAll("[role=dialog]").Should().BeEmpty();
        _mediador.Enviados.Should().BeEmpty();
        _toasts.Mensajes.Should().BeEmpty();
        Render<PrimerAccesoTecGate>().FindAll("[role=dialog]").Should().ContainSingle("al recargar se vuelve a ofrecer");
    }

    [Theory]
    [InlineData(true, true, "Autorización guardada")]
    [InlineData(true, false, "No se ha guardado tu respuesta")]
    [InlineData(false, true, "Has continuado sin autorizar")]
    public async Task Cerrarla_mientras_guarda_no_calla_en_que_quedo(bool marcada, bool seGuarda, string mensaje)
    {
        // Mutante: aceptar el cierre con la respuesta en curso; la autorización quedaba dada sin decirlo.
        var enVuelo = _mediador.EnVuelo = new TaskCompletionSource();
        _mediador.Responder = () => seGuarda ? Result.Exito() : Result.Fallo(Error.Crear("Otro", "texto interno"));
        var cut = Render<PrimerAccesoTecGate>();
        if (marcada)
            cut.Find(".au-casilla input").Change(true);
        var guardado = Boton(cut, marcada ? "Dar permiso" : "Continuar sin autorizar").ClickAsync(new MouseEventArgs());

        cut.Find(".modal-cerrar").Click();
        if (marcada)
            cut.FindAll("button").Single(b => b.TextContent.Trim() == "Descartar cambios").Click();
        cut.FindAll("[role=dialog]").Should().ContainSingle("todavía no se sabe si se guardó");

        enVuelo.SetResult();
        await guardado;

        cut.FindAll("[role=dialog]").Should().HaveCount(seGuarda ? 0 : 1);
        (seGuarda ? Toast() : cut.Find("[role=dialog]").TextContent).Should().Contain(mensaje);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Espera_a_las_ventanas_obligatorias_y_sale_al_cerrarse_la_ultima(bool terminos)
    {
        _mediador.DebeAceptarTerminos = terminos;
        _mediador.Contractuales = terminos ? [] : [new("Condiciones", "Condiciones generales", "1.0", new string('a', 64))];
        var cut = Render<PrimerAccesoTecGate>();
        cut.FindAll("[role=dialog]").Should().BeEmpty();

        _mediador.DebeAceptarTerminos = false;
        _mediador.Contractuales = [];
        _obligatorias.AvisarCierre();

        cut.WaitForAssertion(() => cut.FindAll("[role=dialog]").Should().ContainSingle());
    }

    [Fact]
    public void Si_la_organizacion_se_acredita_con_la_sesion_abierta_sale_al_navegar()
    {
        _mediador.Pendiente = null;
        var cut = Render<PrimerAccesoTecGate>();
        cut.FindAll("[role=dialog]").Should().BeEmpty();
        _mediador.ConsultasObligatorias.Should().Be(0, "a quien no le toca no se le pregunta por las otras ventanas");

        _mediador.Pendiente = Pendiente;
        Navegar();
        cut.WaitForAssertion(() => cut.FindAll("[role=dialog]").Should().ContainSingle());
    }

    [Fact]
    public void Si_falla_la_consulta_no_se_ensena_ni_bloquea_y_se_reintenta_al_navegar()
    {
        _mediador.FallaLaConsulta = true;
        var cut = Render<PrimerAccesoTecGate>();
        cut.Markup.Trim().Should().BeEmpty();

        _mediador.FallaLaConsulta = false;
        Navegar();
        cut.WaitForAssertion(() => cut.FindAll("[role=dialog]").Should().ContainSingle());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Si_el_guardado_lanza_no_dice_que_se_guardo_ni_que_no(bool marcada)
    {
        _mediador.Responder = () => throw new InvalidOperationException("conexión perdida");
        var cut = Render<PrimerAccesoTecGate>();
        if (marcada)
            cut.Find(".au-casilla input").Change(true);
        Boton(cut, marcada ? "Dar permiso" : "Continuar sin autorizar").Click();

        cut.Find("[role=dialog]").TextContent.Should().Contain("No hemos podido confirmar el resultado");
        cut.Find("[role=dialog]").TextContent.Should().NotContain("conexión perdida");
        _toasts.Mensajes.Should().BeEmpty();
    }

    public static TheoryData<Error, bool, string> Rechazos => new()
    {
        { ConsentimientoLecturaErrores.YaDado, true, "ya había dado la autorización única" },
        { ConsentimientoLecturaErrores.YaDecidido, true, "ya respondió a esta autorización" },
        { ConsentimientoLecturaErrores.NoDisponible, true, "no está disponible" },
        { ConsentimientoLecturaErrores.TextoCambiado, false, "han cambiado" },
        { Error.Crear("Otro", "texto interno"), false, "No se ha guardado tu respuesta" },
    };

    [Theory]
    [MemberData(nameof(Rechazos))]
    public void Un_rechazo_se_explica_sin_atribuirse_la_respuesta(Error error, bool cierra, string mensaje)
    {
        _mediador.Responder = () => Result.Fallo(error);
        var cut = Render<PrimerAccesoTecGate>();
        Boton(cut, "Continuar sin autorizar").Click();

        cut.FindAll("[role=dialog]").Should().HaveCount(cierra ? 0 : 1);
        var visto = cierra ? Toast() : cut.Find("[role=dialog]").TextContent;
        visto.Should().Contain(mensaje).And.NotContain("texto interno").And.NotContain("Has continuado");
        if (!cierra)
            _toasts.Mensajes.Should().BeEmpty();
    }

    [Fact]
    public void Si_cambia_la_Empresa_la_casilla_marcada_se_pierde()
    {
        // Mutante: conservar la marca hecha en nombre de otra razón social.
        _mediador.Responder = () =>
        {
            _mediador.Pendiente = Pendiente with { Autorizante = new EmpresaAutorizanteTec("Razón social nueva S.L.", "B10380194") };
            return Result.Fallo(ConsentimientoLecturaErrores.TextoCambiado);
        };
        var cut = Render<PrimerAccesoTecGate>();
        cut.Find(".au-casilla input").Change(true);
        Boton(cut, "Dar permiso").Click();

        cut.Find("[role=dialog]").TextContent.Should().Contain("Razón social nueva S.L.");
        Boton(cut, "Continuar sin autorizar").HasAttribute("disabled").Should().BeFalse();
    }

    [Fact]
    public void Al_retirarse_la_seleccion_de_Tenant_vuelve_a_consultar_y_al_desmontarse_deja_de_escuchar()
    {
        var tenant = new TenantConAviso();
        Services.AddSingleton<ITenantActual>(tenant);
        var cut = Render<PrimerAccesoTecGate>();
        cut.FindAll("[role=dialog]").Should().ContainSingle();

        _mediador.Pendiente = null;
        tenant.Retirar();
        cut.WaitForAssertion(() => cut.FindAll("[role=dialog]").Should().BeEmpty());

        tenant.Oyentes.Should().Be(1);
        cut.Instance.Dispose();
        tenant.Oyentes.Should().Be(0);
    }

    [Fact]
    public void El_modulo_la_registra_para_que_el_marco_la_monte_solo_con_el_circuito()
    {
        // Mutante: no registrarla, o pintarla al prerenderizar.
        var servicios = InboundServicios.Registrar(new ServiceCollection());
        var registrado = servicios.Select(d => d.ImplementationInstance).OfType<ComponenteDeEntrada>().Should().ContainSingle().Subject;
        registrado.Componente.Should().Be(typeof(PrimerAccesoTecGate));
        Services.AddSingleton(registrado);

        SetRendererInfo(new RendererInfo("Static", false));
        Render<ComponentesDeEntrada>().FindAll("[role=dialog]").Should().BeEmpty();
        SetRendererInfo(new RendererInfo("Server", true));
        Render<ComponentesDeEntrada>().FindAll("[role=dialog]").Should().ContainSingle();
    }

    private static IElement Boton(IRenderedComponent<PrimerAccesoTecGate> cut, string texto) =>
        cut.Find("[role=dialog]").QuerySelectorAll("button").First(b => b.TextContent.Trim() == texto);

    private void Navegar() => Services.GetRequiredService<NavigationManager>().NavigateTo($"/otra-{Guid.NewGuid():N}");

    private string Toast() => _toasts.Mensajes[^1].Mensaje;

    private sealed class TenantConAviso : ITenantActual, IAvisoSeleccionRetirada
    {
        public Guid? TenantId { get; } = Guid.NewGuid();
        public int Oyentes => TenantSeleccionadoRetirado?.GetInvocationList().Length ?? 0;
        public event Action<Guid>? TenantSeleccionadoRetirado;
        public void Retirar() => TenantSeleccionadoRetirado?.Invoke(Guid.NewGuid());
    }

    private sealed class MediatorFalso : IMediator
    {
        public PrimerAccesoTecDto? Pendiente { get; set; } = PrimerAccesoTecGateTests.Pendiente;
        public bool DebeAceptarTerminos { get; set; }
        public IReadOnlyList<DocumentoContractualPendienteDto> Contractuales { get; set; } = [];
        public bool FallaLaConsulta { get; set; }
        public Func<Result> Responder { get; set; } = Result.Exito;
        /// <summary>Si se fija, la respuesta queda guardándose hasta que la prueba la complete.</summary>
        public TaskCompletionSource? EnVuelo { get; set; }
        public int ConsultasObligatorias { get; private set; }
        public List<object> Enviados { get; } = [];

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            object? respuesta;
            switch (request)
            {
                case ObtenerPrimerAccesoTecQuery:
                    respuesta = FallaLaConsulta ? throw new InvalidOperationException("base caída") : Pendiente;
                    break;
                case ObtenerEstadoAceptacionTerminosQuery:
                    ConsultasObligatorias++;
                    respuesta = DebeAceptarTerminos;
                    break;
                case ObtenerAceptacionesContractualesPendientesQuery:
                    ConsultasObligatorias++;
                    respuesta = Contractuales;
                    break;
                case DarConsentimientoLecturaCommand or ContinuarSinAutorizarLecturaCommand:
                    Enviados.Add(request);
                    if (EnVuelo is { } enVuelo)
                        return TrasEsperar<TResponse>(enVuelo.Task);
                    respuesta = Responder();
                    break;
                default:
                    throw new NotSupportedException(request.GetType().Name);
            }

            return Task.FromResult((TResponse)respuesta!);
        }

        private async Task<TResponse> TrasEsperar<TResponse>(Task espera)
        {
            await espera;
            return (TResponse)(object)Responder();
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest => throw new NotSupportedException();
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default) where TNotification : INotification => Task.CompletedTask;
    }
}
