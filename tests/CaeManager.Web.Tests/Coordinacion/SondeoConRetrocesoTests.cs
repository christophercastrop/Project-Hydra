using System.Collections;
using System.Linq.Expressions;
using System.Reflection;
using CaeManager.Application.Common;
using CaeManager.Application.Integraciones;
using CaeManager.Application.Tenants;
using CaeManager.Domain.DocumentosIa;
using CaeManager.Domain.Integraciones;
using CaeManager.Infrastructure.Configuracion;
using CaeManager.Infrastructure.Coordinacion;
using CaeManager.Infrastructure.DocumentosIa;
using CaeManager.Infrastructure.Integraciones;
using FluentAssertions;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.Extensions.DependencyInjection;
using TenantDominio = CaeManager.Domain.Tenants.Tenant;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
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

    [Fact]
    public async Task La_espera_descuenta_lo_que_tardo_el_ciclo_y_un_ciclo_que_falla_entero_cuenta_como_reposo()
    {
        var reloj = new RelojQueAvanzaAlEsperar();
        using var parada = new CancellationTokenSource();
        var lider = new LiderContable(reloj, parada, ejecutaElTrabajo: true);
        var esperas = new List<TimeSpan>();
        var fallos = 0;
        var ciclos = 0;

        // Ciclo 1: trabajo y tarda 3 s. Ciclo 2: trabajo y tarda 8 s, más que la base. Ciclos 3 y 4: fallan enteros.
        Task<bool> Ciclo(CancellationToken _)
        {
            ciclos++;
            if (ciclos == 1) reloj.Avanzar(TimeSpan.FromSeconds(3));
            if (ciclos == 2) reloj.Avanzar(TimeSpan.FromSeconds(8));
            if (ciclos is 3 or 4) throw new InvalidOperationException("base de datos inalcanzable");
            if (ciclos == 5) parada.Cancel();
            return Task.FromResult(true);
        }

        Task Esperar(TimeSpan espera, CancellationToken cancelacion)
        {
            cancelacion.ThrowIfCancellationRequested();
            esperas.Add(espera);
            reloj.Avanzar(espera);
            return Task.CompletedTask;
        }

        await SondeoConRetroceso.EjecutarAsync(
            lider, "prueba", Ciclo, new RetrocesoSondeo(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(20)), reloj,
            _ => fallos++, parada.Token, Esperar);

        esperas.Select(e => e.TotalSeconds).Should().Equal(2, 0, 5, 10);
        fallos.Should().Be(2);
    }

    [Theory]
    [MemberData(nameof(Servicios))]
    public async Task El_lider_con_la_cola_vacia_recorre_los_Tenants_y_retrocede_hasta_el_tope(string nombre)
    {
        var (reloj, servicio, tope, _) = await EjecutarComoLiderAsync(nombre, tenantFalla: false);

        reloj.Esperas.Count(e => e == tope).Should().BeGreaterThan(5, $"{servicio} sin trabajo debe llegar al tope");
        reloj.Esperas.Should().OnlyContain(e => e <= tope);
    }

    [Theory]
    [MemberData(nameof(Servicios))]
    public async Task Un_Tenant_que_falla_cuenta_como_trabajo_y_el_servicio_no_retrocede(string nombre)
    {
        var (reloj, servicio, _, intervaloBase) = await EjecutarComoLiderAsync(nombre, tenantFalla: true);

        reloj.Esperas.Should().NotBeEmpty().And.OnlyContain(e => e == intervaloBase,
            $"{servicio} pudo fallar con trabajo ya reclamado y no puede retrasarlo");
    }

    [Theory]
    [MemberData(nameof(Servicios))]
    public async Task Un_trabajo_procesado_con_exito_cuenta_como_trabajo_y_devuelve_la_espera_a_la_base(string nombre)
    {
        var reloj = new RelojQueAvanzaAlEsperar();
        using var parada = new CancellationTokenSource();
        var lider = new LiderContable(reloj, parada, ejecutaElTrabajo: true, cicloQueDetiene: 7);
        var trabajos = new List<TrabajoAnalisisDocumento>();
        var eventos = new List<EventoWebhook>();

        // Ciclo 3: un solo trabajo y después la cola vacía (el Tenant sale al no reclamar nada). Ciclo 5: trabajo en cada
        // reclamo, así que el Tenant sale por el tope de lote. El resto de ciclos, la cola vacía. Todo se procesa con
        // éxito: el análisis y la ingesta terminan sin excepción (la conexión no existe y el evento se da por resuelto).
        bool HayTrabajo(int reclamosEnElCiclo) => lider.Instantes.Count switch
        {
            3 => reclamosEnElCiclo == 1,
            5 => true,
            _ => false,
        };

        var reclamosIa = (ciclo: 0, reclamos: 0);
        var reclamosWebhook = (ciclo: 0, reclamos: 0);
        int ContarReclamo(ref (int ciclo, int reclamos) cuenta)
        {
            if (cuenta.ciclo != lider.Instantes.Count) cuenta = (lider.Instantes.Count, 0);
            return ++cuenta.reclamos;
        }

        var propios = new Dictionary<Type, object>
        {
            [typeof(ITenantsQueryContext)] = Doble<ITenantsQueryContext>.Crear(m => m.Name == "get_Tenants"
                ? new ConsultaAsincrona<TenantDominio>(new[] { new TenantDominio("Tenant propietario de prueba") }.AsQueryable())
                : null),
            [typeof(ITrabajoAnalisisDocumentoRepository)] = Doble<ITrabajoAnalisisDocumentoRepository>.Crear(m =>
            {
                if (m.Name != "ReclamarSiguientePendienteAsync" || !HayTrabajo(ContarReclamo(ref reclamosIa))) return null;
                var trabajo = new TrabajoAnalisisDocumento(Guid.NewGuid(), null, TipoAnalisisDocumento.VerificacionIa);
                trabajo.MarcarEnProceso();
                trabajos.Add(trabajo);
                return Task.FromResult<TrabajoAnalisisDocumento?>(trabajo);
            }),
            [typeof(IEventoWebhookRepository)] = Doble<IEventoWebhookRepository>.Crear(m =>
            {
                if (m.Name != "ReclamarSiguientePendienteAsync" || !HayTrabajo(ContarReclamo(ref reclamosWebhook))) return null;
                var evento = new EventoWebhook(Guid.NewGuid(), "{}");
                evento.MarcarEnProceso();
                eventos.Add(evento);
                return Task.FromResult<EventoWebhook?>(evento);
            }),
            [typeof(IRegistroAutomatizacionesService)] = Doble<IRegistroAutomatizacionesService>.Crear(m =>
                m.Name == "EstaActivoAsync" ? Task.FromResult(true) : null),
        };
        var (servicio, intervaloBase, _) = Crear(nombre, lider, reloj, new ProveedorDeDobles(propios));

        await servicio.StartAsync(parada.Token);
        await servicio.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(30));

        var procesados = nombre == "ProcesadorAnalisisDocumento"
            ? trabajos.Select(t => t.Estado == EstadoTrabajoAnalisisDocumento.Completado).ToList()
            : eventos.Select(e => e.Estado == EstadoEventoWebhook.Completado).ToList();
        procesados.Should().HaveCountGreaterThan(1).And.OnlyContain(completado => completado,
            "el instrumento solo vale si el trabajo se procesó con éxito, no si falló");

        var b = intervaloBase;
        reloj.Esperas.Should().Equal(
            new[] { b, b * 2, b, b, b, b },
            $"{nombre}: tras el ciclo 3 (un trabajo) y el 5 (lote completo) la espera vuelve a la base; sin contarlos " +
            "como trabajo seguiría retrocediendo");
    }

    private static async Task<(RelojQueAvanzaAlEsperar Reloj, string Servicio, TimeSpan Tope, TimeSpan Base)> EjecutarComoLiderAsync(
        string nombre, bool tenantFalla)
    {
        var reloj = new RelojQueAvanzaAlEsperar();
        using var parada = new CancellationTokenSource();
        var lider = new LiderContable(reloj, parada, ejecutaElTrabajo: true, ventana: Ventana);

        // Un Tenant activo con la cola vacía, o cuyo reclamo falla. Todo lo demás responde vacío.
        Func<MethodInfo, object?> reclamo = m => tenantFalla && m.Name == "ReclamarSiguientePendienteAsync"
            ? throw new InvalidOperationException("fallo del Tenant")
            : (object?)null;
        var ambitos = new ServiceCollection()
            .AddSingleton(Doble<ITenantsQueryContext>.Crear(m => m.Name == "get_Tenants"
                ? new ConsultaAsincrona<TenantDominio>(new[] { new TenantDominio("Tenant propietario de prueba") }.AsQueryable())
                : null))
            .AddSingleton(Doble<ITrabajoAnalisisDocumentoRepository>.Crear(reclamo))
            .AddSingleton(Doble<IEventoWebhookRepository>.Crear(reclamo))
            .AddSingleton(Doble<IRegistroAutomatizacionesService>.Crear(m => m.Name == "EstaActivoAsync" ? Task.FromResult(true) : null))
            .AddSingleton(Doble<IUnitOfWork>.Crear())
            .BuildServiceProvider()
            .GetRequiredService<IServiceScopeFactory>();
        var (servicio, intervaloBase, tope) = Crear(nombre, lider, reloj, ambitos);

        await servicio.StartAsync(parada.Token);
        await servicio.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(30));

        return (reloj, nombre, tope, intervaloBase);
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
        string nombre, IEleccionLiderService lider, RelojQueAvanzaAlEsperar reloj, IServiceScopeFactory? ambitos = null)
    {
        // Sin ámbitos, el líder contable no ejecuta el trabajo y el ámbito no se llega a pedir: un proveedor vacío basta.
        ambitos ??= new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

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

        /// <summary>Simula lo que tarda un ciclo: avanza el reloj sin anotarlo como espera.</summary>
        public void Avanzar(TimeSpan duracion)
        {
            lock (_cerrojo) _transcurrido += duracion.Ticks;
        }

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

    /// <summary>
    /// Doble genérico de una interfaz: responde lo que diga <c>respuesta</c> y, si devuelve null, vacío (tarea
    /// completada, lista vacía, null o el valor por defecto).
    /// </summary>
    public class Doble<T> : DispatchProxy where T : class
    {
        private Func<MethodInfo, object?>? _respuesta;

        public static T Crear(Func<MethodInfo, object?>? respuesta = null)
        {
            var doble = Create<T, Doble<T>>();
            ((Doble<T>)(object)doble)._respuesta = respuesta;
            return doble;
        }

        protected override object? Invoke(MethodInfo? metodo, object?[]? argumentos)
        {
            if (_respuesta?.Invoke(metodo!) is { } propia) return propia;

            var tipo = metodo!.ReturnType;
            if (tipo == typeof(Task)) return Task.CompletedTask;
            if (!tipo.IsGenericType || tipo.GetGenericTypeDefinition() != typeof(Task<>))
                return tipo.IsValueType && tipo != typeof(void) ? Activator.CreateInstance(tipo) : null;

            var resultado = tipo.GetGenericArguments()[0];
            var valor = resultado.IsGenericType && resultado.GetGenericTypeDefinition() == typeof(IReadOnlyList<>)
                ? Array.CreateInstance(resultado.GetGenericArguments()[0], 0)
                : resultado.IsValueType ? Activator.CreateInstance(resultado) : null;
            return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(resultado).Invoke(null, [valor]);
        }
    }

    /// <summary>
    /// Proveedor de servicios para el camino con trabajo: devuelve los dobles propios; cualquier otra interfaz, un
    /// <see cref="Doble{T}"/> vacío; un registrador, uno nulo; y una clase concreta (la ingesta y sus colaboradores), una
    /// instancia construida con esas mismas reglas. Cada ámbito es el propio proveedor.
    /// </summary>
    private sealed class ProveedorDeDobles(IReadOnlyDictionary<Type, object> propios)
        : IServiceProvider, IServiceScopeFactory, IServiceScope
    {
        public IServiceProvider ServiceProvider => this;

        public IServiceScope CreateScope() => this;

        public void Dispose() { }

        public object? GetService(Type tipo)
        {
            if (propios.TryGetValue(tipo, out var propio)) return propio;
            if (tipo == typeof(IServiceScopeFactory)) return this;
            if (tipo.Namespace?.StartsWith("Microsoft.Extensions.DependencyInjection", StringComparison.Ordinal) == true)
                return null;
            if (tipo.IsGenericType && tipo.GetGenericTypeDefinition() == typeof(ILogger<>))
                return Activator.CreateInstance(typeof(NullLogger<>).MakeGenericType(tipo.GetGenericArguments()));
            if (tipo.IsInterface)
                return typeof(Doble<>).MakeGenericType(tipo).GetMethod(nameof(Doble<object>.Crear))!.Invoke(null, [null]);

            return ActivatorUtilities.CreateInstance(this, tipo);
        }
    }

    private sealed class ConsultaAsincrona<T>(IQueryable<T> interna) : IOrderedQueryable<T>, IAsyncEnumerable<T>
    {
        public Type ElementType => typeof(T);
        public Expression Expression => interna.Expression;
        public IQueryProvider Provider => new ProveedorAsincrono(interna.Provider);
        public IEnumerator<T> GetEnumerator() => interna.GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        public IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken cancellationToken = default) => new EnumeradorAsincrono(GetEnumerator());

        private sealed class EnumeradorAsincrono(IEnumerator<T> interno) : IAsyncEnumerator<T>
        {
            public T Current => interno.Current;
            public ValueTask<bool> MoveNextAsync() => ValueTask.FromResult(interno.MoveNext());
            public ValueTask DisposeAsync() { interno.Dispose(); return ValueTask.CompletedTask; }
        }
    }

    private sealed class ProveedorAsincrono(IQueryProvider interno) : IAsyncQueryProvider
    {
        public IQueryable CreateQuery(Expression expression) => throw new NotSupportedException();
        public IQueryable<TElement> CreateQuery<TElement>(Expression expression) => new ConsultaAsincrona<TElement>(interno.CreateQuery<TElement>(expression));
        public object? Execute(Expression expression) => interno.Execute(expression);
        public TResult Execute<TResult>(Expression expression) => interno.Execute<TResult>(expression);
        public TResult ExecuteAsync<TResult>(Expression expression, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
