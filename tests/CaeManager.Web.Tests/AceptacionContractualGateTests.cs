using System.Net;
using AngleSharp.Dom;
using Bunit;
using Bunit.TestDoubles;
using CaeManager.Application.Common;
using CaeManager.Application.Cumplimiento.AceptacionContractual;
using CaeManager.Application.Cumplimiento.Queries.ObtenerEstadoAceptacionTerminos;
using CaeManager.Domain.Common;
using CaeManager.Web.Features.Cumplimiento;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;

namespace CaeManager.Web.Tests;

/// <summary>
/// #2009, D-6: el gate de aceptación contractual fuera del alta. Con el catálogo vacío (la consulta devuelve una
/// lista vacía, como hoy en producción) no pinta nada. Con documentos pendientes bloquea con una casilla por
/// documento —condiciones generales y contrato de encargo separadas—, ninguna premarcada, la declaración de
/// facultades aparte y el botón deshabilitado hasta marcarlo todo.
/// </summary>
public class AceptacionContractualGateTests : BunitContext
{
    private static readonly DocumentoContractualPendienteDto Condiciones =
        new("Condiciones", "Condiciones generales de prueba", "1.0", new string('a', 64));
    private static readonly DocumentoContractualPendienteDto Encargo =
        new("Encargo", "Contrato de encargo de prueba", "2.1", new string('b', 64));

    private readonly BunitPersistentComponentState _estadoPersistente;

    public AceptacionContractualGateTests()
    {
        _estadoPersistente = this.AddBunitPersistentComponentState();
        Services.AddLocalization();
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddSingleton<ICurrentUserService>(new UsuarioFalso());
        Services.AddSingleton<IHttpContextAccessor>(_accesorHttp);
    }

    /// <summary>Sin contexto salvo que el test lo ponga: así el accesor no tapa la falta del HttpContext en cascada.</summary>
    private readonly HttpContextAccessor _accesorHttp = new();

    private sealed class MediatorFalso(params DocumentoContractualPendienteDto[] pendientes) : IMediator
    {
        public List<AceptarDocumentosContractualesCommand> Aceptaciones { get; } = [];
        public int Consultas { get; private set; }
        public Result ResultadoAceptar { get; set; } = Result.Exito();
        /// <summary>Lo que devuelve la consulta después de un intento fallido; por defecto, lo mismo que antes.</summary>
        public IReadOnlyList<DocumentoContractualPendienteDto>? PendientesTrasFallo { get; set; }
        /// <summary>Cuántas de las primeras consultas lanzan, como una base caída.</summary>
        public int ConsultasQueFallan { get; set; }
        /// <summary>Si se fija, lo pendiente depende del Tenant que se vea al consultar, como la consulta real.</summary>
        public Func<IReadOnlyList<DocumentoContractualPendienteDto>>? PendientesDelTenantActual { get; set; }
        /// <summary>Si se fija, la siguiente consulta queda en vuelo hasta que el test la complete; se consume al usarla.</summary>
        public TaskCompletionSource<IReadOnlyList<DocumentoContractualPendienteDto>>? SiguienteConsultaEnVuelo { get; set; }

        private static async Task<TResponse> EsperarConsulta<TResponse>(Task<IReadOnlyList<DocumentoContractualPendienteDto>> consulta) =>
            (TResponse)(object)await consulta;

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            switch (request)
            {
                case ObtenerAceptacionesContractualesPendientesQuery:
                    Consultas++;
                    if (Consultas <= ConsultasQueFallan)
                        throw new InvalidOperationException("Fallo simulado de la consulta.");
                    if (SiguienteConsultaEnVuelo is { } enVuelo)
                    {
                        SiguienteConsultaEnVuelo = null;
                        return EsperarConsulta<TResponse>(enVuelo.Task);
                    }
                    IReadOnlyList<DocumentoContractualPendienteDto> lista = PendientesDelTenantActual is { } leer ? leer()
                        : Aceptaciones.Count == 0 ? pendientes
                        : ResultadoAceptar.EsExitoso ? [] : PendientesTrasFallo ?? pendientes;
                    return Task.FromResult((TResponse)(object)lista);
                case ObtenerEstadoAceptacionTerminosQuery:
                    return Task.FromResult((TResponse)(object)false);
                case AceptarDocumentosContractualesCommand comando:
                    Aceptaciones.Add(comando);
                    return Task.FromResult((TResponse)(object)ResultadoAceptar);
                default:
                    throw new NotSupportedException(request.GetType().Name);
            }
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

