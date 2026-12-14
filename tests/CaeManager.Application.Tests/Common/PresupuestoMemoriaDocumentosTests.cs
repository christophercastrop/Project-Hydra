using CaeManager.Application.Common;
using FluentAssertions;
using Microsoft.Extensions.Options;
using Xunit;

namespace CaeManager.Application.Tests.Common;

/// <summary>
/// Seguimiento de S-C-3 (OWASP API4:2023, ASVS 4.0.3 V12.1.1, CWE-400): el presupuesto por
/// proceso de bytes de documento en memoria reserva antes de cargar, devuelve una sola vez al
/// desechar (también cuando el trabajo falla), espera acotada y en orden, y al vencer la espera
/// rechaza sin quedarse con nada.
/// </summary>
public class PresupuestoMemoriaDocumentosTests
{
    private const long Maximo = 1000;

    // Guarda de liveness (que el test no se cuelgue si nunca se concede), no una medida de rapidez: el orden
    // y los importes se comprueban aparte. La continuación de la concesión corre en un hilo del pool
    // (RunContinuationsAsynchronously) y, con varios preflights a la vez en la misma máquina, 5 s caducaban
    // sin que el presupuesto fallara.
    private static readonly TimeSpan GuardaDeVida = TimeSpan.FromSeconds(30);

    private static PresupuestoMemoriaDocumentos Crear(TimeSpan? espera = null, TimeProvider? reloj = null) =>
        new(Options.Create(new OpcionesPresupuestoMemoriaDocumentos
        {
            MaximoBytes = Maximo,
            EsperaMaxima = espera ?? TimeSpan.FromSeconds(10)
        }), reloj ?? TimeProvider.System);

    [Fact]
    public async Task Reservar_descuenta_y_desechar_devuelve_una_sola_vez()
    {
        var presupuesto = Crear();

        var reserva = await presupuesto.ReservarAsync(300);
        var otra = await presupuesto.ReservarAsync(200);
        presupuesto.Reservado.Should().Be(500);

        reserva.Dispose();
        reserva.Dispose();

        presupuesto.Reservado.Should().Be(200, "desechar dos veces no devuelve dos veces");
        otra.Dispose();
        presupuesto.Reservado.Should().Be(0);
    }

    [Fact]
    public async Task La_reserva_se_devuelve_aunque_el_trabajo_que_protege_falle()
    {
        var presupuesto = Crear();

        var trabajo = async () =>
        {
            using var reserva = await presupuesto.ReservarAsync(Maximo);
            presupuesto.Reservado.Should().Be(Maximo, "control: la reserva estaba tomada");
            throw new InvalidOperationException("fallo al convertir");
        };

        await trabajo.Should().ThrowExactlyAsync<InvalidOperationException>();
        presupuesto.Reservado.Should().Be(0);
    }

    [Fact]
    public async Task TryReservar_toma_lo_que_cabe_sin_esperar_y_lo_devuelve_al_desechar()
    {
        var presupuesto = Crear(TimeSpan.FromMinutes(1));
        using var ocupado = await presupuesto.ReservarAsync(600);

        presupuesto.TryReservar(400, out var cabe).Should().BeTrue();
        presupuesto.Reservado.Should().Be(Maximo);
        presupuesto.TryReservar(1, out var noCabe).Should().BeFalse("no hay hueco y no espera, aunque la espera máxima sea de un minuto");
        noCabe.Bytes.Should().Be(0);
        presupuesto.Reservado.Should().Be(Maximo, "el rechazo no descuenta nada");
        presupuesto.EnEspera.Should().Be(0, "no se pone en la cola");

        cabe.Dispose();
        presupuesto.Reservado.Should().Be(600);
    }

