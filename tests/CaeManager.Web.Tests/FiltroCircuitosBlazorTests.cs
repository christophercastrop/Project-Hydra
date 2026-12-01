using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using CaeManager.Application.Common;
using CaeManager.Web.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
using HubDeBlazor = Microsoft.AspNetCore.Components.Server.ComponentHub;

namespace CaeManager.Web.Tests;

/// <summary>
/// <see cref="FiltroCircuitosBlazor"/> con el tope de <see cref="AdmisionDelCircuito"/>. El hub se simula como en
/// ASP.NET Core 10.0.15: <c>StartCircuit</c>/<c>ResumeCircuit</c> crean un scope (el circuito), le instalan el principal
/// de la conexión (<c>SetCircuitUser</c>) y devuelven el secreto; <c>ConnectCircuit</c> traspasa el transporte, instala
/// el principal y envía los renders pendientes. Lo que el test observa de la simulación es si el hub llegó a invocarse.
/// Salvo que el test lo haga, la simulación no desecha ningún scope: es lo que pasa cuando el framework retira un
/// circuito reanudado sin <c>DisposeAsync</c>, y entonces lo desecha el filtro.
/// </summary>
public sealed class FiltroCircuitosBlazorTests : IDisposable
{
    private const int Tope = 2;
    private static readonly TimeSpan Retencion = TimeSpan.FromMinutes(3);
    private static readonly Guid UsuarioA = Guid.Parse("0f0f0f0f-0000-0000-0000-00000000000a");
    private static readonly Guid UsuarioB = Guid.Parse("0f0f0f0f-0000-0000-0000-00000000000b");

    private readonly ServiceProvider _raiz;
    private readonly RegistroCircuitosPorUsuario _registro = new();
    private readonly RelojManual _reloj = new();
    private readonly FiltroCircuitosBlazor _filtro;
    private readonly Dictionary<string, IServiceScope> _circuitos = new(StringComparer.Ordinal);
    private readonly List<string> _traspasos = [];

    public FiltroCircuitosBlazorTests()
    {
        var servicios = new ServiceCollection();
        servicios.AddLogging();
        servicios.AddHttpContextAccessor();
        servicios.AddSingleton(_registro);
        servicios.Configure<OpcionesLimiteCircuitos>(o => o.CircuitosPorUsuario = Tope);
        servicios.AddScoped<AdmisionDelCircuito>();
        servicios.AddScoped<AuthenticationStateProvider, ProveedorAutenticacionRevalidada>();
        servicios.AddScoped<PuertaAccesoDatos>();
        _raiz = servicios.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        _filtro = new FiltroCircuitosBlazor(
            Options.Create(new CircuitOptions { DisconnectedCircuitRetentionPeriod = Retencion }),
            NullLogger<FiltroCircuitosBlazor>.Instance, _reloj);
    }

    [Fact]
    public async Task Un_ResumeCircuit_que_se_desconecta_antes_de_UpdateRootComponents_devuelve_el_hueco_al_vencer_la_retencion()
    {
        // Codex r2, hallazgo 1: el framework lo expulsa sin DisposeAsync, así que ni el scope ni los handlers liberan.
        var conexion = Conexion(UsuarioA);
        var secreto = await NacerAdmitido(conexion, "ResumeCircuit");
        _registro.Abiertos(Clave(UsuarioA)).Should().Be(1);

        await Desconectar(conexion);
        _reloj.Avanzar(Retencion);
        _registro.Abiertos(Clave(UsuarioA)).Should().Be(1, "mientras puede reconectarse, sigue contado");

        _reloj.Avanzar(FiltroCircuitosBlazor.MargenTrasLaRetencion);
        _registro.Abiertos(Clave(UsuarioA)).Should().Be(0, "fuera del registro del framework, el hueco vuelve aunque el framework no desechara el scope");

        (await Reconectar(Conexion(UsuarioA), secreto)).Should().Be(false);
        _traspasos.Should().BeEmpty("vencido, su secreto ya no recupera el circuito sin contarlo");

        // Segunda opinión r3, MEDIA B: sin desecharlo, el scope seguiría vivo con el bucle de revalidación contra la base.
        var resolver = () => _circuitos[secreto].ServiceProvider.GetRequiredService<AuthenticationStateProvider>();
        resolver.Should().Throw<ObjectDisposedException>("el filtro desecha el scope que el framework no desechó");
    }