    [Theory]
    [InlineData(typeof(AceptacionContractualGate))]
    [InlineData(typeof(AceptacionTerminosGate))]
    public async Task Al_acabar_el_prerenderizado_se_desecha_sin_pedir_servicios_a_un_ambito_cerrado(Type ventana)
    {
        // Mutante: resolver el servicio en Dispose. El renderizador es del ámbito de la petición y se desecha con él ya cerrado.
        var servicios = new ServiceCollection();
        servicios.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        servicios.AddSingleton<IWebHostEnvironment>(new EntornoFalso());
        servicios.AddLogging();
        servicios.AddLocalization();
        servicios.AddRazorComponents();
        servicios.AddSingleton<IMediator>(new MediatorFalso());
        servicios.AddSingleton<ICurrentUserService>(new UsuarioFalso());
        servicios.AddSingleton<IHttpContextAccessor>(new HttpContextAccessor());
        servicios.AddScoped<VentanasObligatorias>();
        servicios.AddScoped(s => new HtmlRenderer(s, s.GetRequiredService<ILoggerFactory>()));
        await using var raiz = servicios.BuildServiceProvider();
        var peticion = raiz.CreateAsyncScope();
        var ventanas = peticion.ServiceProvider.GetRequiredService<VentanasObligatorias>();
        var renderizador = peticion.ServiceProvider.GetRequiredService<HtmlRenderer>();
        await renderizador.Dispatcher.InvokeAsync(() => renderizador.RenderComponentAsync(ventana, ParameterView.Empty));
        ventanas.HayObligatoria.Should().BeTrue("control: el renderizador estático no llega a OnAfterRender");

        await FluentActions.Awaiting(async () => await peticion.DisposeAsync()).Should().NotThrowAsync();

        ventanas.HayObligatoria.Should().BeFalse("se dio de baja al desecharse");
    }

    private sealed class EntornoFalso : IWebHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Production";
        public string ApplicationName { get; set; } = "CaeManager.Web.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class UsuarioFalso : ICurrentUserService
    {
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(Guid.Parse("eeeeeeee-0000-0000-0000-000000000001"));
        public Task<string?> ObtenerRolOrigenAsync() => ObtenerRolEfectivoAsync();
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>("Administrador");
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(Guid.Parse("eeeeeeee-0000-0000-0000-0000000000aa"));
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
    }

    private IRenderedComponent<AceptacionContractualGate> RenderGate(MediatorFalso mediador, bool conContextoHttp = true)
    {
        // Un test que persiste estado del prerenderizado ya lo registró: después de leer servicios no se puede añadir.
        if (!Services.Any(d => d.ServiceType == typeof(IMediator)))
            Services.AddSingleton<IMediator>(mediador);
        if (!conContextoHttp)
            return Render<AceptacionContractualGate>();

        var contexto = new DefaultHttpContext();
        contexto.Connection.RemoteIpAddress = IPAddress.Parse("::ffff:203.0.113.20");
        return Render<AceptacionContractualGate>(p => p.AddCascadingValue(contexto));
    }

    private static async Task MarcarTodoAsync(IRenderedComponent<AceptacionContractualGate> gate)
    {
        await Casilla(gate, "Condiciones").ChangeAsync(true);
        await Casilla(gate, "Encargo").ChangeAsync(true);
        await gate.Find(".campo-facultades input").ChangeAsync(true);
    }

