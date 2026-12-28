using CaeManager.Application.Common;
using CaeManager.Application.HerramientasPdf;
using CaeManager.Domain.Common;
using CaeManager.Infrastructure.DependencyInjection;
using CaeManager.Infrastructure.HerramientasPdf;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using LanzadorDoble = CaeManager.Web.Tests.HerramientasPdf.UnidorPdfEnProcesoAparteTests.LanzadorDoble;

namespace CaeManager.Web.Tests.HerramientasPdf;

/// <summary>
/// El cliente de Dividir del proceso aparte con un doble del lanzador: qué pide al hijo al abrir y al extraer un tramo (con
/// qué tiempo y qué tope de respuesta), qué decide sin lanzar nada, cómo traduce cada desenlace del hijo (respuesta, fallo,
/// muerte, tiempo agotado) a los códigos de <see cref="ErroresDivisorPdf"/>, y que Unir y Dividir comparten el mismo turno:
/// un hijo de Dividir que no consta terminado desactiva también Unir. Que el proceso real se mata y que su límite de memoria
/// corta lo prueba <see cref="ProcesoAisladoRealTests"/>.
/// </summary>
public sealed class DivisorPdfEnProcesoAparteTests
{
    private static readonly byte[] Original = "%PDF-1.7 original de prueba"u8.ToArray();
    private static readonly byte[] TramoPdf = "%PDF-1.7 tramo"u8.ToArray();

    private readonly OpcionesProcesoHerramientasPdf _opciones = new()
    {
        TiempoMaximoAbrirParaDividir = TimeSpan.FromSeconds(13),
        TiempoMaximoExtraerTramo = TimeSpan.FromSeconds(17),
        EsperaMaximaTurno = TimeSpan.FromMilliseconds(100),
        Anfitrion = "anfitrion-dotnet",
        RutaEnsamblado = "aplicacion.dll",
    };

    private readonly LimitadorProcesosAislados _limitador = new(1);

    private DivisorPdfEnProcesoAparte Divisor(ILanzadorProcesoAislado lanzador) =>
        new(_opciones, _limitador, lanzador, NullLogger<DivisorPdfEnProcesoAparte>.Instance);

    private static SalidaProcesoAislado Terminado(int codigo, byte[] salida) =>
        new(DesenlaceProcesoAislado.Terminado, codigo, salida, 1234);

    private static byte[] Apertura(Result<(int NumeroPaginas, bool EstaFirmado)> resultado)
    {
        using var salida = new MemoryStream();
        ProtocoloProcesoHerramientasPdf.EscribirApertura(salida, resultado);
        return salida.ToArray();
    }

    private static byte[] Tramo(Result<byte[]> resultado)
    {
        using var salida = new MemoryStream();
        ProtocoloProcesoHerramientasPdf.EscribirTramo(salida, resultado);
        return salida.ToArray();
    }

    private static ProtocoloProcesoHerramientasPdf.Peticion Peticion(LanzadorDoble lanzador) =>
        ProtocoloProcesoHerramientasPdf.LeerPeticion(new MemoryStream(lanzador.Entrada!))!;

    /// <summary>Responde a la apertura con 4 páginas sin firma y a cada tramo con <see cref="TramoPdf"/>.</summary>
    private static SalidaProcesoAislado Responder(byte[] entrada) =>
        ProtocoloProcesoHerramientasPdf.LeerPeticion(new MemoryStream(entrada))!.Operacion == ProtocoloProcesoHerramientasPdf.OperacionAbrirParaDividir
            ? Terminado(ProcesoHerramientasPdf.CodigoRespuestaEscrita, Apertura(Result.Exito((4, false))))
            : Terminado(ProcesoHerramientasPdf.CodigoRespuestaEscrita, Tramo(Result.Exito(TramoPdf)));