    [Fact]
    public async Task Desechado_el_circuito_ni_el_mapa_ni_el_vencimiento_programado_retienen_su_scope()
    {
        // Segunda opinión r3, MEDIA A: el mapa guardaba la admisión, y con ella el scope, el CircuitHost y el renderer,
        // hasta el vencimiento. El vencimiento de la conexión cerrada sigue programado en el reloj al recoger.
        // La conexión cerrada sigue viva al recoger, con el vínculo en sus Items: tampoco puede retener el scope.
        var (referencia, conexion) = await NacerDesconectarYDesechar();

        (await Recogido(referencia)).Should().BeTrue("el filtro solo guarda el hueco y una referencia débil al scope");
        GC.KeepAlive(conexion);
        _reloj.Avanzar(Retencion + FiltroCircuitosBlazor.MargenTrasLaRetencion);
        _registro.Abiertos(Clave(UsuarioA)).Should().Be(0);
    }

    [Fact]
    public async Task Los_vencimientos_se_programan_sin_el_ExecutionContext_de_la_conexion()
    {
        // Un temporizador que captura el ExecutionContext retiene el HttpContext de la conexión hasta que vence.
        var conexion = Conexion(UsuarioA);
        await NacerAdmitido(conexion);
        await Desconectar(conexion);
        await NacerAdmitido(new ConexionDePrueba(conexion.User!, abortada: true));

        _reloj.FlujoSuprimidoAlProgramar.Should().HaveCount(2).And.OnlyContain(suprimido => suprimido);
    }

    [Fact]
    public async Task Al_desecharse_el_circuito_su_secreto_deja_de_valer_sin_esperar_al_vencimiento()
    {
        // Segunda opinión r3, MEDIA A (2): la entrada salía del mapa solo al vencer u olvidarse.
        var secreto = await NacerAdmitido(Conexion(UsuarioA));

        _circuitos[secreto].Dispose();

        (await Reconectar(Conexion(UsuarioA), secreto)).Should().Be(false);
        _traspasos.Should().BeEmpty("el circuito desechado ya no está en el mapa del filtro");
        _registro.Abiertos(Clave(UsuarioA)).Should().Be(0);
    }

    [Fact]
    public async Task Al_cerrarse_el_circuito_sale_del_mapa_y_el_vencimiento_no_desecha_lo_que_desecha_el_framework()
    {
        var conexion = Conexion(UsuarioA);
        var secreto = await NacerAdmitido(conexion);
        var circuito = _circuitos[secreto];

        // OnCircuitClosedAsync corre dentro de CircuitHost.DisposeAsync, antes de que el framework deseche el scope.
        await new LiberacionDelCupoAlCerrarCircuito(circuito.ServiceProvider.GetRequiredService<AdmisionDelCircuito>())
            .OnCircuitClosedAsync(null!, CancellationToken.None);

        (await Reconectar(Conexion(UsuarioA), secreto)).Should().Be(false);
        _traspasos.Should().BeEmpty();
        await Desconectar(conexion);
        _reloj.Avanzar(Retencion + FiltroCircuitosBlazor.MargenTrasLaRetencion);
        _registro.Abiertos(Clave(UsuarioA)).Should().Be(0);
        var resolver = () => circuito.ServiceProvider.GetRequiredService<AuthenticationStateProvider>();
        resolver.Should().NotThrow("el hueco lo devolvió el framework, que es quien desecha ese scope");
    }

    [Fact]
    public async Task Al_vencer_espera_a_la_operacion_de_datos_en_vuelo_antes_de_desechar_el_scope()
    {
        // Revisión puente de la 4.ª ronda: con el renderer vivo (pausa fallida), un componente puede estar consultando
        // con el DbContext del circuito. Mismo orden que LiberacionDeAccesoADatosAlCerrarCircuito.
        var conexion = Conexion(UsuarioA);
        var secreto = await NacerAdmitido(conexion, "ResumeCircuit");
        var circuito = _circuitos[secreto];
        var puerta = circuito.ServiceProvider.GetRequiredService<PuertaAccesoDatos>();
        var soltar = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var enVuelo = puerta.EjecutarAsync(() => soltar.Task);

        await Desconectar(conexion);
        _reloj.Avanzar(Retencion + FiltroCircuitosBlazor.MargenTrasLaRetencion);

        _registro.Abiertos(Clave(UsuarioA)).Should().Be(0);
        puerta.Cerrada.Should().BeTrue("ninguna operación nueva entra mientras se espera a la que está en vuelo");
        var resolver = () => circuito.ServiceProvider.GetRequiredService<AuthenticationStateProvider>();
        resolver.Should().NotThrow("el scope no se desecha con la operación todavía en vuelo");

        soltar.SetResult();
        await enVuelo;
        (await Desechado(circuito)).Should().BeTrue("terminada la operación, el filtro desecha el scope");
    }