    /// <summary>
    /// Una reserva viva crece sin esperar y sigue siendo una sola: lo que suma lo devuelven su ReducirA y su Dispose. Sin hueco,
    /// con alguien en la cola o desechada, no crece ni descuenta nada.
    /// </summary>
    [Fact]
    public async Task TryAmpliarA_hace_crecer_la_misma_reserva_sin_esperar_y_sin_contar_dos_veces()
    {
        var presupuesto = Crear(TimeSpan.FromMinutes(1));
        var reserva = await presupuesto.ReservarAsync(100);
        using var ocupado = await presupuesto.ReservarAsync(500);

        reserva.TryAmpliarA(400).Should().BeTrue();
        reserva.Bytes.Should().Be(400);
        presupuesto.Reservado.Should().Be(900, "suma solo lo que faltaba");
        reserva.TryAmpliarA(300).Should().BeTrue("ya la cubre: no cambia");
        reserva.Bytes.Should().Be(400);

        reserva.TryAmpliarA(501).Should().BeFalse("falta un byte");
        reserva.Bytes.Should().Be(400, "no crece a medias");
        presupuesto.Reservado.Should().Be(900);
        presupuesto.EnEspera.Should().Be(0, "crecer no espera");

        reserva.ReducirA(100);
        presupuesto.Reservado.Should().Be(600);

        var enCola = presupuesto.ReservarAsync(450).AsTask();
        reserva.TryAmpliarA(150).Should().BeFalse("no se adelanta a quien espera en la cola");
        presupuesto.Reservado.Should().Be(600);

        reserva.Dispose();
        (await enCola.WaitAsync(GuardaDeVida)).Dispose();
        presupuesto.Reservado.Should().Be(500);
        reserva.TryAmpliarA(200).Should().BeFalse("desechada, no vuelve a descontar");
        presupuesto.Reservado.Should().Be(500);
    }

    /// <summary>Se desecha entre tomar el incremento y confirmarlo: la ampliación devuelve lo tomado y no crece.</summary>
    [Fact]
    public async Task TryAmpliarA_que_pierde_la_carrera_con_Dispose_devuelve_lo_tomado()
    {
        var presupuesto = Crear(TimeSpan.FromMinutes(1));
        var reserva = await presupuesto.ReservarAsync(100);
        reserva.TrasTomarAmpliacion = () =>
        {
            presupuesto.Reservado.Should().Be(400, "control: el incremento ya estaba tomado");
            reserva.Dispose();
        };

        reserva.TryAmpliarA(400).Should().BeFalse();

        reserva.Bytes.Should().Be(0);
        presupuesto.Reservado.Should().Be(0, "lo tomado para crecer se devuelve; lo de la reserva, al desecharla");
    }

    /// <summary>Se reduce entre tomar el incremento y confirmarlo: la ampliación devuelve lo tomado y vuelve a crecer desde lo reducido.</summary>
    [Fact]
    public async Task TryAmpliarA_que_pierde_la_carrera_con_ReducirA_vuelve_a_intentarlo_sin_contar_dos_veces()
    {
        var presupuesto = Crear(TimeSpan.FromMinutes(1));
        var reserva = await presupuesto.ReservarAsync(300);
        var vueltas = 0;
        reserva.TrasTomarAmpliacion = () =>
        {
            if (vueltas++ == 0)
                reserva.ReducirA(100);
        };

        reserva.TryAmpliarA(400).Should().BeTrue();

        vueltas.Should().Be(2, "la primera confirmación falla y se vuelve a tomar desde 100");
        reserva.Bytes.Should().Be(400);
        presupuesto.Reservado.Should().Be(400);
        reserva.Dispose();
        presupuesto.Reservado.Should().Be(0);
    }

