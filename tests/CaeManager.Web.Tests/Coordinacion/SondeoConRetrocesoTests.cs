using CaeManager.Application.Common;
using CaeManager.Application.Integraciones;
using CaeManager.Infrastructure.Coordinacion;
using CaeManager.Infrastructure.DocumentosIa;
using CaeManager.Infrastructure.Integraciones;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Xunit.Abstractions;

namespace CaeManager.Web.Tests.Coordinacion;

/// <summary>
/// R-16 del inventario de rendimiento: los consumidores de cola con elección de líder retroceden cuando un ciclo no
/// encuentra trabajo. Se mide con un reloj falso que avanza exactamente lo que el bucle pide esperar, y con un líder
/// contable que anota cada ciclo (un ciclo = abrir conexión, <c>pg_try_advisory_lock</c> y
/// <c>pg_advisory_unlock</c>, más el recorrido de Tenants si es líder): ciclos por minuto en reposo, antes y después.
/// </summary>
public class SondeoConRetrocesoTests(ITestOutputHelper salida)
{
    private static readonly TimeSpan Ventana = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan TramoEstable = TimeSpan.FromMinutes(5);

    [Fact]
    public void El_retroceso_duplica_la_espera_sin_trabajo_hasta_el_tope_y_vuelve_a_la_base_con_trabajo()
    {
        var retroceso = new RetrocesoSondeo(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(20));

        var esperas = new[] { false, false, false, false, true, false, false }.Select(retroceso.Siguiente).ToList();

        esperas.Select(e => e.TotalSeconds).Should().Equal(5, 10, 20, 20, 5, 5, 10);
    }

    [Fact]
    public void El_retroceso_rechaza_un_tope_menor_que_la_base_o_una_base_nula()
    {
        var topeMenor = () => new RetrocesoSondeo(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(5));
        var baseNula = () => new RetrocesoSondeo(TimeSpan.Zero, TimeSpan.FromSeconds(5));

        topeMenor.Should().Throw<ArgumentOutOfRangeException>();
        baseNula.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task El_bucle_vuelve_a_la_base_en_cuanto_un_ciclo_encuentra_trabajo_y_no_espera_nunca_mas_que_el_tope()
    {
        var reloj = new RelojQueAvanzaAlEsperar();
        using var parada = new CancellationTokenSource();
        var lider = new LiderContable(reloj, parada, ejecutaElTrabajo: true);
        var ciclos = 0;

        // Trabajo en los ciclos 4 y 5 (de 1 en adelante): el 4.º llega con la espera ya en el tope.
        Task<bool> Ciclo(CancellationToken _)
        {
            ciclos++;
            if (ciclos == 8) parada.Cancel();
            return Task.FromResult(ciclos is 4 or 5);
        }

        await SondeoConRetroceso.EjecutarAsync(
            lider, "prueba", Ciclo, new RetrocesoSondeo(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(20)), reloj,
            ex => throw ex, parada.Token);

        reloj.Esperas.Select(e => e.TotalSeconds).Should().Equal(5, 10, 20, 5, 5, 5, 10);
    }

    [Fact]
    public async Task El_bucle_trata_como_reposo_el_ciclo_en_que_no_es_lider()
    {
        var reloj = new RelojQueAvanzaAlEsperar();
        using var parada = new CancellationTokenSource();
        var lider = new LiderContable(reloj, parada, ejecutaElTrabajo: false, cicloQueDetiene: 5);

        await SondeoConRetroceso.EjecutarAsync(
            lider, "prueba", _ => Task.FromResult(true),
            new RetrocesoSondeo(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(60)), reloj, ex => throw ex, parada.Token);

        reloj.Esperas.Select(e => e.TotalSeconds).Should().Equal(10, 20, 40, 60);
    }

    public static TheoryData<string> Servicios => new() { "ProcesadorAnalisisDocumento", "IngestaWebhookMicrosoft365", "IngestaWebhookWhatsApp" };

    [Theory]
    [MemberData(nameof(Servicios))]
    public async Task En_reposo_el_servicio_hace_un_ciclo_por_tope_y_ninguna_espera_supera_el_tope(string nombre)
    {
        var reloj = new RelojQueAvanzaAlEsperar();
        using var parada = new CancellationTokenSource();
        var lider = new LiderContable(reloj, parada, ejecutaElTrabajo: false, ventana: Ventana);
        var (servicio, intervaloBase, tope) = Crear(nombre, lider, reloj);

        await servicio.StartAsync(parada.Token);
        await servicio.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(30));

        var ciclosEnTramoEstable = lider.Instantes.Count(t => t >= Ventana - TramoEstable && t < Ventana);
        var antesPorMinuto = 60 / intervaloBase.TotalSeconds;
        var despuesPorMinuto = ciclosEnTramoEstable / TramoEstable.TotalMinutes;
        salida.WriteLine(
            $"{nombre}: ciclos por minuto en reposo, antes {antesPorMinuto:0.##} (cada {intervaloBase.TotalSeconds} s) " +
            $"y después {despuesPorMinuto:0.##} (tope {tope.TotalSeconds} s); ciclos en {Ventana.TotalMinutes} min: {lider.Instantes.Count}.");

        ciclosEnTramoEstable.Should().Be((int)(TramoEstable / tope),
            "en reposo estable se hace un ciclo por cada tope, no uno por cada intervalo base");
        reloj.Esperas.Should().OnlyContain(e => e <= tope, "el retroceso no puede retrasar el trabajo más que su tope");
        reloj.Esperas.First().Should().Be(intervaloBase, "el primer ciclo vacío espera la base, como antes");
    }