    [Fact]
    public async Task Abrir_manda_el_original_al_proceso_aparte_con_su_tiempo_y_devuelve_paginas_y_firma()
    {
        var lanzador = new LanzadorDoble(_ => Terminado(ProcesoHerramientasPdf.CodigoRespuestaEscrita, Apertura(Result.Exito((7, true)))));

        var abierto = await Divisor(lanzador).AbrirAsync(Original, CancellationToken.None);

        abierto.Valor.NumeroPaginas.Should().Be(7);
        abierto.Valor.EstaFirmado.Should().BeTrue();
        var peticion = Peticion(lanzador);
        peticion.Operacion.Should().Be(ProtocoloProcesoHerramientasPdf.OperacionAbrirParaDividir);
        peticion.Pdfs.Should().ContainSingle().Which.Should().Equal(Original);
        lanzador.Tiempo.Should().Be(_opciones.TiempoMaximoAbrirParaDividir);
        lanzador.MaximoSalida.Should().Be(ProtocoloProcesoHerramientasPdf.MaximoBytesRespuestaApertura);
        _limitador.Libres.Should().Be(1);
    }

    [Fact]
    public async Task Extraer_un_tramo_lanza_otro_proceso_con_el_original_el_rango_la_cota_y_su_tiempo()
    {
        var lanzador = new LanzadorDoble(Responder);
        using var pdf = (await Divisor(lanzador).AbrirAsync(Original, CancellationToken.None)).Valor;

        var tramo = await pdf.ExtraerPaginasAsync(2, 3, tamanoMaximoBytes: 5000, CancellationToken.None);

        tramo.Valor.Should().Equal(TramoPdf);
        lanzador.Llamadas.Should().Be(2, "abrir y extraer van cada uno a su proceso");
        var peticion = Peticion(lanzador);
        peticion.Operacion.Should().Be(ProtocoloProcesoHerramientasPdf.OperacionExtraerTramo);
        peticion.Pdfs.Should().ContainSingle().Which.Should().Equal(Original, "cada extracción vuelve a abrir el original");
        peticion.Tramo.Should().Be(new ProtocoloProcesoHerramientasPdf.ParametrosTramo(2, 3, 5000));
        lanzador.Tiempo.Should().Be(_opciones.TiempoMaximoExtraerTramo);
        lanzador.MaximoSalida.Should().Be(ProtocoloProcesoHerramientasPdf.MaximoBytesRespuestaTramo(5000));
        _limitador.Libres.Should().Be(1);
    }

    [Fact]
    public async Task Una_cota_por_encima_de_la_del_original_mas_grande_se_recorta_a_esa()
    {
        var lanzador = new LanzadorDoble(Responder);
        using var pdf = (await Divisor(lanzador).AbrirAsync(Original, CancellationToken.None)).Valor;

        await pdf.ExtraerPaginasAsync(1, 1, long.MaxValue, CancellationToken.None);

        Peticion(lanzador).Tramo!.Cota.Should().Be(ProtocoloProcesoHerramientasPdf.MaximaCotaTramo);
        lanzador.MaximoSalida.Should().Be(ProtocoloProcesoHerramientasPdf.MaximoBytesRespuestaTramo(ProtocoloProcesoHerramientasPdf.MaximaCotaTramo));
    }

    [Fact]
    public async Task Lo_que_se_decide_sin_abrir_no_lanza_ningun_proceso()
    {
        var lanzador = new LanzadorDoble(Responder);
        var divisor = Divisor(lanzador);

        (await divisor.AbrirAsync([], CancellationToken.None)).Error.Codigo.Should().Be(ErroresDivisorPdf.Ilegible);
        (await divisor.AbrirAsync(new byte[LimitesDivisionPdf.TamanoMaximoOriginalBytes + 1], CancellationToken.None))
            .Error.Codigo.Should().Be(ErroresDivisorPdf.DemasiadoGrande);
        lanzador.Llamadas.Should().Be(0);

        using var pdf = (await divisor.AbrirAsync(Original, CancellationToken.None)).Valor;
        (await pdf.ExtraerPaginasAsync(0, 1, 5000, CancellationToken.None)).Error.Codigo.Should().Be(ErroresDivisorPdf.RangoInvalido);
        (await pdf.ExtraerPaginasAsync(3, 2, 5000, CancellationToken.None)).Error.Codigo.Should().Be(ErroresDivisorPdf.RangoInvalido);
        (await pdf.ExtraerPaginasAsync(4, 5, 5000, CancellationToken.None)).Error.Codigo.Should().Be(ErroresDivisorPdf.RangoInvalido,
            "el PDF abierto tiene 4 páginas");
        lanzador.Llamadas.Should().Be(1, "solo la apertura llegó al proceso aparte");
    }