    /// <summary>
    /// Dos ampliaciones de la misma reserva a la vez, con hueco para un solo incremento: la segunda espera a la primera, ve la
    /// reserva ya crecida y no toma nada. Sin serializar, la segunda tomaría el incremento otra vez (o recibiría «ocupado»).
    /// </summary>
    [Fact]
    public async Task Dos_TryAmpliarA_concurrentes_no_descuentan_el_incremento_dos_veces()
    {
        var presupuesto = Crear(TimeSpan.FromMinutes(1));
        var reserva = await presupuesto.ReservarAsync(100);
        using var ocupado = await presupuesto.ReservarAsync(500);
        Task<bool>? segunda = null;
        reserva.TrasTomarAmpliacion = () =>
        {
            reserva.TrasTomarAmpliacion = null;
            segunda = Task.Run(() => reserva.TryAmpliarA(400));
            // Tiempo para que la segunda llegue a tomar si nada la detuviera.
            Thread.Sleep(200);
            presupuesto.Reservado.Should().Be(900, "la segunda no ha tomado nada mientras la primera confirma");
        };

        reserva.TryAmpliarA(400).Should().BeTrue();
        (await segunda!.WaitAsync(GuardaDeVida)).Should().BeTrue("ve la reserva ya crecida");

        reserva.Bytes.Should().Be(400);
        presupuesto.Reservado.Should().Be(900);
        reserva.Dispose();
        presupuesto.Reservado.Should().Be(500);
    }

    [Fact]
    public async Task TryReservar_no_recorta_una_peticion_mayor_que_el_presupuesto_y_no_se_adelanta_a_quien_espera()
    {
        var presupuesto = Crear(TimeSpan.FromMinutes(1));

        presupuesto.TryReservar(Maximo + 1, out _).Should().BeFalse("no cabría nunca: se rechaza, no se recorta");
        presupuesto.TryReservar(0, out var vacia).Should().BeTrue();
        vacia.Bytes.Should().Be(0);

        using var ocupado = await presupuesto.ReservarAsync(900);
        var esperando = presupuesto.ReservarAsync(500).AsTask();
        presupuesto.EnEspera.Should().Be(1);
        presupuesto.TryReservar(50, out _).Should().BeFalse("cabría, pero hay una reserva esperando antes");

        ocupado.Dispose();
        (await esperando).Dispose();
        presupuesto.Reservado.Should().Be(0);
    }

    [Fact]
    public async Task Sin_hueco_espera_lo_acotado_y_despues_rechaza_sin_quedarse_nada()
    {
        var presupuesto = Crear(TimeSpan.FromMilliseconds(100));
        using var ocupado = await presupuesto.ReservarAsync(800);

        var reservar = async () => await presupuesto.ReservarAsync(300);

        await reservar.Should().ThrowExactlyAsync<PresupuestoMemoriaAgotadoException>();
        presupuesto.EnEspera.Should().Be(0, "la espera vencida sale de la cola");
        presupuesto.Reservado.Should().Be(800, "el rechazo no descuenta nada");
    }

    [Fact]
    public async Task Una_espera_se_concede_en_cuanto_otra_reserva_devuelve_su_hueco()
    {
        var presupuesto = Crear(reloj: new RelojManual());
        var ocupado = await presupuesto.ReservarAsync(800);

        var esperando = presupuesto.ReservarAsync(300).AsTask();
        esperando.IsCompleted.Should().BeFalse("control: no cabe mientras el otro lo retiene");
        presupuesto.EnEspera.Should().Be(1);

        ocupado.Dispose();

        using var concedida = await esperando.WaitAsync(GuardaDeVida);
        presupuesto.Reservado.Should().Be(300);
        presupuesto.EnEspera.Should().Be(0);
    }

    [Fact]
    public async Task Las_esperas_se_conceden_en_orden_y_una_pequena_no_adelanta_a_una_grande()
    {
        var presupuesto = Crear(reloj: new RelojManual());
        var ocupado = await presupuesto.ReservarAsync(600);

        var grande = presupuesto.ReservarAsync(700).AsTask();
        var pequena = presupuesto.ReservarAsync(100).AsTask();
        presupuesto.EnEspera.Should().Be(2);
        pequena.IsCompleted.Should().BeFalse("cabría, pero hay una espera anterior en la cola");
        grande.IsCompleted.Should().BeFalse();

        ocupado.Dispose();
        using var reservaGrande = await grande.WaitAsync(GuardaDeVida);
        using var reservaPequena = await pequena.WaitAsync(GuardaDeVida);
        presupuesto.Reservado.Should().Be(800);
    }

