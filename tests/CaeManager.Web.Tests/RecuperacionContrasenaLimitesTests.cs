using System.Collections.Concurrent;
using CaeManager.Web.Services;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CaeManager.Web.Tests;

/// <summary>
/// Límites de la recuperación de contraseña (revisión de seguridad): longitud del correo,
/// límite por cuenta que no se llena, tiempo máximo por envío y aviso acotado de cola llena.
/// </summary>
public class RecuperacionContrasenaLimitesTests
{
    private static readonly Uri Base = new("https://cuentas.example/");

    private sealed class Reloj : TimeProvider
    {
        public DateTimeOffset Ahora { get; set; } = new(2026, 10, 23, 10, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Ahora;
    }

    private sealed class Registro : ILogger<RecuperacionContrasena>
    {
        public ConcurrentQueue<(LogLevel Nivel, string Mensaje)> Entradas { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entradas.Enqueue((logLevel, formatter(state, exception)));
    }

    private static RecuperacionContrasena Crear(
        Func<string, Uri, CancellationToken, Task>? procesador = null, TimeSpan? limite = null, TimeProvider? reloj = null, ILogger<RecuperacionContrasena>? registro = null,
        TimeSpan? plazoAlParar = null) =>
        new(new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            reloj ?? TimeProvider.System, registro ?? new Registro())
        {
            ProcesadorDePrueba = procesador,
            TiempoMaximoPorEnvio = limite ?? TimeSpan.FromSeconds(30),
            PlazoAlParar = plazoAlParar ?? TimeSpan.FromSeconds(5),
        };

    [Fact]
    public void El_limite_permite_tres_por_hora_y_vuelve_a_permitir_pasada_la_hora()
    {
        var reloj = new Reloj();
        var limite = new LimiteSolicitudesPorCuenta(reloj);

        for (var i = 0; i < 3; i++)
        {
            limite.HayCupo("ANA@EXAMPLE.TEST").Should().BeTrue();
            limite.Consumir("ANA@EXAMPLE.TEST");
        }

        limite.HayCupo("ANA@EXAMPLE.TEST").Should().BeFalse();
        reloj.Ahora += TimeSpan.FromHours(1);
        limite.HayCupo("ANA@EXAMPLE.TEST").Should().BeTrue();
    }

    [Fact]
    public void Muchos_correos_distintos_no_gastan_el_cupo_de_otro()
    {
        var limite = new LimiteSolicitudesPorCuenta(new Reloj());
        const int Distintos = 30_000; // por encima del antiguo tope de 10.000 cuentas

        for (var i = 0; i < Distintos; i++)
        {
            var correo = $"anonimo{i}@example.test".ToUpperInvariant();
            for (var vez = 0; vez < LimiteSolicitudesPorCuenta.MaximoPorVentana; vez++)
            {
                limite.HayCupo(correo).Should().BeTrue();
                limite.Consumir(correo);
            }
        }

        limite.HayCupo("LEGITIMA@EXAMPLE.TEST").Should().BeTrue("ningún otro correo comparte su cupo");
    }

    [Fact]
    public void Dos_correos_que_coincidian_en_la_antigua_clave_de_16_bits_no_comparten_cupo()
    {
        // Colisión deliberada sobre los 16 primeros bits del SHA-256, la clave anterior: así se gastaba el cupo de una
        // víctima con otro correo. Con la huella completa, cada uno tiene el suyo.
        static int ClaveAntigua(string correo) =>
            BitConverter.ToUInt16(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(correo)), 0);

        const string Victima = "VICTIMA@EXAMPLE.TEST";
        var atacante = Enumerable.Range(0, 2_000_000).Select(i => $"ATACANTE{i}@EXAMPLE.TEST")
            .First(c => ClaveAntigua(c) == ClaveAntigua(Victima));

        var limite = new LimiteSolicitudesPorCuenta(new Reloj());
        for (var i = 0; i < LimiteSolicitudesPorCuenta.MaximoPorVentana; i++)
            limite.Consumir(atacante);

        limite.HayCupo(atacante).Should().BeFalse();
        limite.HayCupo(Victima).Should().BeTrue("la víctima conserva sus tres plazas");
    }

    [Fact]
    public void Con_el_techo_lleno_un_correo_nuevo_entra_y_sale_la_ventana_mas_antigua()
    {
        var reloj = new Reloj();
        var limite = new LimiteSolicitudesPorCuenta(reloj);
        for (var i = 0; i < LimiteSolicitudesPorCuenta.MaximoPorVentana; i++)
            limite.Consumir("PRIMERO@EXAMPLE.TEST");
        reloj.Ahora += TimeSpan.FromMinutes(1);
        for (var i = 1; i < LimiteSolicitudesPorCuenta.MaximoCuentas; i++)
            limite.Consumir($"C{i}");

        limite.CuentasEnMemoria.Should().Be(LimiteSolicitudesPorCuenta.MaximoCuentas);
        limite.HayCupo("PRIMERO@EXAMPLE.TEST").Should().BeFalse();

        // Negar al nuevo dejaría a todo el mundo sin enlace mientras alguien mantenga el techo lleno.
        limite.HayCupo("NUEVO@EXAMPLE.TEST").Should().BeTrue();
        limite.Consumir("NUEVO@EXAMPLE.TEST");

        limite.CuentasEnMemoria.Should().Be(LimiteSolicitudesPorCuenta.MaximoCuentas);
        limite.HayCupo("PRIMERO@EXAMPLE.TEST").Should().BeTrue("su ventana, la más antigua, es la que sale");
        limite.HayCupo("C7").Should().BeTrue();
    }