    [Fact]
    public async Task Un_fallo_que_el_hijo_responde_llega_con_su_codigo()
    {
        var lanzador = new LanzadorDoble(_ => Terminado(ProcesoHerramientasPdf.CodigoRespuestaEscrita,
            Apertura(Result.Fallo<(int, bool)>(Error.Crear(ErroresDivisorPdf.ConContrasena, "x")))));

        var abierto = await Divisor(lanzador).AbrirAsync(Original, CancellationToken.None);

        abierto.Error.Codigo.Should().Be(ErroresDivisorPdf.ConContrasena);
    }

    private static readonly Dictionary<string, (SalidaProcesoAislado Salida, string Codigo)> CasosDeDesenlace = new()
    {
        ["tiempo agotado"] = (new(DesenlaceProcesoAislado.TiempoAgotado, null, ReadOnlyMemory<byte>.Empty, 1), ErroresDivisorPdf.DemasiadoComplejo),
        ["salida de más"] = (new(DesenlaceProcesoAislado.SalidaDemasiadoGrande, null, ReadOnlyMemory<byte>.Empty, 1), ErroresDivisorPdf.DemasiadoComplejo),
        ["sin memoria"] = (Terminado(ProcesoHerramientasPdf.CodigoSinMemoria, []), ErroresDivisorPdf.DemasiadoComplejo),
        ["muerto por señal"] = (Terminado(137, []), ErroresDivisorPdf.DemasiadoComplejo),
        ["petición inválida"] = (Terminado(ProcesoHerramientasPdf.CodigoPeticionInvalida, []), ErroresDivisorPdf.Ilegible),
        ["respuesta basura"] = (Terminado(ProcesoHerramientasPdf.CodigoRespuestaEscrita, "no es una respuesta"u8.ToArray()), ErroresDivisorPdf.Ilegible),
    };

    public static TheoryData<string, bool> Desenlaces()
    {
        var casos = new TheoryData<string, bool>();
        foreach (var caso in CasosDeDesenlace.Keys)
        {
            casos.Add(caso, false);
            casos.Add(caso, true);
        }

        return casos;
    }

    [Theory]
    [MemberData(nameof(Desenlaces))]
    public async Task Cada_desenlace_del_hijo_al_abrir_y_al_extraer_sale_como_un_codigo_y_suelta_el_turno(string caso, bool alExtraer)
    {
        var (salida, codigo) = CasosDeDesenlace[caso];
        // Al extraer, la apertura responde bien y el desenlace es el del segundo proceso.
        var lanzador = new LanzadorDoble(entrada => alExtraer ? TramoODesenlace(entrada, salida) : salida);
        var divisor = Divisor(lanzador);

        var resultado = alExtraer
            ? await ExtraerAsync(divisor)
            : (await divisor.AbrirAsync(Original, CancellationToken.None)).Error;

        resultado.Codigo.Should().Be(codigo, caso);
        _limitador.Libres.Should().Be(1, "con el hijo terminado el turno se suelta siempre");
        _limitador.Degradado.Should().BeFalse(caso);
    }

    private static SalidaProcesoAislado TramoODesenlace(byte[] entrada, SalidaProcesoAislado desenlace) =>
        ProtocoloProcesoHerramientasPdf.LeerPeticion(new MemoryStream(entrada))!.Operacion == ProtocoloProcesoHerramientasPdf.OperacionAbrirParaDividir
            ? Responder(entrada)
            : desenlace;