    [Fact]
    public async Task Al_vencer_la_primera_de_la_cola_se_conceden_las_que_esperaban_detras()
    {
        // Reloj manual: solo vence la espera de la grande; la de la pequeña no vence
        // nunca, así que solo puede salir por la concesión que deja libre la grande.
        var reloj = new RelojManual();
        var presupuesto = Crear(TimeSpan.FromSeconds(10), reloj);
        using var ocupado = await presupuesto.ReservarAsync(600);

        var grande = presupuesto.ReservarAsync(700).AsTask();
        var pequena = presupuesto.ReservarAsync(100).AsTask();
        reloj.Temporizadores.Should().Be(2, "control: cada espera arma su vencimiento");
        pequena.IsCompleted.Should().BeFalse("control: cabría, pero espera detrás de la grande");

        reloj.Vencer(0);

        await grande.Awaiting(t => t).Should().ThrowExactlyAsync<PresupuestoMemoriaAgotadoException>();
        using var reservaPequena = await pequena.WaitAsync(GuardaDeVida);
        presupuesto.Reservado.Should().Be(700);
    }

    [Fact]
    public async Task Una_peticion_mayor_que_el_presupuesto_espera_a_tenerlo_entero_para_ella_sola()
    {
        var presupuesto = Crear(reloj: new RelojManual());
        var ocupado = await presupuesto.ReservarAsync(1);

        var enorme = presupuesto.ReservarAsync(Maximo * 5).AsTask();
        presupuesto.EnEspera.Should().Be(1);
        enorme.IsCompleted.Should().BeFalse("control: con algo reservado no le cabe");

        ocupado.Dispose();
        using var reserva = await enorme.WaitAsync(GuardaDeVida);

        reserva.Bytes.Should().Be(Maximo);
        presupuesto.Reservado.Should().Be(Maximo, "descuenta el presupuesto entero, nunca más");
    }

    [Fact]
    public async Task Reducir_devuelve_lo_que_sobra_y_concede_a_quien_esperaba()
    {
        var presupuesto = Crear(reloj: new RelojManual());
        var reserva = await presupuesto.ReservarAsync(Maximo);
        var esperando = presupuesto.ReservarAsync(600).AsTask();
        presupuesto.EnEspera.Should().Be(1);
        esperando.IsCompleted.Should().BeFalse("control: no cabe mientras la primera retiene el presupuesto entero");

        reserva.ReducirA(400);
        using var concedida = await esperando.WaitAsync(GuardaDeVida);

        reserva.Bytes.Should().Be(400);
        presupuesto.Reservado.Should().Be(1000);
        reserva.Dispose();
        presupuesto.Reservado.Should().Be(600, "al desecharla devuelve solo lo que le quedaba");
    }

    [Fact]
    public async Task Reducir_nunca_amplia_y_tras_desechar_no_devuelve_de_mas()
    {
        var presupuesto = Crear();
        using var otra = await presupuesto.ReservarAsync(300);
        var reserva = await presupuesto.ReservarAsync(500);

        reserva.ReducirA(800);
        reserva.Bytes.Should().Be(500, "reducir por encima de lo reservado no amplía");

        reserva.Dispose();
        reserva.ReducirA(0);
        reserva.Dispose();
        presupuesto.Reservado.Should().Be(300, "lo de otra reserva sigue descontado: nada se devolvió dos veces");
    }

