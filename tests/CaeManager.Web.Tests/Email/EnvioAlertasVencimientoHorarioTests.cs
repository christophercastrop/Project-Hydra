using CaeManager.Application.Common;
using CaeManager.Application.Configuracion;
using CaeManager.Domain.Common;
using CaeManager.Domain.Configuracion;
using CaeManager.Infrastructure.Alertas;
using CaeManager.Infrastructure.Configuracion;
using CaeManager.Infrastructure.Coordinacion;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace CaeManager.Web.Tests.Email;

/// <summary>
/// El resumen de vencimientos sale a las 7:00 de Madrid, o al arrancar ese mismo día, y lo que falla se reintenta el mismo día
/// solo a quien no lo recibió. Se recorren el paso y la espera del bucle con un reloj simulado, y una prueba arranca el servicio; el cálculo de alertas, el
/// directorio y el correo son dobles.
/// </summary>
public sealed class EnvioAlertasVencimientoHorarioTests : IDisposable
{
    private const string Ana = "ana@example.test";
    private const string Berta = "berta@example.test";

    // 24 de diciembre de 2026 en Madrid, UTC+1.
    private static readonly DateTimeOffset LasSiete = Utc("2026-12-24T06:00:00Z");
    private static readonly DateTimeOffset LasSieteDelDiaSiguiente = LasSiete.AddDays(1);

    private readonly Guid _tenant = Guid.NewGuid();
    private readonly Entorno _entorno = new();
    private readonly ServiceProvider _servicios;

    public EnvioAlertasVencimientoHorarioTests()
    {
        _entorno.Destinatarios[_tenant] = [Ana, Berta];
        _servicios = new ServiceCollection()
            .AddSingleton<IRegistroAutomatizacionesService>(_entorno)
            .AddSingleton<IEstadoAutomatizacionRepository>(_entorno)
            .BuildServiceProvider();
    }

    public void Dispose() => _servicios.Dispose();

    [Fact]
    public async Task Antes_de_las_siete_no_envia_y_a_las_siete_envia_una_vez()
    {
        var servicio = Arrancar("2026-12-23T23:30:00Z"); // 00:30 en Madrid.

        await CorrerHastaAsync(servicio, LasSiete.AddSeconds(-1));
        _entorno.Envios.Should().BeEmpty();

        await CorrerHastaAsync(servicio, LasSieteDelDiaSiguiente.AddSeconds(-1));
        _entorno.Envios.Should().Equal((LasSiete, Ana), (LasSiete, Berta));
        _entorno.Estado(_tenant).UltimoResultadoExitoso.Should().BeTrue();

        await CorrerHastaAsync(servicio, LasSieteDelDiaSiguiente);
        _entorno.Envios.Skip(2).Should().Equal((LasSieteDelDiaSiguiente, Ana), (LasSieteDelDiaSiguiente, Berta));
    }

    [Fact]
    public async Task Un_arranque_a_las_diez_envia_al_arrancar_y_vuelve_a_las_siete_del_dia_siguiente()
    {
        var servicio = Arrancar("2026-12-24T09:00:00Z");

        await CorrerHastaAsync(servicio, LasSieteDelDiaSiguiente);

        _entorno.EnviosA(Ana).Should().Equal(Utc("2026-12-24T09:00:00Z"), LasSieteDelDiaSiguiente);
    }

    [Fact]
    public async Task Un_arranque_con_el_envio_de_hoy_ya_correcto_no_lo_repite()
    {
        _entorno.Estado(_tenant).RegistrarEjecucion(LasSiete.UtcDateTime, true);
        var servicio = Arrancar("2026-12-24T09:00:00Z");

        await CorrerHastaAsync(servicio, LasSieteDelDiaSiguiente.AddSeconds(-1));
        _entorno.Envios.Should().BeEmpty();

        await CorrerHastaAsync(servicio, LasSieteDelDiaSiguiente);
        _entorno.EnviosA(Ana).Should().Equal(LasSieteDelDiaSiguiente);
    }