    private static async Task<Error> ExtraerAsync(DivisorPdfEnProcesoAparte divisor)
    {
        using var pdf = (await divisor.AbrirAsync(Original, CancellationToken.None)).Valor;
        return (await pdf.ExtraerPaginasAsync(1, 2, 5000, CancellationToken.None)).Error;
    }

    [Fact]
    public async Task Un_tramo_que_pasa_de_su_cota_es_ilegible_aunque_el_hijo_lo_mande()
    {
        var lanzador = new LanzadorDoble(Responder);
        using var pdf = (await Divisor(lanzador).AbrirAsync(Original, CancellationToken.None)).Valor;

        var tramo = await pdf.ExtraerPaginasAsync(1, 1, tamanoMaximoBytes: TramoPdf.Length - 1, CancellationToken.None);

        tramo.Error.Codigo.Should().Be(ErroresDivisorPdf.Ilegible);
    }

    [Fact]
    public async Task Si_el_hijo_de_una_extraccion_no_consta_terminado_el_turno_se_retiene_y_la_herramienta_queda_desactivada()
    {
        var lanzador = new LanzadorDoble(entrada =>
            ProtocoloProcesoHerramientasPdf.LeerPeticion(new MemoryStream(entrada))!.Operacion == ProtocoloProcesoHerramientasPdf.OperacionAbrirParaDividir
                ? Responder(entrada)
                : throw new ProcesoAisladoSinTerminarException(4321));
        var divisor = Divisor(lanzador);
        var abierto = (await divisor.AbrirAsync(Original, CancellationToken.None)).Valor;

        var extraer = () => abierto.ExtraerPaginasAsync(1, 2, 5000, CancellationToken.None);

        await extraer.Should().ThrowAsync<EntradaPdfRetenidaException>("quien reservó memoria para el original tampoco la devuelve");
        _limitador.Libres.Should().Be(0);
        _limitador.Degradado.Should().BeTrue();
    }

    [Fact]
    public async Task Al_cancelar_no_se_espera_a_que_el_lanzador_confirme_mas_que_la_espera_de_cancelacion()
    {
        // Quien cancela es el cierre del circuito, que espera 10 s a la operación en vuelo y luego dispone el scope. Un
        // lanzador que no confirma la muerte del hijo no puede retener la operación hasta el tiempo de la extracción más su
        // margen: se abandona en cuanto vence la espera de cancelación, con el turno retenido como cualquier hijo sin confirmar.
        // Sin volver nunca, pasado después el tope de siempre (aquí 4 s, más que los 3 s que se dan a la apertura cancelada:
        // esperar el tope haría fallar la medida), la herramienta se desactiva como con cualquier hijo que no consta terminado.
        var lanzador = new LanzadorQueTarda(confirmaTras: null);
        var abrir = await CancelarYMedirAsync(lanzador, TimeSpan.FromSeconds(4));

        var retenida = (await abrir.Should().ThrowAsync<EntradaPdfRetenidaException>(
            "el hijo no consta muerto: quien reservó memoria para el PDF la retiene")).Which;
        var reserva = new Reserva();
        retenida.RetenerHastaQueTermine(reserva);
        _limitador.Libres.Should().Be(0, "el turno no se suelta sin confirmar la muerte del hijo");
        _limitador.Degradado.Should().BeFalse("hasta que vence el tope de siempre, el lanzador aún puede confirmar");
        var plazo = DateTime.UtcNow.AddSeconds(8);
        while (!_limitador.Degradado && DateTime.UtcNow < plazo)
            await Task.Delay(20);
        _limitador.Degradado.Should().BeTrue();
        (await reserva.SeDevuelveAsync(TimeSpan.FromMilliseconds(300))).Should().BeFalse("no consta que terminara, y puede seguir con el PDF");
    }