    [Fact]
    public async Task Sin_IP_del_prerenderizado_recarga_la_pagina_en_vez_de_quedar_bloqueado()
    {
        var mediador = new MediatorFalso(Condiciones, Encargo);
        var gate = RenderGate(mediador, conContextoHttp: false);

        await MarcarTodoAsync(gate);
        await Boton(gate).ClickAsync();

        mediador.Aceptaciones.Should().BeEmpty("sin IP el Command siempre fallaría");
        var navegacion = Services.GetRequiredService<BunitNavigationManager>();
        navegacion.History.Should().ContainSingle().Which.Options.ForceLoad.Should().BeTrue(
            "la recarga vuelve a pasar por el prerenderizado, que lee la IP");
    }

    [Fact]
    public async Task Sin_HttpContext_en_cascada_toma_la_IP_del_accesor_y_acepta_sin_recargar()
    {
        var contexto = new DefaultHttpContext();
        contexto.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.30");
        _accesorHttp.HttpContext = contexto;
        var mediador = new MediatorFalso(Condiciones, Encargo);
        var gate = RenderGate(mediador, conContextoHttp: false);

        await MarcarTodoAsync(gate);
        await Boton(gate).ClickAsync();

        mediador.Aceptaciones.Should().ContainSingle().Which.Ip.Should().Be("203.0.113.30",
            "un gate InteractiveServer en el layout no siempre recibe el HttpContext en cascada");
        Services.GetRequiredService<BunitNavigationManager>().History.Should().BeEmpty("con IP no hace falta recargar");
        gate.FindAll("[role=dialog]").Should().BeEmpty();
    }

    [Fact]
    public async Task Si_lo_pendiente_cambio_con_el_modal_abierto_lo_vuelve_a_leer()
    {
        var condicionesNuevas = Condiciones with { Version = "1.1", HashSha256 = new string('c', 64) };
        var mediador = new MediatorFalso(Condiciones, Encargo)
        {
            ResultadoAceptar = Result.Fallo(Error.Crear("AceptacionContractual.VersionNoPublicada", "Versión no vigente.")),
            PendientesTrasFallo = [condicionesNuevas, Encargo],
        };
        var gate = RenderGate(mediador);

        await MarcarTodoAsync(gate);
        await Boton(gate).ClickAsync();

        gate.Find(".alerta-formulario").TextContent.Should().Be("Versión no vigente.");
        gate.FindAll(".documento-contractual-pendiente a").Select(a => a.GetAttribute("href")).Should().Equal(
            "/legal/contrato/Condiciones/1.1", "/legal/contrato/Encargo/2.1");
        gate.FindAll("input[type=checkbox]").Should().OnlyContain(c => !c.HasAttribute("checked"),
            "la lista nueva se vuelve a aceptar entera");
        Boton(gate).HasAttribute("disabled").Should().BeTrue();
    }

    private static IElement Boton(IRenderedComponent<AceptacionContractualGate> gate) =>
        gate.FindAll("button").Single(b => b.TextContent.Trim() == "Aceptar y continuar");

    private static IElement Casilla(IRenderedComponent<AceptacionContractualGate> gate, string documento) =>
        gate.Find($".documento-contractual-pendiente[data-documento='{documento}'] input[type=checkbox]");

    [Fact]
    public void Con_el_catalogo_vacio_no_bloquea_a_nadie()
    {
        var mediador = new MediatorFalso();

        var gate = RenderGate(mediador);

        mediador.Consultas.Should().Be(1);
        gate.FindAll("[role=dialog]").Should().BeEmpty("sin documentos publicados no hay nada que aceptar");
        gate.FindAll("input[type=checkbox]").Should().BeEmpty();
    }

    private static IElement BotonReintentar(IRenderedComponent<AceptacionContractualGate> gate) =>
        gate.FindAll("button").Single(b => b.TextContent.Trim() == "Reintentar");