    private static (BackgroundService Servicio, TimeSpan Base, TimeSpan Tope) Crear(
        string nombre, IEleccionLiderService lider, RelojQueAvanzaAlEsperar reloj)
    {
        // El líder contable no ejecuta el trabajo, así que el ámbito no se llega a pedir: un proveedor vacío basta.
        var ambitos = new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

        return nombre switch
        {
            "ProcesadorAnalisisDocumento" => (
                new ProcesadorAnalisisDocumentoHostedService(ambitos, lider, new AlertaOperativaInerte(), reloj,
                    NullLogger<ProcesadorAnalisisDocumentoHostedService>.Instance),
                ProcesadorAnalisisDocumentoHostedService.IntervaloSondeo, ProcesadorAnalisisDocumentoHostedService.TopeSondeo),
            "IngestaWebhookMicrosoft365" => (
                new IngestaWebhookHostedService(ambitos, lider, reloj, NullLogger<IngestaWebhookHostedService>.Instance),
                IngestaWebhookHostedService.IntervaloSondeo, IngestaWebhookHostedService.TopeSondeo),
            _ => (
                new IngestaWebhookWhatsAppHostedService(ambitos, lider, new SenalQueEsperaConElReloj(reloj), reloj,
                    NullLogger<IngestaWebhookWhatsAppHostedService>.Instance),
                IngestaWebhookWhatsAppHostedService.IntervaloSondeo, IngestaWebhookWhatsAppHostedService.TopeSondeo),
        };
    }

    /// <summary>
    /// Doble contable de la elección de líder: anota el instante de cada ciclo y para el servicio al pasar la ventana
    /// (o al llegar a <c>cicloQueDetiene</c>, o a 10 000 ciclos, para que una mutación sin espera no gire sin fin).
    /// </summary>
    private sealed class LiderContable(
        RelojQueAvanzaAlEsperar reloj, CancellationTokenSource parada, bool ejecutaElTrabajo,
        TimeSpan? ventana = null, int? cicloQueDetiene = null) : IEleccionLiderService
    {
        public List<TimeSpan> Instantes { get; } = [];

        public async Task<bool> IntentarEjecutarComoLiderAsync(
            string clave, Func<CancellationToken, Task> trabajo, CancellationToken cancellationToken)
        {
            Instantes.Add(reloj.Transcurrido);
            if (reloj.Transcurrido >= ventana || Instantes.Count == cicloQueDetiene || Instantes.Count >= 10_000)
                await parada.CancelAsync();

            if (!ejecutaElTrabajo) return false;

            await trabajo(cancellationToken);
            return true;
        }
    }

    private sealed class SenalQueEsperaConElReloj(TimeProvider reloj) : ISenalIngestaWhatsApp
    {
        public void Despertar() { }

        public Task EsperarAsync(TimeSpan maximo, CancellationToken cancellationToken) =>
            Task.Delay(maximo, reloj, cancellationToken);
    }

    /// <summary>
    /// Reloj falso que avanza exactamente lo que se le pide esperar y vence el temporizador en el acto: el tiempo
    /// virtual es la suma de las esperas, sin depender del reloj de pared. Anota cada espera pedida.
    /// </summary>
    private sealed class RelojQueAvanzaAlEsperar : TimeProvider
    {
        private static readonly DateTimeOffset Inicio = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        private readonly object _cerrojo = new();
        private readonly List<TimeSpan> _esperas = [];
        private long _transcurrido;

        public TimeSpan Transcurrido
        {
            get { lock (_cerrojo) return TimeSpan.FromTicks(_transcurrido); }
        }

        public IReadOnlyList<TimeSpan> Esperas
        {
            get { lock (_cerrojo) return [.. _esperas]; }
        }

        public override DateTimeOffset GetUtcNow() => Inicio + Transcurrido;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Transcurrido.Ticks;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            lock (_cerrojo)
            {
                _esperas.Add(dueTime);
                _transcurrido += dueTime.Ticks;
            }

            // En otro hilo: Task.Delay aún no ha guardado el temporizador cuando CreateTimer vuelve.
            ThreadPool.UnsafeQueueUserWorkItem(_ => callback(state), null);
            return new TemporizadorVencido();
        }

        private sealed class TemporizadorVencido : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => false;

            public void Dispose() { }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