    [Fact]
    public async Task Al_cancelar_una_muerte_lenta_que_el_lanzador_acaba_confirmando_no_desactiva_la_herramienta()
    {
        // El hijo tarda en morir más que la espera de cancelación pero menos que el tope: quien llama ya se fue, y el turno se
        // suelta cuando el lanzador lo confirma, sin dejar la instancia sin Unir ni Dividir hasta reiniciarla.
        var lanzador = new LanzadorQueTarda(confirmaTras: TimeSpan.FromMilliseconds(800));
        var abrir = await CancelarYMedirAsync(lanzador, TimeSpan.FromMinutes(10));

        var retenida = (await abrir.Should().ThrowAsync<EntradaPdfRetenidaException>("al irse, aún no constaba muerto")).Which;
        var reserva = new Reserva();
        // Como la relanza la unión, que además dice qué archivos.
        new EntradaPdfRetenidaException([0], retenida).RetenerHastaQueTermine(reserva);
        var plazo = DateTime.UtcNow.AddSeconds(5);
        while (_limitador.Libres == 0 && DateTime.UtcNow < plazo)
            await Task.Delay(20);
        _limitador.Libres.Should().Be(1);
        _limitador.Degradado.Should().BeFalse();
        (await reserva.SeDevuelveAsync(TimeSpan.FromSeconds(5))).Should().BeTrue("el proceso terminó: unas pocas así agotarían la memoria de la instancia");
    }

    private sealed class Reserva : IDisposable
    {
        private readonly TaskCompletionSource _devuelta = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Dispose() => _devuelta.TrySetResult();

        public async Task<bool> SeDevuelveAsync(TimeSpan plazo) => await Task.WhenAny(_devuelta.Task, Task.Delay(plazo)) == _devuelta.Task;
    }