    [Fact]
    public void Si_la_consulta_falla_bloquea_con_un_error_y_no_lo_toma_por_sin_pendientes()
    {
        var mediador = new MediatorFalso(Condiciones, Encargo) { ConsultasQueFallan = 1 };

        var gate = RenderGate(mediador);

        gate.FindAll("[role=dialog]").Should().ContainSingle("sin la consulta no se sabe si falta aceptar");
        gate.Find(".gate-contractual-error").TextContent.Should().Be(
            "Algo ha fallado al comprobar tu cuenta. Vuelve a intentarlo en unos segundos.");
        gate.FindAll("button").Select(b => b.TextContent.Trim()).Should().Equal(["Reintentar"],
            "es bloqueante: no hay forma de cerrarlo sin volver a consultar");
        gate.FindAll(".documento-contractual-pendiente").Should().BeEmpty();
    }

    [Fact]
    public async Task El_reintento_vuelve_a_consultar_y_abre_lo_pendiente()
    {
        var mediador = new MediatorFalso(Condiciones, Encargo) { ConsultasQueFallan = 1 };
        var gate = RenderGate(mediador);

        await BotonReintentar(gate).ClickAsync();

        mediador.Consultas.Should().Be(2);
        gate.FindAll(".gate-contractual-error").Should().BeEmpty();
        gate.FindAll(".documento-contractual-pendiente").Should().HaveCount(2);
    }