    [Fact]
    public async Task Si_cambia_el_dia_durante_la_reserva_no_envia_el_resumen_anterior_y_registra_el_ciclo_incompleto()
    {
        var servicio = Arrancar("2026-12-24T22:59:59Z");
        _entorno.Registro.AlReservar = () => _entorno.Reloj.Instante = Utc("2026-12-24T23:00:00Z");
        await servicio.EnviarLoQueTocaAsync(default);
        _entorno.Envios.Should().BeEmpty();
        _entorno.Estado(_tenant).UltimoResultadoExitoso.Should().BeFalse();

        _entorno.Registro.AlReservar = null;
        await CorrerHastaAsync(servicio, LasSieteDelDiaSiguiente);
        _entorno.Envios.Should().Equal((LasSieteDelDiaSiguiente, Ana), (LasSieteDelDiaSiguiente, Berta));
    }

    [Fact]
    public async Task Si_cambia_el_dia_entre_dos_destinatarios_el_ciclo_no_figura_como_exitoso()
    {
        var servicio = Arrancar("2026-12-24T22:59:59Z");
        _entorno.Registro.AlFinalizar = () => _entorno.Reloj.Instante = Utc("2026-12-24T23:00:00Z");
        await servicio.EnviarLoQueTocaAsync(default);
        _entorno.Envios.Select(e => e.Correo).Should().Equal(Ana);
        _entorno.Estado(_tenant).UltimoResultadoExitoso.Should().BeFalse();
    }

    [Fact]
    public async Task Un_cierre_tras_medianoche_no_sustituye_al_resumen_de_las_siete()
    {
        _entorno.Estado(_tenant).RegistrarEjecucion(LasSiete.AddHours(-6).UtcDateTime, true);
        var servicio = Arrancar("2026-12-24T02:00:00Z");

        await CorrerHastaAsync(servicio, LasSiete);

        _entorno.Envios.Should().Equal((LasSiete, Ana), (LasSiete, Berta));
    }

    [Theory]
    [InlineData("2026-10-23T12:00:00Z", "2026-10-24T05:00:00Z", "2026-10-25T06:00:00Z", "2026-10-26T06:00:00Z")]
    [InlineData("2027-03-26T12:00:00Z", "2027-03-27T06:00:00Z", "2027-03-28T05:00:00Z", "2027-03-29T05:00:00Z")]
    public async Task En_los_cambios_de_hora_sigue_saliendo_a_las_siete_de_Madrid(
        string arranque, string vispera, string diaDelCambio, string diaSiguiente)
    {
        var servicio = Arrancar(arranque);

        await CorrerHastaAsync(servicio, Utc(diaSiguiente));

        _entorno.EnviosA(Ana).Should().Equal(Utc(arranque), Utc(vispera), Utc(diaDelCambio), Utc(diaSiguiente));
    }

    [Fact]
    public async Task El_reintento_va_solo_a_quien_no_lo_recibio_y_deja_la_ejecucion_como_correcta()
    {
        _entorno.Rechazados.Add(Berta);
        var servicio = Arrancar("2026-12-24T05:00:00Z");
        await CorrerHastaAsync(servicio, LasSiete);
        _entorno.Estado(_tenant).UltimoResultadoExitoso.Should().BeFalse();

        _entorno.Rechazados.Clear();
        await CorrerHastaAsync(servicio, LasSieteDelDiaSiguiente.AddSeconds(-1));

        _entorno.Envios.Should().Equal((LasSiete, Ana), (LasSiete, Berta), (LasSiete.AddMinutes(15), Berta));
        _entorno.Estado(_tenant).UltimoResultadoExitoso.Should().BeTrue();
        _entorno.Estado(_tenant).UltimoMensajeError.Should().BeNull();
    }

    [Fact]
    public async Task Los_reintentos_se_espacian_y_se_agotan_hasta_el_dia_siguiente_que_vuelve_a_enviar_a_todos()
    {
        _entorno.Rechazados.Add(Berta);
        var servicio = Arrancar("2026-12-24T05:00:00Z");

        await CorrerHastaAsync(servicio, LasSieteDelDiaSiguiente);

        _entorno.EnviosA(Berta).Should().Equal(
            LasSiete, LasSiete.AddMinutes(15), LasSiete.AddMinutes(45), LasSiete.AddMinutes(105), LasSieteDelDiaSiguiente);
        _entorno.EnviosA(Ana).Should().Equal(LasSiete, LasSieteDelDiaSiguiente);
    }