    [Fact]
    public async Task ConnectCircuit_con_la_cookie_de_otro_Actor_real_se_rechaza_antes_de_traspasar_el_transporte()
    {
        // Codex r2, hallazgo 2: si el hub llega a invocarse, SendPendingBatches envía a B los renders pendientes de A.
        var secretoDeA = await NacerAdmitido(Conexion(UsuarioA));

        (await Reconectar(Conexion(UsuarioB), secretoDeA)).Should().Be(false);
        (await Reconectar(ConexionSinSesion(), secretoDeA)).Should().Be(false);

        _traspasos.Should().BeEmpty("el hub de Blazor no llega a ver la reconexión");
        _registro.Abiertos(Clave(UsuarioA)).Should().Be(1);
        _registro.Abiertos(Clave(UsuarioB)).Should().Be(0);
        var proveedor = (ISesionDeCircuitoInvalidable)_circuitos[secretoDeA].ServiceProvider.GetRequiredService<AuthenticationStateProvider>();
        proveedor.SesionInvalidada.Should().BeFalse("el circuito de A sigue intacto para A");
    }

    [Fact]
    public async Task Un_circuito_nacido_sin_sesion_no_lo_toma_una_conexion_con_sesion()
    {
        var secreto = await NacerAdmitido(ConexionSinSesion());

        (await Reconectar(Conexion(UsuarioA), secreto)).Should().Be(false);

        _traspasos.Should().BeEmpty();
    }

    [Fact]
    public async Task Una_conexion_con_circuito_no_puede_conectarse_a_otro_y_ningun_circuito_queda_huerfano()
    {
        // Codex r2, hallazgo 3: S1 con C1 que se conecta a C0 dejaba C1 en ConnectedCircuits sin conexión, contado siempre.
        var s0 = Conexion(UsuarioA);
        var s1 = Conexion(UsuarioA);
        var c0 = await NacerAdmitido(s0);
        await Nacer(s1);

        (await Reconectar(s1, c0)).Should().Be(false);
        _traspasos.Should().BeEmpty("la conexión ya tiene su circuito: no se sustituye");

        await Desconectar(s0);
        await Desconectar(s1);
        _reloj.Avanzar(Retencion + FiltroCircuitosBlazor.MargenTrasLaRetencion);
        _registro.Abiertos(Clave(UsuarioA)).Should().Be(0, "cada circuito se fue con su conexión: ninguno queda contado");
    }

    [Fact]
    public async Task Reconectar_con_el_mismo_Actor_real_pasa_y_el_cierre_tardio_de_la_conexion_antigua_no_libera()
    {
        var antigua = Conexion(UsuarioA);
        var secreto = await NacerAdmitido(antigua);
        var nueva = Conexion(UsuarioA);

        (await Reconectar(nueva, secreto)).Should().Be(true);
        _traspasos.Should().ContainSingle();

        // El cierre de la conexión antigua llega después de la reconexión (CircuitRegistry.DisconnectCore lo ignora).
        await Desconectar(antigua);
        _reloj.Avanzar(Retencion + FiltroCircuitosBlazor.MargenTrasLaRetencion);
        _registro.Abiertos(Clave(UsuarioA)).Should().Be(1, "el circuito sigue vivo en la conexión nueva");

        await Desconectar(nueva);
        _reloj.Avanzar(Retencion + FiltroCircuitosBlazor.MargenTrasLaRetencion);
        _registro.Abiertos(Clave(UsuarioA)).Should().Be(0);
    }