    [Fact]
    public void Las_ventanas_vencidas_salen_sin_esperar_al_techo()
    {
        var reloj = new Reloj();
        var limite = new LimiteSolicitudesPorCuenta(reloj);
        for (var i = 0; i < 2_000; i++)
            limite.Consumir($"C{i}");
        reloj.Ahora += TimeSpan.FromMinutes(30);
        limite.Consumir("RECIENTE@EXAMPLE.TEST");

        reloj.Ahora += TimeSpan.FromMinutes(30);
        limite.Consumir("OTRO@EXAMPLE.TEST");

        limite.CuentasEnMemoria.Should().Be(2, "solo quedan las dos ventanas abiertas en la última hora");
    }

    [Fact]
    public async Task Un_correo_mas_largo_que_una_direccion_se_descarta_sin_procesarlo()
    {
        var procesados = new ConcurrentQueue<string>();
        var servicio = Crear((correo, _, _) => { procesados.Enqueue(correo); return Task.CompletedTask; });
        var largo = new string('A', RecuperacionContrasena.LongitudMaximaCorreo + 1) + "@EXAMPLE.TEST";
        var limite = new string('B', RecuperacionContrasena.LongitudMaximaCorreo - 13) + "@EXAMPLE.TEST";

        servicio.Solicitar(largo, Base);
        servicio.Solicitar(limite, Base);
        await servicio.StartAsync(CancellationToken.None);
        try
        {
            await EsperarAsync(() => procesados.Count >= 1);
            await Task.Delay(100);
            procesados.Should().Equal(limite);
        }
        finally
        {
            await servicio.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Un_envio_colgado_se_corta_por_tiempo_y_la_cola_sigue()
    {
        var segundoProcesado = new TaskCompletionSource();
        var servicio = Crear(async (correo, _, ct) =>
        {
            if (correo == "COLGADO@EXAMPLE.TEST") await Task.Delay(Timeout.Infinite, ct);
            else segundoProcesado.TrySetResult();
        }, limite: TimeSpan.FromMilliseconds(150));

        servicio.Solicitar("COLGADO@EXAMPLE.TEST", Base);
        servicio.Solicitar("SIGUIENTE@EXAMPLE.TEST", Base);
        await servicio.StartAsync(CancellationToken.None);
        try
        {
            await segundoProcesado.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            await servicio.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public void La_cola_llena_descarta_y_avisa_una_sola_vez_por_minuto_sin_datos_personales()
    {
        var reloj = new Reloj();
        var registro = new Registro();
        var servicio = Crear(reloj: reloj, registro: registro); // sin arrancar: nadie consume

        for (var i = 0; i < 300; i++) servicio.Solicitar($"CUENTA{i}@EXAMPLE.TEST", Base);

        var avisos = registro.Entradas.Where(e => e.Nivel == LogLevel.Warning).ToList();
        avisos.Should().ContainSingle("el aviso está acotado: no hay una línea por solicitud descartada");
        avisos[0].Mensaje.Should().NotContain("@").And.NotContain("EXAMPLE");

        reloj.Ahora += TimeSpan.FromMinutes(2);
        servicio.Solicitar("OTRA@EXAMPLE.TEST", Base);
        registro.Entradas.Count(e => e.Nivel == LogLevel.Warning).Should().Be(2, "pasado el minuto vuelve a avisar");
    }

    [Fact]
    public async Task Una_solicitud_descartada_por_cola_llena_no_gasta_el_cupo_de_la_cuenta()
    {
        var procesados = new ConcurrentQueue<string>();
        var servicio = Crear((correo, _, _) => { procesados.Enqueue(correo); return Task.CompletedTask; });
        for (var i = 0; i < 256; i++) servicio.Solicitar($"RELLENO{i}@EXAMPLE.TEST", Base);
        for (var i = 0; i < 5; i++) servicio.Solicitar("VICTIMA@EXAMPLE.TEST", Base); // cola llena: se descartan

        await servicio.StartAsync(CancellationToken.None);
        try
        {
            await EsperarAsync(() => procesados.Count >= 256);
            servicio.Solicitar("VICTIMA@EXAMPLE.TEST", Base);
            await EsperarAsync(() => procesados.Contains("VICTIMA@EXAMPLE.TEST"));
        }
        finally
        {
            await servicio.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public void Una_plaza_devuelta_vuelve_a_valer_en_su_ventana_y_no_en_la_siguiente()
    {
        var reloj = new Reloj();
        var limite = new LimiteSolicitudesPorCuenta(reloj);
        var ventana = limite.Consumir("ANA@EXAMPLE.TEST");
        limite.Consumir("ANA@EXAMPLE.TEST");
        limite.Consumir("ANA@EXAMPLE.TEST");
        limite.HayCupo("ANA@EXAMPLE.TEST").Should().BeFalse("precondición: las tres plazas están gastadas");

        limite.Devolver("ANA@EXAMPLE.TEST", ventana);
        limite.HayCupo("ANA@EXAMPLE.TEST").Should().BeTrue();

        reloj.Ahora += TimeSpan.FromHours(1);
        for (var i = 0; i < LimiteSolicitudesPorCuenta.MaximoPorVentana; i++)
            limite.Consumir("ANA@EXAMPLE.TEST");
        limite.Devolver("ANA@EXAMPLE.TEST", ventana);
        limite.HayCupo("ANA@EXAMPLE.TEST").Should().BeFalse("la plaza era de la ventana anterior");
    }

    [Fact]
    public void Devolver_la_plaza_de_un_correo_sin_ventana_no_hace_nada()
    {
        var limite = new LimiteSolicitudesPorCuenta(new Reloj());

        limite.Devolver("NADIE@EXAMPLE.TEST", 0);

        limite.CuentasEnMemoria.Should().Be(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Un_envio_que_falla_devuelve_su_plaza_y_la_suma_de_intentos_sigue_acotada(bool agotaElTiempo)
    {
        var intentos = 0;
        var servicio = Crear(async (_, _, ct) =>
        {
            Interlocked.Increment(ref intentos);
            if (!agotaElTiempo) throw new IOException("El correo no está disponible.");
            await Task.Delay(Timeout.Infinite, ct);
        }, limite: agotaElTiempo ? TimeSpan.FromMilliseconds(20) : null);
        const int Maximo = LimiteSolicitudesPorCuenta.MaximoPorVentana + LimiteSolicitudesPorCuenta.MaximoDevolucionesPorVentana;

        await servicio.StartAsync(CancellationToken.None);
        try
        {
            await EsperarAsync(() =>
            {
                servicio.Solicitar("ANA@EXAMPLE.TEST", Base);
                return Volatile.Read(ref intentos) >= Maximo;
            });

            for (var i = 0; i < 10; i++)
            {
                servicio.Solicitar("ANA@EXAMPLE.TEST", Base);
                await Task.Delay(20);
            }
        }
        finally
        {
            await servicio.StopAsync(CancellationToken.None);
        }

        intentos.Should().Be(Maximo, "tres plazas y tres devoluciones por correo y hora, por mucho que falle el envío");
    }

    [Fact]
    public async Task Al_parar_se_atiende_lo_que_ya_estaba_encolado()
    {
        var procesados = new ConcurrentQueue<string>();
        var registro = new Registro();
        var servicio = Crear(async (correo, _, ct) =>
        {
            await Task.Delay(20, ct);
            procesados.Enqueue(correo);
        }, registro: registro, plazoAlParar: TimeSpan.FromSeconds(20));
        for (var i = 0; i < 5; i++) servicio.Solicitar($"CUENTA{i}@EXAMPLE.TEST", Base);

        await servicio.StartAsync(CancellationToken.None);
        await servicio.StopAsync(CancellationToken.None);

        procesados.Should().HaveCount(5, "quien pidió el enlace ya vio la respuesta");
        registro.Entradas.Should().BeEmpty();
    }

    [Fact]
    public async Task Al_parar_con_el_correo_colgado_no_se_espera_mas_que_el_plazo_y_se_registra_cuantas_quedan()
    {
        var registro = new Registro();
        var empezada = new TaskCompletionSource();
        var servicio = Crear(async (_, _, ct) =>
        {
            empezada.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
        }, registro: registro, plazoAlParar: TimeSpan.FromMilliseconds(100));
        for (var i = 0; i < 3; i++) servicio.Solicitar($"CUENTA{i}@EXAMPLE.TEST", Base);

        await servicio.StartAsync(CancellationToken.None);
        await empezada.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await servicio.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        var aviso = registro.Entradas.Should().ContainSingle().Which;
        aviso.Nivel.Should().Be(LogLevel.Warning);
        aviso.Mensaje.Should().Contain("3 recuperaciones").And.NotContain("@");
    }

    private static async Task EsperarAsync(Func<bool> condicion)
    {
        var limite = DateTime.UtcNow.AddSeconds(10);
        while (!condicion())
        {
            if (DateTime.UtcNow > limite) throw new TimeoutException("La condición no llegó a cumplirse.");
            await Task.Delay(20);
        }
    }
}