    [Fact]
    public async Task Un_reintento_no_pasa_al_dia_siguiente()
    {
        _entorno.Rechazados.Add(Berta);
        var servicio = Arrancar("2026-12-24T22:50:00Z"); // 23:50 en Madrid: el reintento caería a las 00:05.

        await CorrerHastaAsync(servicio, LasSieteDelDiaSiguiente);

        _entorno.EnviosA(Berta).Should().Equal(Utc("2026-12-24T22:50:00Z"), LasSieteDelDiaSiguiente);
        _entorno.EnviosA(Ana).Should().Equal(Utc("2026-12-24T22:50:00Z"), LasSieteDelDiaSiguiente);
    }

    [Fact]
    public async Task Sin_destinatarios_no_se_reintenta()
    {
        _entorno.Destinatarios[_tenant] = [];
        var servicio = Arrancar("2026-12-24T05:00:00Z");

        await CorrerHastaAsync(servicio, LasSieteDelDiaSiguiente.AddSeconds(-1));

        _entorno.Evaluaciones.Should().Equal((LasSiete, _tenant));
        _entorno.Estado(_tenant).UltimoMensajeError.Should().Be(DetalleFalloResumenVencimientos.CodigoSinDestinatarios);
    }

    [Fact]
    public async Task El_fallo_de_un_Tenant_se_reintenta_sin_repetir_los_demas()
    {
        var otro = Guid.NewGuid();
        _entorno.Destinatarios[otro] = ["otro@example.test"];
        _entorno.FalloAlEvaluar[_tenant] = new IOException("sin conexión");
        var servicio = Arrancar("2026-12-24T05:00:00Z");
        await CorrerHastaAsync(servicio, LasSiete);
        _entorno.Estado(_tenant).UltimoMensajeError.Should().StartWith(DetalleFalloResumenVencimientos.CodigoCiclo);

        _entorno.FalloAlEvaluar.Clear();
        await CorrerHastaAsync(servicio, LasSieteDelDiaSiguiente.AddSeconds(-1));

        _entorno.Evaluaciones.Should().BeEquivalentTo(
            new[] { (LasSiete, _tenant), (LasSiete, otro), (LasSiete.AddMinutes(15), _tenant) });
        _entorno.Estado(_tenant).UltimoResultadoExitoso.Should().BeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Un_ciclo_que_no_llega_a_correr_se_repite_a_los_quince_minutos(bool fallaLaEleccion)
    {
        _entorno.Lider = () => fallaLaEleccion ? throw new IOException("sin conexión") : false;
        var servicio = Arrancar("2026-12-24T05:00:00Z");
        await CorrerHastaAsync(servicio, LasSiete);
        _entorno.Envios.Should().BeEmpty();

        _entorno.Lider = () => true;
        await CorrerHastaAsync(servicio, LasSieteDelDiaSiguiente.AddSeconds(-1));

        _entorno.EnviosA(Ana).Should().Equal(LasSiete.AddMinutes(15));
    }

    [Fact]
    public async Task El_reintento_respeta_el_interruptor_de_Automatizaciones()
    {
        _entorno.Rechazados.Add(Berta);
        var servicio = Arrancar("2026-12-24T05:00:00Z");
        await CorrerHastaAsync(servicio, LasSiete);

        _entorno.Estado(_tenant).CambiarActivo(false);
        await CorrerHastaAsync(servicio, LasSieteDelDiaSiguiente.AddSeconds(-1));

        _entorno.EnviosA(Berta).Should().Equal(LasSiete);
    }

    [Fact]
    public async Task El_reintento_solo_lo_hace_el_lider()
    {
        _entorno.Rechazados.Add(Berta);
        var servicio = Arrancar("2026-12-24T05:00:00Z");
        await CorrerHastaAsync(servicio, LasSiete);

        _entorno.Lider = () => false;
        await CorrerHastaAsync(servicio, LasSiete.AddMinutes(20));
        _entorno.EnviosA(Berta).Should().Equal(LasSiete);

        _entorno.Lider = () => true;
        await CorrerHastaAsync(servicio, LasSiete.AddMinutes(45));
        _entorno.EnviosA(Berta).Should().Equal(LasSiete, LasSiete.AddMinutes(45));
    }

    [Fact]
    public async Task El_servicio_en_marcha_envia_a_las_siete_reintenta_y_sigue_al_dia_siguiente()
    {
        _entorno.Rechazados.Add(Berta);
        var servicio = Arrancar("2026-12-24T03:30:00Z");
        _entorno.Reloj.AvanzarSoloHasta(LasSieteDelDiaSiguiente);

        await servicio.StartAsync(CancellationToken.None);
        await _entorno.Reloj.Llegada.WaitAsync(TimeSpan.FromSeconds(30));
        await servicio.StopAsync(CancellationToken.None);

        _entorno.EnviosA(Ana).Should().Equal(LasSiete, LasSieteDelDiaSiguiente);
        _entorno.EnviosA(Berta).Should().Equal(
            LasSiete, LasSiete.AddMinutes(15), LasSiete.AddMinutes(45), LasSiete.AddMinutes(105), LasSieteDelDiaSiguiente);
    }

    [Fact]
    public async Task Otra_instancia_tras_un_parcial_solo_reintenta_el_rechazo_acreditado()
    {
        _entorno.Rechazados.Add(Berta);
        await Arrancar("2026-12-24T06:00:00Z").EnviarLoQueTocaAsync(default);
        _entorno.Rechazados.Clear();
        await Arrancar("2026-12-24T06:05:00Z").EnviarLoQueTocaAsync(default);
        _entorno.Envios.Select(e => e.Correo).Should().Equal(Ana, Berta, Berta);
        await Arrancar("2026-12-25T06:00:00Z").EnviarLoQueTocaAsync(default);
        _entorno.Envios.Select(e => e.Correo).Should().Equal(Ana, Berta, Berta, Ana, Berta);
    }

    [Fact]
    public async Task No_reenvia_un_resultado_incierto_ni_lo_da_por_confirmado()
    {
        _entorno.Rechazados.Add(Ana);
        _entorno.Codigo = "Email.ErrorRed";
        await Arrancar("2026-12-24T06:00:00Z").EnviarLoQueTocaAsync(default);
        _entorno.Rechazados.Clear();
        await Arrancar("2026-12-24T06:05:00Z").EnviarLoQueTocaAsync(default);
        _entorno.Envios.Select(e => e.Correo).Should().Equal(Ana, Berta);
        _entorno.Estado(_tenant).UltimoResultadoExitoso.Should().BeFalse();
    }

    private ServicioDePrueba Arrancar(string instante)
    {
        _entorno.Reloj.Instante = Utc(instante);
        return new ServicioDePrueba(_servicios.GetRequiredService<IServiceScopeFactory>(), _entorno);
    }

    /// <summary>Lo que hace el bucle del servicio —un paso y su espera— hasta <paramref name="hasta"/>, incluido.</summary>
    private async Task CorrerHastaAsync(ServicioDePrueba servicio, DateTimeOffset hasta)
    {
        while (true)
        {
            await servicio.EnviarLoQueTocaAsync(CancellationToken.None);
            var espera = servicio.EsperaHastaLaSiguienteComprobacion();
            espera.Should().BePositive();
            if (_entorno.Reloj.Instante == hasta)
                return;
            var siguiente = _entorno.Reloj.Instante + espera;
            _entorno.Reloj.Instante = siguiente > hasta ? hasta : siguiente;
        }
    }

    private static DateTimeOffset Utc(string instante) => DateTimeOffset.Parse(instante);

    private sealed class RelojMovil : TimeProvider
    {
        private readonly TaskCompletionSource _llegada = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private DateTimeOffset _hasta;

        public DateTimeOffset Instante { get; set; }
        public Task Llegada => _llegada.Task;
        public override DateTimeOffset GetUtcNow() => Instante;

        /// <summary>Cada espera se cumple al momento y adelanta el reloj; la que se pida ya en <paramref name="hasta"/> no vence.</summary>
        public void AvanzarSoloHasta(DateTimeOffset hasta) => _hasta = hasta;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (Instante >= _hasta)
            {
                _llegada.TrySetResult();
            }
            else
            {
                Instante += dueTime;
                ThreadPool.QueueUserWorkItem(_ => callback(state));
            }
            return new Temporizador();
        }

        private sealed class Temporizador : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class ServicioDePrueba(IServiceScopeFactory ambitos, Entorno entorno)
        : EnvioAlertasVencimientoHostedService(ambitos, entorno, Options.Create(new AlertasPorCorreoOptions()), entorno.Reloj,
            NullLogger<EnvioAlertasVencimientoHostedService>.Instance)
    {
        private readonly Entorno _entorno = entorno;

        protected override Task<List<Guid>> ObtenerTenantsActivosAsync(CancellationToken stoppingToken) =>
            Task.FromResult(_entorno.Destinatarios.Keys.ToList());

        protected override async Task<(string? MensajeError, int AlertasEvaluadas)> EjecutarEnvioAsync(
            IServiceScope ambito, Guid tenantId, CancellationToken stoppingToken)
        {
            _entorno.Evaluaciones.Add((_entorno.Reloj.Instante, tenantId));
            if (_entorno.FalloAlEvaluar.TryGetValue(tenantId, out var fallo))
                throw fallo;
            return (await EnviarCorreosAsync(_entorno, _entorno.Destinatarios[tenantId].ToAsyncEnumerable(),
                "Asunto", "<p>Cuerpo</p>", tenantId, stoppingToken, _entorno.Registro), 1);
        }
    }

    /// <summary>Lo que rodea al servicio: reloj, líder, directorio, correo (nunca sale ninguno) y estado de Automatizaciones por Tenant.</summary>
    private sealed class Entorno : IEleccionLiderService, IEmailService, IRegistroAutomatizacionesService, IEstadoAutomatizacionRepository
    {
        public RegistroResumenFalso Registro { get; } = new();
        public string Codigo { get; set; } = "Email.ErrorApi";
        private readonly Dictionary<Guid, EstadoAutomatizacion> _estados = [];

        public RelojMovil Reloj { get; } = new();
        public Func<bool> Lider { get; set; } = () => true;
        public Dictionary<Guid, string[]> Destinatarios { get; } = [];
        public Dictionary<Guid, Exception> FalloAlEvaluar { get; } = [];
        public HashSet<string> Rechazados { get; } = [];
        public List<(DateTimeOffset Instante, string Correo)> Envios { get; } = [];
        public List<(DateTimeOffset Instante, Guid TenantId)> Evaluaciones { get; } = [];

        public IEnumerable<DateTimeOffset> EnviosA(string correo) => Envios.Where(e => e.Correo == correo).Select(e => e.Instante);

        public EstadoAutomatizacion Estado(Guid tenantId)
        {
            if (!_estados.TryGetValue(tenantId, out var estado))
                _estados[tenantId] = estado = new EstadoAutomatizacion(CatalogoAutomatizaciones.AlertasVencimientoDiarias);
            return estado;
        }

        private EstadoAutomatizacion EstadoDelAmbito => Estado(AmbitoTenantExplicito.TenantIdActual!.Value);

        public async Task<bool> IntentarEjecutarComoLiderAsync(
            string clave, Func<CancellationToken, Task> trabajo, CancellationToken cancellationToken)
        {
            if (!Lider()) return false;
            await trabajo(cancellationToken);
            return true;
        }

        public Task<Result> EnviarAsync(
            string destinatarioEmail, string asunto, string cuerpoHtml, TipoAvisoCorreo tipo,
            string? responderA = null, CancellationToken cancellationToken = default)
        {
            Envios.Add((Reloj.Instante, destinatarioEmail));
            return Task.FromResult(Rechazados.Contains(destinatarioEmail)
                ? Result.Fallo(Error.Crear(Codigo, "rechazado"))
                : Result.Exito());
        }

        public Task<bool> EstaActivoAsync(string trabajoId, CancellationToken cancellationToken) =>
            Task.FromResult(EstadoDelAmbito.Activo);

        public Task RegistrarEjecucionAsync(
            string trabajoId, bool exitosa, CancellationToken cancellationToken,
            string? mensajeError = null, int? elementosEvaluados = null, int? elementosAfectados = null)
        {
            EstadoDelAmbito.RegistrarEjecucion(Reloj.Instante.UtcDateTime, exitosa, mensajeError, elementosEvaluados, elementosAfectados);
            return Task.CompletedTask;
        }

        public Task<EstadoAutomatizacion?> ObtenerPorTrabajoAsync(string trabajoId, CancellationToken cancellationToken = default) =>
            Task.FromResult<EstadoAutomatizacion?>(EstadoDelAmbito);

        public Task<IReadOnlyList<EstadoAutomatizacion>> ObtenerTodosAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public void Agregar(EstadoAutomatizacion estado) => throw new NotSupportedException();
    }
}