    [Fact]
    public async Task Una_reconexion_en_curso_aplaza_la_devolucion_del_hueco()
    {
        var conexion = Conexion(UsuarioA);
        var secreto = await NacerAdmitido(conexion);
        await Desconectar(conexion);
        var respuestaDelHub = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);

        var reconexion = _filtro.InvokeMethodAsync(
            Invocacion(Conexion(UsuarioA), "ConnectCircuit", secreto), _ => new ValueTask<object?>(respuestaDelHub.Task));
        _reloj.Avanzar(Retencion + FiltroCircuitosBlazor.MargenTrasLaRetencion);
        _registro.Abiertos(Clave(UsuarioA)).Should().Be(1, "el hub aún puede devolver el circuito a la conexión nueva");

        respuestaDelHub.SetResult(false);
        (await reconexion).Should().Be(false);
        _reloj.Avanzar(Retencion + FiltroCircuitosBlazor.MargenTrasLaRetencion);
        _registro.Abiertos(Clave(UsuarioA)).Should().Be(0);
    }

    [Fact]
    public async Task Desechar_el_circuito_y_vencer_la_retencion_devuelven_un_solo_hueco()
    {
        var conexion = Conexion(UsuarioA);
        var secreto = await NacerAdmitido(conexion);
        await Nacer(Conexion(UsuarioA));

        _circuitos[secreto].Dispose();
        await Desconectar(conexion);
        _reloj.Avanzar(Retencion + FiltroCircuitosBlazor.MargenTrasLaRetencion);

        _registro.Abiertos(Clave(UsuarioA)).Should().Be(1, "el otro circuito sigue contado");
    }

    [Fact]
    public async Task Un_StartCircuit_rechazado_por_el_tope_no_queda_conocido_ni_contado()
    {
        await Nacer(Conexion(UsuarioA));
        await Nacer(Conexion(UsuarioA));
        var rechazada = Conexion(UsuarioA);

        (await Nacer(rechazada)).Should().BeNull();

        _registro.Abiertos(Clave(UsuarioA)).Should().Be(Tope);
        await Desconectar(rechazada);
        _reloj.Avanzar(Retencion + FiltroCircuitosBlazor.MargenTrasLaRetencion);
        _registro.Abiertos(Clave(UsuarioA)).Should().Be(Tope, "el rechazado no devuelve un hueco que no ocupó");
    }

    [Fact]
    public async Task Un_circuito_que_nace_en_una_conexion_ya_cerrandose_tambien_devuelve_el_hueco()
    {
        // OnDisconnectedAsync pudo correr antes de que el filtro ligara el circuito a la conexión.
        var principal = Conexion(UsuarioA).User!;
        await NacerAdmitido(new ConexionDePrueba(principal, abortada: true));

        _reloj.Avanzar(Retencion + FiltroCircuitosBlazor.MargenTrasLaRetencion);

        _registro.Abiertos(Clave(UsuarioA)).Should().Be(0);
    }

    [Fact]
    public async Task Un_segundo_circuito_en_la_misma_conexion_no_deja_el_primero_contado_para_siempre()
    {
        // Tras PauseCircuit (o el fin del circuito) el hub ya desechó el circuito y la conexión puede abrir otro. Aquí el
        // scope del primero no se desecha: el filtro no espera a ese desechado ni al vencimiento de la retención.
        var conexion = Conexion(UsuarioA);
        var primero = await NacerAdmitido(conexion);
        await NacerAdmitido(conexion, "ResumeCircuit");

        (await Reconectar(Conexion(UsuarioA), primero)).Should().Be(false, "fuera del mapa, su secreto ya no vale");
        _traspasos.Should().BeEmpty();
        _registro.Abiertos(Clave(UsuarioA)).Should().Be(1, "el primero no puede volver: su hueco vuelve al nacer el segundo");

        _circuitos[primero].Dispose();
        _registro.Abiertos(Clave(UsuarioA)).Should().Be(1, "el desechado tardío del primero no devuelve un segundo hueco");
    }

    [Fact]
    public async Task Un_nacimiento_admitido_que_no_devuelve_secreto_devuelve_el_hueco()
    {
        var conexion = Conexion(UsuarioA);

        var resultado = await _filtro.InvokeMethodAsync(Invocacion(conexion, "StartCircuit"), _ =>
        {
            // El principal se instaló (y admitió), pero el hub no llegó a registrar el circuito ni a dar su secreto.
            var circuito = _raiz.CreateScope();
            _circuitos["sin-secreto"] = circuito;
            Instalar(circuito, conexion.User!);
            return new ValueTask<object?>((object?)null);
        });

        resultado.Should().BeNull();
        _registro.Abiertos(Clave(UsuarioA)).Should().Be(0, "sin circuito al que volver, el hueco no se queda ocupado");
    }

    [Fact]
    public async Task Un_secreto_que_el_filtro_no_emitio_no_llega_al_hub()
    {
        (await Reconectar(Conexion(UsuarioA), "secreto-de-otro-proceso")).Should().Be(false);

        _traspasos.Should().BeEmpty();
    }

    [Fact]
    public async Task Otro_hub_no_pasa_por_el_filtro()
    {
        var invocado = false;
        var contexto = new HubInvocationContext(Conexion(UsuarioB), _raiz, new OtroHub(),
            typeof(OtroHub).GetMethod(nameof(OtroHub.ConnectCircuit))!, ["desconocido"]);

        await _filtro.InvokeMethodAsync(contexto, _ =>
        {
            invocado = true;
            return new ValueTask<object?>(true);
        });

        invocado.Should().BeTrue();
    }

    [Fact]
    public void El_nombre_del_hub_de_Blazor_es_el_del_framework()
    {
        // Solo una comprobación del nombre que usa el filtro; el filtro no usa reflexión.
        var tipo = typeof(CircuitOptions).Assembly.GetType(FiltroCircuitosBlazor.NombreDelHubDeBlazor);

        tipo.Should().NotBeNull("si el framework lo renombra, el filtro dejaría de actuar sin fallar");
        tipo!.IsSubclassOf(typeof(Hub)).Should().BeTrue();
    }

    public void Dispose()
    {
        foreach (var circuito in _circuitos.Values)
            circuito.Dispose();
        _raiz.Dispose();
    }

    /// <summary>
    /// Nace un circuito, cierra su conexión (el vencimiento queda programado) y lo desecha como el framework. Aparte y sin
    /// inlining para que ninguna variable local del test siga apuntando al scope al recoger.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private async Task<(WeakReference Scope, ConexionDePrueba Conexion)> NacerDesconectarYDesechar()
    {
        var conexion = Conexion(UsuarioA);
        var secreto = await NacerAdmitido(conexion);
        await Desconectar(conexion);
        _circuitos.Remove(secreto, out var circuito);
        var referencia = new WeakReference(circuito!.ServiceProvider);
        circuito.Dispose();
        return (referencia, conexion);
    }

    /// <summary>Recoge hasta que el objeto desaparece o se agotan los intentos (el bucle de revalidación cancelado termina en el grupo de hilos).</summary>
    private static async Task<bool> Recogido(WeakReference referencia)
    {
        for (var intento = 0; intento < 20 && referencia.IsAlive; intento++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            if (referencia.IsAlive)
                await Task.Delay(TimeSpan.FromMilliseconds(50));
        }

        return !referencia.IsAlive;
    }

    /// <summary>Espera, con tope, a que el scope quede desechado (el filtro lo desecha en una continuación).</summary>
    private static async Task<bool> Desechado(IServiceScope circuito)
    {
        for (var intento = 0; intento < 100; intento++)
        {
            try
            {
                circuito.ServiceProvider.GetRequiredService<AuthenticationStateProvider>();
            }
            catch (ObjectDisposedException)
            {
                return true;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(20));
        }

        return false;
    }

    /// <summary><see cref="Nacer"/> de un circuito que el tope admite: devuelve su secreto.</summary>
    private async Task<string> NacerAdmitido(ConexionDePrueba conexion, string metodo = "StartCircuit")
    {
        var secreto = await Nacer(conexion, metodo);
        secreto.Should().NotBeNull();
        return secreto!;
    }

    /// <summary>Simula <c>StartCircuit</c> o <c>ResumeCircuit</c>: devuelve el secreto, o nulo si el nacimiento lanza.</summary>
    private async Task<string?> Nacer(ConexionDePrueba conexion, string metodo = "StartCircuit")
    {
        var resultado = await _filtro.InvokeMethodAsync(Invocacion(conexion, metodo), _ =>
        {
            var circuito = _raiz.CreateScope();
            try
            {
                Instalar(circuito, conexion.User!);
            }
            catch (LimiteCircuitosExcedidoException)
            {
                // StartCircuit captura la excepción, aborta la conexión y devuelve nulo sin registrar el circuito.
                circuito.Dispose();
                return new ValueTask<object?>((object?)null);
            }

            var secreto = Guid.NewGuid().ToString("N");
            _circuitos[secreto] = circuito;
            return new ValueTask<object?>(secreto);
        });
        return (string?)resultado;
    }

    /// <summary>Simula <c>ConnectCircuit</c>: traspasa el transporte, instala el principal y envía lo pendiente.</summary>
    private async Task<object?> Reconectar(ConexionDePrueba conexion, string secreto) =>
        await _filtro.InvokeMethodAsync(Invocacion(conexion, "ConnectCircuit", secreto), _ =>
        {
            if (!_circuitos.TryGetValue(secreto, out var circuito))
                return new ValueTask<object?>(false);

            _traspasos.Add(secreto);
            Instalar(circuito, conexion.User!);
            return new ValueTask<object?>(true);
        });

    private Task Desconectar(ConexionDePrueba conexion) =>
        _filtro.OnDisconnectedAsync(new HubLifetimeContext(conexion, _raiz, new HubDeBlazor()), null, (_, _) => Task.CompletedTask);

    private HubInvocationContext Invocacion(ConexionDePrueba conexion, string metodo, params object?[] argumentos) =>
        new(conexion, _raiz, new HubDeBlazor(), typeof(HubDeBlazor).GetMethod(metodo)!, argumentos);

    private static void Instalar(IServiceScope circuito, ClaimsPrincipal principal) =>
        ((IHostEnvironmentAuthenticationStateProvider)circuito.ServiceProvider.GetRequiredService<AuthenticationStateProvider>())
            .SetAuthenticationState(Task.FromResult(new AuthenticationState(principal)));

    private static string Clave(Guid usuario) => usuario.ToString("N");

    private static ConexionDePrueba Conexion(Guid usuario) =>
        new(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, usuario.ToString())], "Identity.Application")));

    private static ConexionDePrueba ConexionSinSesion() => new(new ClaimsPrincipal(new ClaimsIdentity()));

    private sealed class ConexionDePrueba(ClaimsPrincipal usuario, bool abortada = false) : HubCallerContext
    {
        public override string ConnectionId { get; } = Guid.NewGuid().ToString("N");
        public override string? UserIdentifier => null;
        public override ClaimsPrincipal? User => usuario;
        public override IDictionary<object, object?> Items { get; } = new Dictionary<object, object?>();
        public override IFeatureCollection Features { get; } = new FeatureCollection();
        public override CancellationToken ConnectionAborted => abortada ? new CancellationToken(true) : CancellationToken.None;
        public override void Abort() { }
    }

    private sealed class OtroHub : Hub
    {
        public bool ConnectCircuit(string secreto) => secreto.Length > 0;
    }

    /// <summary>Reloj que solo avanza a mano y dispara los temporizadores vencidos.</summary>
    private sealed class RelojManual : TimeProvider
    {
        private readonly List<Temporizador> _temporizadores = [];
        private DateTimeOffset _ahora = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _ahora;

        /// <summary>Por cada temporizador, si quien lo programó tenía suprimido el flujo del ExecutionContext.</summary>
        public List<bool> FlujoSuprimidoAlProgramar { get; } = [];

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            FlujoSuprimidoAlProgramar.Add(ExecutionContext.IsFlowSuppressed());
            var temporizador = new Temporizador(callback, state, _ahora + dueTime);
            _temporizadores.Add(temporizador);
            return temporizador;
        }

        public void Avanzar(TimeSpan tiempo)
        {
            _ahora += tiempo;
            while (_temporizadores.FirstOrDefault(t => !t.Anulado && t.Vence <= _ahora) is { } vencido)
            {
                vencido.Anulado = true;
                vencido.Disparar();
            }
        }

        private sealed class Temporizador(TimerCallback callback, object? state, DateTimeOffset vence) : ITimer
        {
            public DateTimeOffset Vence { get; } = vence;
            public bool Anulado { get; set; }

            public void Disparar() => callback(state);

            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();

            public void Dispose() => Anulado = true;

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