    [Fact]
    public async Task Cancelar_la_espera_la_saca_de_la_cola_sin_descontar()
    {
        var presupuesto = Crear(reloj: new RelojManual());
        using var ocupado = await presupuesto.ReservarAsync(Maximo);
        using var cancelacion = new CancellationTokenSource();

        var esperando = presupuesto.ReservarAsync(10, cancelacion.Token).AsTask();
        presupuesto.EnEspera.Should().Be(1);
        await cancelacion.CancelAsync();

        await esperando.Awaiting(t => t.WaitAsync(GuardaDeVida)).Should().ThrowAsync<OperationCanceledException>();
        presupuesto.EnEspera.Should().Be(0);
        presupuesto.Reservado.Should().Be(Maximo);
    }

    [Fact]
    public async Task Muchas_reservas_concurrentes_nunca_pasan_del_presupuesto_y_lo_devuelven_entero()
    {
        var presupuesto = Crear(reloj: new RelojManual());
        var maximoVisto = 0L;

        var trabajos = Enumerable.Range(0, 64).Select(i => Task.Run(async () =>
        {
            using var reserva = await presupuesto.ReservarAsync(100 + (i % 7) * 50);
            var ahora = presupuesto.Reservado;
            InterlockedMax(ref maximoVisto, ahora);
            await Task.Yield();
        }));
        await Task.WhenAll(trabajos).WaitAsync(GuardaDeVida);

        maximoVisto.Should().BeLessThanOrEqualTo(Maximo).And.BePositive();
        presupuesto.Reservado.Should().Be(0);
        presupuesto.EnEspera.Should().Be(0);
    }

    [Fact]
    public void Los_valores_por_defecto_son_validos_y_un_presupuesto_bajo_el_suelo_no()
    {
        new OpcionesPresupuestoMemoriaDocumentos().SonValidas().Should().BeTrue();
        new OpcionesPresupuestoMemoriaDocumentos().MaximoBytes.Should().Be(512L * 1024 * 1024);
        OpcionesPresupuestoMemoriaDocumentos.MinimoBytes.Should().Be(8L * LimitesArchivoSubido.TamanoMaximoBytes);
        new OpcionesPresupuestoMemoriaDocumentos { MaximoBytes = OpcionesPresupuestoMemoriaDocumentos.MinimoBytes }.SonValidas().Should().BeTrue();
        new OpcionesPresupuestoMemoriaDocumentos { MaximoBytes = OpcionesPresupuestoMemoriaDocumentos.MinimoBytes - 1 }.SonValidas().Should().BeFalse(
            "con menos, una operación sobre un archivo de 10 MiB esperaría a su propia reserva");
        new OpcionesPresupuestoMemoriaDocumentos { EsperaMaxima = TimeSpan.Zero }.SonValidas().Should().BeFalse();
        new OpcionesPresupuestoMemoriaDocumentos { EsperaMaxima = TimeSpan.FromHours(1) }.SonValidas().Should().BeFalse();
    }

    /// <summary>
    /// Reloj que no vence nada solo: cada espera acotada registra su temporizador y el
    /// test decide cuál vence, sin depender de lo rápido que vaya la máquina.
    /// </summary>
    private sealed class RelojManual : TimeProvider
    {
        private readonly List<Temporizador> _temporizadores = [];

        public int Temporizadores
        {
            get { lock (_temporizadores) return _temporizadores.Count; }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var temporizador = new Temporizador(callback, state);
            lock (_temporizadores)
                _temporizadores.Add(temporizador);
            return temporizador;
        }

        public void Vencer(int indice)
        {
            Temporizador temporizador;
            lock (_temporizadores)
                temporizador = _temporizadores[indice];
            temporizador.Disparar();
        }

        private sealed class Temporizador(TimerCallback callback, object? state) : ITimer
        {
            private int _desechado;

            public void Disparar()
            {
                if (Volatile.Read(ref _desechado) == 0)
                    callback(state);
            }

            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose() => Interlocked.Exchange(ref _desechado, 1);

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private static void InterlockedMax(ref long objetivo, long valor)
    {
        long actual;
        while ((actual = Interlocked.Read(ref objetivo)) < valor
               && Interlocked.CompareExchange(ref objetivo, valor, actual) != actual)
        {
        }
    }
}