    [Fact]
    public async Task El_reintento_sin_pendientes_cierra_el_bloqueo()
    {
        var mediador = new MediatorFalso { ConsultasQueFallan = 1 };
        var gate = RenderGate(mediador);

        await BotonReintentar(gate).ClickAsync();

        mediador.Consultas.Should().Be(2);
        gate.FindAll("[role=dialog]").Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Si_se_cierra_sin_aceptar_aqui_avisa_a_quien_espera(bool porReintento)
    {
        // Mutante: avisar solo tras una aceptación propia.
        var mediador = porReintento
            ? new MediatorFalso { ConsultasQueFallan = 1 }
            : new MediatorFalso(Condiciones, Encargo)
            {
                ResultadoAceptar = Result.Fallo(Error.Crear("AceptacionContractual.YaAceptado", "Ya aceptó otra cuenta.")),
                PendientesTrasFallo = [],
            };
        var ventanas = new VentanasObligatorias(mediador);
        Services.AddSingleton(ventanas);
        var gate = RenderGate(mediador);
        ventanas.HayObligatoria.Should().BeTrue();
        var avisos = 0;
        ventanas.Cambio += () => avisos++;

        if (porReintento)
        {
            await BotonReintentar(gate).ClickAsync();
        }
        else
        {
            await MarcarTodoAsync(gate);
            await Boton(gate).ClickAsync();
        }

        gate.FindAll("[role=dialog]").Should().BeEmpty();
        avisos.Should().Be(1);
        ventanas.HayObligatoria.Should().BeFalse();
    }

    [Fact]
    public async Task Un_reintento_que_vuelve_a_fallar_sigue_bloqueando()
    {
        var mediador = new MediatorFalso { ConsultasQueFallan = 2 };
        var gate = RenderGate(mediador);

        await BotonReintentar(gate).ClickAsync();

        mediador.Consultas.Should().Be(2);
        gate.FindAll(".gate-contractual-error").Should().ContainSingle();
    }

    /// <summary>
    /// El Tenant actual del circuito y su aviso de retirada, como <c>TenantActual</c> sobre la selección: al retirarse,
    /// primero se ve el Tenant de origen y después se avisa.
    /// </summary>
    private sealed class TenantActualFalso(Guid origen, Guid seleccionado) : ITenantActual, IAvisoSeleccionRetirada
    {
        public Guid? TenantId { get; private set; } = seleccionado;
        public int Oyentes => TenantSeleccionadoRetirado?.GetInvocationList().Length ?? 0;
        public event Action<Guid>? TenantSeleccionadoRetirado;

        public void RetirarSeleccion()
        {
            TenantId = origen;
            TenantSeleccionadoRetirado?.Invoke(seleccionado);
        }
    }

    private static readonly Guid TenantA = Guid.Parse("eeeeeeee-0000-0000-0000-0000000000aa");
    private static readonly Guid TenantB = Guid.Parse("eeeeeeee-0000-0000-0000-0000000000bb");

    [Fact]
    public void Al_volver_al_Tenant_propietario_por_retirarse_la_seleccion_vuelve_a_consultar_y_bloquea()
    {
        // Revisión Codex de la PR #2270: el Administrador del Tenant propietario A tiene seleccionado el Tenant B por
        // una Asignación de Operación; en A entra en vigor una versión; la Asignación caduca y la revalidación del
        // circuito retira la selección sin recargar. El gate tiene que enterarse de que ahora el Tenant es A.
        var tenant = new TenantActualFalso(origen: TenantA, seleccionado: TenantB);
        Services.AddSingleton<ITenantActual>(tenant);
        var mediador = new MediatorFalso
        {
            PendientesDelTenantActual = () => tenant.TenantId == TenantA ? [Condiciones, Encargo] : [],
        };
        var gate = RenderGate(mediador);
        gate.FindAll("[role=dialog]").Should().BeEmpty("en B no hay nada que aceptar");

        tenant.RetirarSeleccion();

        gate.WaitForAssertion(() => gate.FindAll(".documento-contractual-pendiente").Should().HaveCount(2));
        mediador.Consultas.Should().Be(2);
    }

    [Fact]
    public async Task La_reconsulta_tras_la_retirada_deja_las_casillas_sin_marcar()
    {
        var tenant = new TenantActualFalso(origen: TenantA, seleccionado: TenantB);
        Services.AddSingleton<ITenantActual>(tenant);
        var mediador = new MediatorFalso
        {
            PendientesDelTenantActual = () => tenant.TenantId == TenantA ? [Condiciones, Encargo] : [Condiciones],
        };
        var gate = RenderGate(mediador);
        await Casilla(gate, "Condiciones").ChangeAsync(true);
        await gate.Find(".campo-facultades input").ChangeAsync(true);

        tenant.RetirarSeleccion();

        gate.WaitForAssertion(() => gate.FindAll(".documento-contractual-pendiente").Should().HaveCount(2));
        Casilla(gate, "Condiciones").HasAttribute("checked").Should().BeFalse("lo marcado era de lo pendiente en otro Tenant");
        gate.Find(".campo-facultades input").HasAttribute("checked").Should().BeFalse();
    }

    [Fact]
    public void Si_la_reconsulta_tras_la_retirada_falla_bloquea_con_el_error()
    {
        var tenant = new TenantActualFalso(origen: TenantA, seleccionado: TenantB);
        Services.AddSingleton<ITenantActual>(tenant);
        var mediador = new MediatorFalso
        {
            PendientesDelTenantActual = () => tenant.TenantId == TenantA
                ? throw new InvalidOperationException("Fallo simulado de la consulta.")
                : [],
        };
        var gate = RenderGate(mediador);
        gate.FindAll("[role=dialog]").Should().BeEmpty();

        tenant.RetirarSeleccion();

        gate.WaitForAssertion(() => gate.FindAll(".gate-contractual-error").Should().ContainSingle());
    }

    [Fact]
    public void Una_consulta_inicial_del_Tenant_retirado_que_llega_tarde_no_pisa_la_reconsulta()
    {
        var tenant = new TenantActualFalso(origen: TenantA, seleccionado: TenantB);
        Services.AddSingleton<ITenantActual>(tenant);
        var deB = new TaskCompletionSource<IReadOnlyList<DocumentoContractualPendienteDto>>();
        var mediador = new MediatorFalso
        {
            SiguienteConsultaEnVuelo = deB,
            PendientesDelTenantActual = () => tenant.TenantId == TenantA ? [Condiciones, Encargo] : [],
        };
        var gate = RenderGate(mediador);

        tenant.RetirarSeleccion();
        gate.WaitForAssertion(() => gate.FindAll(".documento-contractual-pendiente").Should().HaveCount(2));
        var renders = gate.RenderCount;
        deB.SetResult([]);

        gate.WaitForAssertion(() => gate.RenderCount.Should().BeGreaterThan(renders));
        gate.FindAll(".documento-contractual-pendiente").Should().HaveCount(2, "lo leído de B ya no vale");
    }

    [Fact]
    public void Un_reintento_del_Tenant_retirado_que_llega_tarde_no_pisa_la_reconsulta()
    {
        var tenant = new TenantActualFalso(origen: TenantA, seleccionado: TenantB);
        Services.AddSingleton<ITenantActual>(tenant);
        var deB = new TaskCompletionSource<IReadOnlyList<DocumentoContractualPendienteDto>>();
        var mediador = new MediatorFalso
        {
            ConsultasQueFallan = 1,
            PendientesDelTenantActual = () => tenant.TenantId == TenantA ? [Condiciones, Encargo] : [],
        };
        var gate = RenderGate(mediador);
        mediador.SiguienteConsultaEnVuelo = deB;
        // Sin esperar: el reintento queda en vuelo con la consulta de B.
        _ = BotonReintentar(gate).ClickAsync(new MouseEventArgs());

        tenant.RetirarSeleccion();
        gate.WaitForAssertion(() => gate.FindAll(".documento-contractual-pendiente").Should().HaveCount(2));
        var renders = gate.RenderCount;
        deB.SetResult([]);

        gate.WaitForAssertion(() => gate.RenderCount.Should().BeGreaterThan(renders));
        gate.FindAll(".documento-contractual-pendiente").Should().HaveCount(2, "lo leído de B ya no vale");
    }

    [Fact]
    public void Lo_pendiente_del_prerenderizado_con_otro_Tenant_no_se_reutiliza()
    {
        // Revisor-puente sobre d50799d77: una selección retirada entre el prerenderizado y el montaje del circuito no
        // deja aviso que escuchar; lo que dejó el prerenderizado era del Tenant B.
        Services.AddSingleton<ITenantActual>(new TenantActualFalso(origen: TenantA, seleccionado: TenantA));
        var mediador = new MediatorFalso(Condiciones, Encargo);
        Services.AddSingleton<IMediator>(mediador);
        _estadoPersistente.Persist("gate-contractual-estado-v1", new AceptacionContractualGate.EstadoGate(
            Guid.Parse("eeeeeeee-0000-0000-0000-000000000001"), DateTimeOffset.UtcNow, [], "203.0.113.20", TenantB));

        var gate = RenderGate(mediador);

        mediador.Consultas.Should().Be(1);
        gate.FindAll(".documento-contractual-pendiente").Should().HaveCount(2);
    }

    [Fact]
    public void Lo_pendiente_del_prerenderizado_con_el_mismo_Tenant_se_reutiliza()
    {
        Services.AddSingleton<ITenantActual>(new TenantActualFalso(origen: TenantA, seleccionado: TenantA));
        var mediador = new MediatorFalso(Condiciones, Encargo);
        Services.AddSingleton<IMediator>(mediador);
        _estadoPersistente.Persist("gate-contractual-estado-v1", new AceptacionContractualGate.EstadoGate(
            Guid.Parse("eeeeeeee-0000-0000-0000-000000000001"), DateTimeOffset.UtcNow, [], "203.0.113.20", TenantA));

        var gate = RenderGate(mediador);

        mediador.Consultas.Should().Be(0);
        gate.FindAll("[role=dialog]").Should().BeEmpty();
    }

    [Fact]
    public void Al_desmontarse_deja_de_escuchar_la_retirada_de_la_seleccion()
    {
        var tenant = new TenantActualFalso(origen: TenantA, seleccionado: TenantB);
        Services.AddSingleton<ITenantActual>(tenant);
        var gate = RenderGate(new MediatorFalso());
        tenant.Oyentes.Should().Be(1);

        gate.Instance.Dispose();

        tenant.Oyentes.Should().Be(0);
    }

    [Fact]
    public void Pinta_una_casilla_por_documento_sin_premarcar_y_el_boton_deshabilitado()
    {
        var gate = RenderGate(new MediatorFalso(Condiciones, Encargo));

        gate.Find("h2").TextContent.Should().Be("Documentos contractuales pendientes");
        var documentos = gate.FindAll(".documento-contractual-pendiente");
        documentos.Select(d => d.QuerySelector("label")!.TextContent.Trim()).Should().Equal(
            "He leído y acepto Condiciones generales de prueba (versión 1.0).",
            "He leído y acepto Contrato de encargo de prueba (versión 2.1).");
        documentos.Select(d => d.QuerySelector("a")!.GetAttribute("href")).Should().Equal(
            "/legal/contrato/Condiciones/1.0", "/legal/contrato/Encargo/2.1");
        gate.Find(".campo-facultades").TextContent.Trim().Should().Be(
            "Declaro que tengo facultades para aceptar estos documentos en nombre de mi organización.");

        gate.FindAll("input[type=checkbox]").Should().HaveCount(3).And.OnlyContain(c => !c.HasAttribute("checked"),
            "ninguna casilla puede venir marcada");
        Boton(gate).HasAttribute("disabled").Should().BeTrue();
    }

    [Theory]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    public async Task El_boton_sigue_deshabilitado_mientras_falte_una_casilla(bool condiciones, bool encargo, bool facultades)
    {
        var gate = RenderGate(new MediatorFalso(Condiciones, Encargo));

        if (condiciones) await Casilla(gate, "Condiciones").ChangeAsync(true);
        if (encargo) await Casilla(gate, "Encargo").ChangeAsync(true);
        if (facultades) await gate.Find(".campo-facultades input").ChangeAsync(true);

        Boton(gate).HasAttribute("disabled").Should().BeTrue();
    }

    [Fact]
    public async Task Con_todo_marcado_acepta_los_documentos_mostrados_con_la_IP_y_se_cierra()
    {
        var mediador = new MediatorFalso(Condiciones, Encargo);
        var gate = RenderGate(mediador);

        await Casilla(gate, "Condiciones").ChangeAsync(true);
        await Casilla(gate, "Encargo").ChangeAsync(true);
        await gate.Find(".campo-facultades input").ChangeAsync(true);
        Boton(gate).HasAttribute("disabled").Should().BeFalse();
        await Boton(gate).ClickAsync();

        var comando = mediador.Aceptaciones.Should().ContainSingle().Subject;
        comando.DeclaraFacultades.Should().BeTrue();
        comando.Ip.Should().Be("203.0.113.20", "la IP del contexto HTTP, sin el prefijo IPv4 en IPv6");
        comando.Documentos.Should().Equal(
            new DocumentoContractualAceptado("Condiciones", "1.0", Condiciones.HashSha256),
            new DocumentoContractualAceptado("Encargo", "2.1", Encargo.HashSha256));
        gate.FindAll("[role=dialog]").Should().BeEmpty();
    }

    [Fact]
    public async Task Si_aceptar_falla_sigue_bloqueado_y_muestra_el_error()
    {
        var mediador = new MediatorFalso(Condiciones, Encargo)
        {
            ResultadoAceptar = Result.Fallo(Error.Crear("AceptacionContractual.Prueba", "Mensaje de error de prueba.")),
        };
        var gate = RenderGate(mediador);

        await Casilla(gate, "Condiciones").ChangeAsync(true);
        await Casilla(gate, "Encargo").ChangeAsync(true);
        await gate.Find(".campo-facultades input").ChangeAsync(true);
        await Boton(gate).ClickAsync();

        gate.Find(".alerta-formulario").TextContent.Should().Be("Mensaje de error de prueba.");
        gate.FindAll("[role=dialog]").Should().ContainSingle();
    }

    [Fact]
    public async Task El_modal_no_se_cierra_sin_aceptar()
    {
        var gate = RenderGate(new MediatorFalso(Condiciones, Encargo));

        gate.FindAll(".modal-cerrar").Should().BeEmpty();
        await gate.Find(".modal-superposicion").ClickAsync();
        await gate.Find("[role=dialog]").KeyDownAsync("Escape");

        gate.FindAll("[role=dialog]").Should().ContainSingle();
    }
}