    /// <summary>
    /// Abre con un lanzador que tarda, cancela en cuanto arranca y devuelve la espera de la apertura, que tiene que acabar en
    /// menos de 3 s desde la cancelación con una espera de cancelación de 200 ms.
    /// </summary>
    private async Task<Func<Task>> CancelarYMedirAsync(LanzadorQueTarda lanzador, TimeSpan tiempoMaximo)
    {
        var opciones = _opciones with
        {
            TiempoMaximoAbrirParaDividir = tiempoMaximo,
            MargenConfirmacionTerminado = TimeSpan.Zero,
            EsperaConfirmacionAlCancelar = TimeSpan.FromMilliseconds(200),
        };
        var divisor = new DivisorPdfEnProcesoAparte(opciones, _limitador, lanzador, NullLogger<DivisorPdfEnProcesoAparte>.Instance);
        using var cancelar = new CancellationTokenSource();

        var abrir = divisor.AbrirAsync(Original, cancelar.Token);
        await lanzador.Lanzado.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await cancelar.CancelAsync();
        var reloj = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            await abrir.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (EntradaPdfRetenidaException)
        {
        }

        reloj.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(3), "el cierre del circuito solo espera 10 s");
        return () => abrir;
    }

    /// <summary>
    /// Un lanzador que no atiende la cancelación: o no vuelve nunca (el sistema no deja matar al hijo), o confirma la muerte
    /// del hijo pasado <c>confirmaTras</c> y relanza la cancelación, como el de verdad.
    /// </summary>
    private sealed class LanzadorQueTarda(TimeSpan? confirmaTras) : ILanzadorProcesoAislado
    {
        public TaskCompletionSource Lanzado { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<SalidaProcesoAislado> EjecutarAsync(System.Diagnostics.ProcessStartInfo inicio, Func<Stream, CancellationToken, Task> escribirEntrada,
            TimeSpan tiempoMaximo, int maximoBytesSalida, CancellationToken cancellationToken, SeguimientoProcesoAislado? seguimiento = null)
        {
            seguimiento?.Arrancado(4321);
            Lanzado.TrySetResult();
            if (confirmaTras is not { } retraso)
                return await new TaskCompletionSource<SalidaProcesoAislado>().Task;

            await Task.Delay(retraso, CancellationToken.None);
            seguimiento?.ConfirmarTerminado();
            throw new OperationCanceledException(cancellationToken);
        }
    }

    [Fact]
    public async Task Si_el_hijo_de_Dividir_no_consta_terminado_Unir_pide_reintentar_sin_lanzar_nada()
    {
        // El mismo limitador para las dos, como en la composición real: un solo hijo a la vez en la instancia.
        var deDividir = new LanzadorDoble(_ => throw new ProcesoAisladoSinTerminarException(4321));
        var deUnir = new LanzadorDoble(_ => Terminado(0, []));
        var unidor = new UnidorPdfEnProcesoAparte(_opciones, _limitador, deUnir, NullLogger<UnidorPdfEnProcesoAparte>.Instance);

        var abrir = () => Divisor(deDividir).AbrirAsync(Original, CancellationToken.None);
        await abrir.Should().ThrowAsync<EntradaPdfRetenidaException>();

        var unir = () => unidor.UnirAsync([Original, Original], CancellationToken.None);
        await unir.Should().ThrowAsync<PresupuestoMemoriaAgotadoException>("Unir queda desactivada con el hijo de Dividir quizá vivo");
        deUnir.Llamadas.Should().Be(0);
    }

    [Fact]
    public async Task Mientras_Unir_tiene_el_turno_Dividir_espera_y_pide_reintentar_sin_lanzar_nada()
    {
        var lanzador = new LanzadorDoble(Responder);
        using var deUnir = await _limitador.EntrarAsync(TimeSpan.Zero, CancellationToken.None);

        var abrir = () => Divisor(lanzador).AbrirAsync(Original, CancellationToken.None);

        await abrir.Should().ThrowAsync<PresupuestoMemoriaAgotadoException>();
        lanzador.Llamadas.Should().Be(0);
    }

    [Fact]
    public async Task En_la_composicion_real_Unir_Dividir_y_las_subidas_reciben_el_mismo_limitador()
    {
        // Los registros de verdad de AddInfrastructure, con un lanzador doble: si cada herramienta recibiera su propio
        // limitador, degradar el registrado no impediría que lanzaran.
        var reales = new ServiceCollection();
        reales.AddInfrastructure(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(), new EntornoFalso());
        Type[] tipos = [typeof(OpcionesProcesoHerramientasPdf), typeof(LimitadorProcesosAislados), typeof(IUnidorPdf), typeof(IDivisorPdf), typeof(ICombinadorPdfSubida)];
        IServiceCollection servicios = new ServiceCollection();
        foreach (var registro in reales.Where(s => tipos.Contains(s.ServiceType)))
            servicios.Add(registro);
        var lanzador = new LanzadorDoble(_ => Terminado(0, []));
        servicios.AddSingleton<ILanzadorProcesoAislado>(lanzador);
        servicios.AddLogging();
        using var proveedor = servicios.BuildServiceProvider();

        var turno = await proveedor.GetRequiredService<LimitadorProcesosAislados>().EntrarAsync(TimeSpan.Zero, CancellationToken.None);
        turno!.RetenerPorHijoSinConfirmar();

        var abrir = () => proveedor.GetRequiredService<IDivisorPdf>().AbrirAsync(Original, CancellationToken.None);
        var inspeccionar = () => proveedor.GetRequiredService<IUnidorPdf>().InspeccionarAsync(Original, CancellationToken.None);
        await abrir.Should().ThrowAsync<PresupuestoMemoriaAgotadoException>();
        await inspeccionar.Should().ThrowAsync<PresupuestoMemoriaAgotadoException>();
        var subir = () => proveedor.GetRequiredService<ICombinadorPdfSubida>().CombinarAsync(
            1, Original.Length, (_, _) => Task.FromResult(Original), true, null, CancellationToken.None);
        await subir.Should().ThrowAsync<PresupuestoMemoriaAgotadoException>();
        lanzador.Llamadas.Should().Be(0, "las tres operaciones ven el limitador registrado, ya degradado");
    }

    private sealed class EntornoFalso : Microsoft.Extensions.Hosting.IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Testing";
        public string ApplicationName { get; set; } = "CaeManager";
        public string ContentRootPath { get; set; } = Path.GetTempPath();
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } =
            new Microsoft.Extensions.FileProviders.NullFileProvider();
    }
}
