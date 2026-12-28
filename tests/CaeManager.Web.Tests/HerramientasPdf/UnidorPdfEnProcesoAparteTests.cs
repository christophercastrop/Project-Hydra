using System.Diagnostics;
using CaeManager.Application.Common;
using CaeManager.Application.HerramientasPdf;
using CaeManager.Domain.Common;
using CaeManager.Infrastructure.DependencyInjection;
using CaeManager.Infrastructure.HerramientasPdf;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CaeManager.Web.Tests.HerramientasPdf;

/// <summary>
/// El cliente del proceso aparte con un doble del lanzador: qué lanza (entorno vacío y límite de memoria), qué le escribe,
/// cómo traduce cada desenlace (tiempo agotado, muerte, respuesta que no cuadra) a los códigos de <see cref="ErroresUnirPdf"/>
/// y cómo gestiona el turno. Que el proceso real se mata y que el límite de memoria corta lo prueba
/// <see cref="ProcesoAisladoRealTests"/>.
/// </summary>
public sealed class UnidorPdfEnProcesoAparteTests
{
    private static readonly byte[] PdfA = "%PDF-1.4 A"u8.ToArray();
    private static readonly byte[] PdfB = "%PDF-1.4 B"u8.ToArray();

    private readonly OpcionesProcesoHerramientasPdf _opciones = new()
    {
        MemoriaMaximaBytes = 300L * 1024 * 1024,
        TiempoMaximoInspeccionar = TimeSpan.FromSeconds(7),
        TiempoMaximoUnir = TimeSpan.FromSeconds(11),
        EsperaMaximaTurno = TimeSpan.FromMilliseconds(100),
        Anfitrion = "anfitrion-dotnet",
        RutaEnsamblado = "aplicacion.dll",
    };

    private readonly LimitadorProcesosAislados _limitador = new(1);

    private UnidorPdfEnProcesoAparte Unidor(LanzadorDoble lanzador) =>
        new(_opciones, _limitador, lanzador, NullLogger<UnidorPdfEnProcesoAparte>.Instance);

    private static SalidaProcesoAislado Terminado(int codigo, byte[] salida) =>
        new(DesenlaceProcesoAislado.Terminado, codigo, salida, 1234);

    private static byte[] Inspeccion(Result<InfoPdfParaUnir> resultado)
    {
        using var salida = new MemoryStream();
        ProtocoloProcesoHerramientasPdf.EscribirInspeccion(salida, resultado);
        return salida.ToArray();
    }

    private static byte[] Union(Result<PdfUnido> resultado)
    {
        using var salida = new MemoryStream();
        ProtocoloProcesoHerramientasPdf.EscribirUnion(salida, resultado);
        return salida.ToArray();
    }

    [Fact]
    public async Task Inspeccionar_manda_el_PDF_al_proceso_aparte_con_su_tiempo_y_devuelve_lo_que_responde()
    {
        var lanzador = new LanzadorDoble(_ => Terminado(0, Inspeccion(Result.Exito(new InfoPdfParaUnir(3, true, 4096)))));

        var resultado = await Unidor(lanzador).InspeccionarAsync(PdfA, CancellationToken.None);

        resultado.Valor.Should().Be(new InfoPdfParaUnir(3, true, 4096));
        var peticion = ProtocoloProcesoHerramientasPdf.LeerPeticion(new MemoryStream(lanzador.Entrada!))!;
        peticion.Operacion.Should().Be(ProtocoloProcesoHerramientasPdf.OperacionInspeccionar);
        peticion.Pdfs.Should().ContainSingle().Which.Should().Equal(PdfA);
        lanzador.Tiempo.Should().Be(_opciones.TiempoMaximoInspeccionar);
        lanzador.MaximoSalida.Should().Be(ProtocoloProcesoHerramientasPdf.MaximoBytesRespuestaInspeccion);
    }

    [Fact]
    public async Task Unir_manda_los_PDF_en_orden_y_devuelve_el_unido()
    {
        var lanzador = new LanzadorDoble(_ => Terminado(0, Union(Result.Exito(new PdfUnido("%PDF-1.4 unido"u8.ToArray(), 5)))));

        var resultado = await Unidor(lanzador).UnirAsync([PdfB, PdfA], CancellationToken.None);

        resultado.Valor.NumeroPaginas.Should().Be(5);
        resultado.Valor.Contenido.Should().Equal("%PDF-1.4 unido"u8.ToArray());
        var peticion = ProtocoloProcesoHerramientasPdf.LeerPeticion(new MemoryStream(lanzador.Entrada!))!;
        peticion.Operacion.Should().Be(ProtocoloProcesoHerramientasPdf.OperacionUnir);
        peticion.Pdfs.Should().HaveCount(2);
        peticion.Pdfs[0].Should().Equal(PdfB);
        peticion.Pdfs[1].Should().Equal(PdfA);
        lanzador.Tiempo.Should().Be(_opciones.TiempoMaximoUnir);
        lanzador.MaximoSalida.Should().Be(ProtocoloProcesoHerramientasPdf.MaximoBytesRespuestaUnion);
    }

    [Fact]
    public void Lanza_la_aplicacion_en_modo_proceso_aparte_con_el_limite_de_memoria_y_sin_heredar_el_entorno()
    {
        var inicio = UnidorPdfEnProcesoAparte.Inicio(_opciones);

        inicio.FileName.Should().Be("anfitrion-dotnet");
        inicio.ArgumentList.Should().Equal("aplicacion.dll", ProcesoHerramientasPdf.Argumento);
        inicio.Environment["DOTNET_GCHeapHardLimit"].Should().Be("0x12C00000", "300 MB en hexadecimal, como lo lee el runtime");
        inicio.Environment["DOTNET_gcServer"].Should().Be("0");
        inicio.Environment.Keys.Should().BeSubsetOf(
            ["PATH", "LANG", "LC_ALL", "SystemRoot", "windir", "DOTNET_GCHeapHardLimit", "DOTNET_gcServer", "DOTNET_gcConcurrent"],
            "el proceso aparte no recibe cadenas de conexión ni claves del entorno de la aplicación");
    }

    [Fact]
    public void El_anfitrion_por_defecto_es_el_dotnet_del_runtime_que_corre()
    {
        File.Exists(OpcionesProcesoHerramientasPdf.AnfitrionDotnet()).Should().BeTrue();
    }

    private static readonly Dictionary<string, (SalidaProcesoAislado Salida, string Codigo)> CasosDeDesenlace = new()
    {
        ["tiempo agotado"] = (new(DesenlaceProcesoAislado.TiempoAgotado, null, ReadOnlyMemory<byte>.Empty, 1), ErroresUnirPdf.DemasiadoComplejo),
        ["salida de más"] = (new(DesenlaceProcesoAislado.SalidaDemasiadoGrande, null, ReadOnlyMemory<byte>.Empty, 1), ErroresUnirPdf.DemasiadoComplejo),
        ["sin memoria"] = (Terminado(ProcesoHerramientasPdf.CodigoSinMemoria, []), ErroresUnirPdf.DemasiadoComplejo),
        ["muerto por señal"] = (Terminado(137, []), ErroresUnirPdf.DemasiadoComplejo),
        ["petición inválida"] = (Terminado(ProcesoHerramientasPdf.CodigoPeticionInvalida, []), ErroresUnirPdf.Ilegible),
        ["respuesta vacía"] = (Terminado(0, []), ErroresUnirPdf.Ilegible),
        ["respuesta basura"] = (Terminado(0, "no es una respuesta"u8.ToArray()), ErroresUnirPdf.Ilegible),
        ["código fuera de la lista"] = (Terminado(0, [1, 99]), ErroresUnirPdf.Ilegible),
        ["páginas fuera de tope"] = (Terminado(0, Inspeccion(Result.Exito(new InfoPdfParaUnir(LimitesUnionPdf.MaximoPaginasTotales + 1, false)))), ErroresUnirPdf.Ilegible),
        ["estructura fuera de tope"] = (Terminado(0, Inspeccion(Result.Exito(new InfoPdfParaUnir(1, false, LimitesUnionPdf.MaximoBytesEstructuraPorPdf + 1)))), ErroresUnirPdf.Ilegible),
        ["fallo del motor"] = (Terminado(0, Inspeccion(Result.Fallo<InfoPdfParaUnir>(Error.Crear(ErroresUnirPdf.ConContrasena, "x")))), ErroresUnirPdf.ConContrasena),
    };

    public static TheoryData<string> Desenlaces()
    {
        var casos = new TheoryData<string>();
        foreach (var caso in CasosDeDesenlace.Keys)
            casos.Add(caso);
        return casos;
    }

    [Theory]
    [MemberData(nameof(Desenlaces))]
    public async Task Cada_desenlace_del_proceso_aparte_sale_como_un_codigo_de_entrada(string caso)
    {
        var (salida, codigo) = CasosDeDesenlace[caso];
        var resultado = await Unidor(new LanzadorDoble(_ => salida)).InspeccionarAsync(PdfA, CancellationToken.None);

        resultado.EsFallido.Should().BeTrue(caso);
        resultado.Error.Codigo.Should().Be(codigo, caso);
        _limitador.Libres.Should().Be(1, "con el hijo terminado el turno se suelta siempre");
        _limitador.Degradado.Should().BeFalse(caso);
    }

    [Fact]
    public async Task Inspeccionar_para_firmar_usa_su_operacion_y_admite_hasta_dos_mil_paginas()
    {
        var paginas = LimitesUnionPdf.MaximoPaginasFirmaEnCampo;
        var lanzador = new LanzadorDoble(_ => Terminado(0, Inspeccion(Result.Exito(new InfoPdfParaUnir(paginas, true, 4096)))));

        var resultado = await Unidor(lanzador).InspeccionarParaFirmarAsync(PdfA, CancellationToken.None);

        resultado.Valor.Should().Be(new InfoPdfParaUnir(paginas, true, 4096));
        ProtocoloProcesoHerramientasPdf.LeerPeticion(new MemoryStream(lanzador.Entrada!))!.Operacion
            .Should().Be(ProtocoloProcesoHerramientasPdf.OperacionInspeccionarParaFirmar);
        lanzador.Tiempo.Should().Be(_opciones.TiempoMaximoInspeccionar);

        var pasado = new LanzadorDoble(_ => Terminado(0, Inspeccion(Result.Exito(new InfoPdfParaUnir(paginas + 1, false)))));
        (await Unidor(pasado).InspeccionarParaFirmarAsync(PdfA, CancellationToken.None))
            .Error.Codigo.Should().Be(ErroresUnirPdf.Ilegible);
    }

    [Fact]
    public async Task Inspeccionar_para_firmar_distingue_el_plazo_agotado_del_PDF_demasiado_complejo()
    {
        foreach (var (caso, codigo) in new[]
        {
            ("tiempo agotado", ErroresUnirPdf.TiempoAgotado),
            ("salida de más", ErroresUnirPdf.DemasiadoComplejo),
            ("sin memoria", ErroresUnirPdf.DemasiadoComplejo),
        })
        {
            var resultado = await Unidor(new LanzadorDoble(_ => CasosDeDesenlace[caso].Salida))
                .InspeccionarParaFirmarAsync(PdfA, CancellationToken.None);

            resultado.Error.Codigo.Should().Be(codigo, caso);
            _limitador.Libres.Should().Be(1, caso);
        }
    }

    [Fact]
    public async Task Un_archivo_de_mas_del_tope_de_bytes_no_lanza_el_proceso_y_se_dice_que_es_grande()
    {
        var lanzador = new LanzadorDoble(_ => throw new InvalidOperationException("no debe lanzarse"));

        var resultado = await Unidor(lanzador).InspeccionarParaFirmarAsync(
            new byte[LimitesUnionPdf.TamanoMaximoTotalBytes + 1], CancellationToken.None);

        resultado.Error.Codigo.Should().Be(ErroresUnirPdf.DemasiadoGrande);
    }

    [Fact]
    public async Task Una_union_cuya_longitud_no_cuadra_con_lo_recibido_es_ilegible()
    {
        var union = Union(Result.Exito(new PdfUnido("%PDF-1.4 unido"u8.ToArray(), 2)));

        var resultado = await Unidor(new LanzadorDoble(_ => Terminado(0, union[..^1]))).UnirAsync([PdfA, PdfB], CancellationToken.None);

        resultado.Error.Codigo.Should().Be(ErroresUnirPdf.Ilegible);
    }

    [Fact]
    public async Task Una_union_cuyo_contenido_no_empieza_como_un_PDF_es_ilegible()
    {
        // Longitud y páginas cuadran; lo único que falla es la cabecera: «%PDF» sin el guion no es la de un PDF.
        var union = Union(Result.Exito(new PdfUnido("%PDF unido"u8.ToArray(), 2)));

        var resultado = await Unidor(new LanzadorDoble(_ => Terminado(0, union))).UnirAsync([PdfA, PdfB], CancellationToken.None);

        resultado.Error.Codigo.Should().Be(ErroresUnirPdf.Ilegible);
    }

    [Fact]
    public async Task Con_el_hijo_terminado_el_turno_se_suelta_y_la_herramienta_sigue_activa()
    {
        var lanzador = new LanzadorDoble(_ => Terminado(0, Union(Result.Exito(new PdfUnido("%PDF-1.4 unido"u8.ToArray(), 2)))));

        await Unidor(lanzador).UnirAsync([PdfA, PdfB], CancellationToken.None);
        var segunda = await Unidor(lanzador).UnirAsync([PdfA, PdfB], CancellationToken.None);

        segunda.EsExitoso.Should().BeTrue();
        lanzador.Llamadas.Should().Be(2);
        _limitador.Libres.Should().Be(1);
        _limitador.Degradado.Should().BeFalse();
    }

    [Fact]
    public async Task Si_no_se_confirma_que_el_hijo_termino_el_turno_no_se_suelta_y_la_herramienta_queda_desactivada()
    {
        // Falló Kill, o el hijo no salió en el margen tras matarlo: el lanzador no puede confirmar su muerte.
        var registro = new RegistroDoble();
        var lanzador = new LanzadorDoble(_ => throw new ProcesoAisladoSinTerminarException(4321));
        var unidor = new UnidorPdfEnProcesoAparte(_opciones, _limitador, lanzador, registro);

        var unir = () => unidor.UnirAsync([PdfA, PdfB], CancellationToken.None);

        await unir.Should().ThrowAsync<EntradaPdfRetenidaException>("quien reservó memoria para los PDF tampoco la devuelve");
        _limitador.Libres.Should().Be(0, "el hijo quizá vivo conserva su hueco: otro proceso no puede ocuparlo");
        _limitador.Degradado.Should().BeTrue();
        (await _limitador.EntrarAsync(TimeSpan.Zero, CancellationToken.None)).Should().BeNull("ningún otro proceso recibe turno");
        registro.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Critical)
            .Which.Mensaje.Should().Contain("4321").And.NotContain("%PDF", "sin datos de los Documentos");
    }

    [Fact]
    public async Task Desactivada_la_herramienta_una_union_posterior_pide_reintentar_en_el_acto_sin_lanzar_nada()
    {
        var lanzador = new LanzadorDoble(_ => throw new ProcesoAisladoSinTerminarException(4321));
        // Una espera de turno larga: si la unión posterior esperase turno en vez de responder en el acto, el test vencería.
        var opciones = _opciones with { EsperaMaximaTurno = TimeSpan.FromMinutes(5) };
        var unidor = new UnidorPdfEnProcesoAparte(opciones, _limitador, lanzador, NullLogger<UnidorPdfEnProcesoAparte>.Instance);
        await unidor.Invoking(u => u.UnirAsync([PdfA, PdfB], CancellationToken.None)).Should().ThrowAsync<EntradaPdfRetenidaException>();

        var unir = () => unidor.UnirAsync([PdfA, PdfB], CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        var inspeccionar = () => unidor.InspeccionarAsync(PdfA, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        await unir.Should().ThrowAsync<PresupuestoMemoriaAgotadoException>();
        await inspeccionar.Should().ThrowAsync<PresupuestoMemoriaAgotadoException>();
        lanzador.Llamadas.Should().Be(1, "solo la unión que degradó llegó a lanzar");
    }

    [Fact]
    public async Task Si_el_hijo_no_se_confirma_terminado_y_el_llamante_cancelo_gana_la_entrada_retenida_y_la_herramienta_queda_desactivada()
    {
        using var cancelacion = new CancellationTokenSource();
        var lanzador = new LanzadorDoble(_ =>
        {
            cancelacion.Cancel();
            throw new ProcesoAisladoSinTerminarException(4321);
        });

        var inspeccionar = () => Unidor(lanzador).InspeccionarAsync(PdfA, cancelacion.Token);

        await inspeccionar.Should().ThrowAsync<EntradaPdfRetenidaException>("una cancelación haría que el llamante devolviera la memoria de los PDF");
        _limitador.Libres.Should().Be(0);
        _limitador.Degradado.Should().BeTrue();
    }

    [Fact]
    public async Task Si_el_lanzador_lanza_cualquier_otra_excepcion_sin_confirmar_la_muerte_el_turno_se_retiene()
    {
        // Por ejemplo, un fallo del proveedor de registro mientras confirmaba: no es una ProcesoAisladoSinTerminarException.
        var lanzador = new LanzadorDoble(_ => throw new InvalidOperationException("el registro falló")) { SinConfirmar = true };

        var unir = () => Unidor(lanzador).UnirAsync([PdfA, PdfB], CancellationToken.None);

        await unir.Should().ThrowAsync<EntradaPdfRetenidaException>();
        _limitador.Libres.Should().Be(0, "sin confirmación positiva el turno no se suelta, sea cual sea la excepción");
        _limitador.Degradado.Should().BeTrue();
    }

    [Fact]
    public async Task Si_el_lanzador_confirma_la_muerte_y_luego_lanza_el_turno_se_suelta_y_la_excepcion_sigue()
    {
        var lanzador = new LanzadorDoble(_ => throw new InvalidOperationException("fallo con el hijo ya muerto"));

        var unir = () => Unidor(lanzador).UnirAsync([PdfA, PdfB], CancellationToken.None);

        await unir.Should().ThrowAsync<InvalidOperationException>();
        _limitador.Libres.Should().Be(1);
        _limitador.Degradado.Should().BeFalse();
    }

    [Fact]
    public async Task Un_registro_que_falla_al_desactivar_la_herramienta_no_suelta_el_turno()
    {
        var lanzador = new LanzadorDoble(_ => throw new ProcesoAisladoSinTerminarException(4321));
        var unidor = new UnidorPdfEnProcesoAparte(_opciones, _limitador, lanzador, new RegistroDoble { Fallar = true });

        var unir = () => unidor.UnirAsync([PdfA, PdfB], CancellationToken.None);

        await unir.Should().ThrowAsync<EntradaPdfRetenidaException>();
        _limitador.Libres.Should().Be(0);
        _limitador.Degradado.Should().BeTrue();
    }

    [Fact]
    public async Task Si_el_lanzador_se_bloquea_antes_de_devolver_su_tarea_la_espera_exterior_lo_acota_y_el_turno_se_retiene()
    {
        // Como un Process.Start que no vuelve: el bloqueo es síncrono, antes de que exista ninguna tarea que esperar.
        using var bloqueo = new ManualResetEventSlim();
        var registro = new RegistroDoble();
        var lanzador = new LanzadorDoble(_ => Terminado(0, [])) { Bloqueo = bloqueo };
        var opciones = _opciones with { TiempoMaximoInspeccionar = TimeSpan.FromMilliseconds(50), MargenConfirmacionTerminado = TimeSpan.FromMilliseconds(50) };
        var unidor = new UnidorPdfEnProcesoAparte(opciones, _limitador, lanzador, registro);
        try
        {
            // En otro hilo: si el unidor volviera a bloquearse en el tramo síncrono, el test vencería en vez de colgarse.
            var inspeccionar = () => Task.Run(() => unidor.InspeccionarAsync(PdfA, CancellationToken.None)).WaitAsync(TimeSpan.FromSeconds(10));

            await inspeccionar.Should().ThrowAsync<EntradaPdfRetenidaException>("un TimeoutException diría que la espera exterior no cubrió el bloqueo");
            _limitador.Libres.Should().Be(0);
            _limitador.Degradado.Should().BeTrue();
            registro.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Critical).Which.Mensaje.Should().Contain("no consta que llegara a arrancar");
        }
        finally
        {
            bloqueo.Set();
        }
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public void Con_capacidad_mayor_que_uno_no_se_construye(int capacidad)
    {
        // Con más de un turno, otro podría degradar la instancia entre la comprobación del limitador y el lanzamiento.
        var construir = () => new UnidorPdfEnProcesoAparte(
            _opciones, new LimitadorProcesosAislados(capacidad), new LanzadorDoble(_ => Terminado(0, [])),
            NullLogger<UnidorPdfEnProcesoAparte>.Instance);

        construir.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("limitador");
    }

    [Theory]
    [InlineData(null, 2)]
    [InlineData("0", 1)]
    [InlineData("3", 3)]
    [InlineData("200", 4)]
    public void La_composicion_real_registra_un_turno_exclusivo_y_acota_su_reparto_entre_subidas(string? valor, int esperados)
    {
        var servicios = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        var configuracion = new ConfigurationBuilder().AddInMemoryCollection().Build();
        if (valor is not null)
            configuracion["HerramientasPdf:TurnosSubida"] = valor;
        servicios.AddInfrastructure(configuracion, new EntornoFalso());

        servicios.Single(s => s.ServiceType == typeof(OpcionesProcesoHerramientasPdf)).ImplementationInstance
            .Should().BeOfType<OpcionesProcesoHerramientasPdf>().Which.TurnosSubida.Should().Be(esperados);

        var registro = servicios.Single(s => s.ServiceType == typeof(LimitadorProcesosAislados));

        registro.ImplementationInstance.Should().BeOfType<LimitadorProcesosAislados>()
            .Which.Capacidad.Should().Be(1, "UnidorPdfEnProcesoAparte no admite más; subirla exige rediseñar la degradación");
    }

    private sealed class EntornoFalso : Microsoft.Extensions.Hosting.IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Testing";
        public string ApplicationName { get; set; } = "CaeManager";
        public string ContentRootPath { get; set; } = Path.GetTempPath();
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } =
            new Microsoft.Extensions.FileProviders.NullFileProvider();
    }

    [Fact]
    public async Task Si_el_lanzador_no_vuelve_ni_al_cancelar_el_turno_no_se_suelta_y_la_herramienta_queda_desactivada()
    {
        // No pudo matar al hijo y la lectura no atiende la cancelación: el lanzador no vuelve nunca, ni con el token.
        var registro = new RegistroDoble();
        var lanzador = new LanzadorDoble(_ => Terminado(0, [])) { NoVolver = true };
        var opciones = _opciones with { TiempoMaximoInspeccionar = TimeSpan.FromMilliseconds(50), MargenConfirmacionTerminado = TimeSpan.FromMilliseconds(50) };
        var unidor = new UnidorPdfEnProcesoAparte(opciones, _limitador, lanzador, registro);

        var inspeccionar = () => unidor.InspeccionarAsync(PdfA, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        await inspeccionar.Should().ThrowAsync<EntradaPdfRetenidaException>("la espera acotada no confirma que el hijo muriera");
        _limitador.Libres.Should().Be(0, "el único turno se queda con el hijo quizá vivo");
        _limitador.Degradado.Should().BeTrue();
        registro.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Critical)
            .Which.Mensaje.Should().Contain(LanzadorDoble.IdHijo.ToString(), "el PID se publicó al arrancar, aunque el lanzador no volviera");
    }

    [Fact]
    public async Task Si_el_lanzador_no_vuelve_y_el_llamante_cancela_gana_la_entrada_retenida_y_la_herramienta_queda_desactivada()
    {
        // Lo que con el reloj del sistema pasaba a veces (#2188): el tope de siempre vence en la espera y la marca de tiempo aún
        // dice que queda. Aquí se fuerza: el tope (500 ms) vence antes que la espera de cancelación (3 s) sin mover la marca.
        // Se decide en el acto, como sin cancelar, y la herramienta ya está desactivada cuando la ejecución vuelve. Se cancela
        // cuando el lanzador ya escribió la petición y la espera está armada, no a un plazo fijo.
        var reloj = new RelojDeEsperas();
        var lanzador = new LanzadorDoble(_ => Terminado(0, [])) { NoVolver = true };
        var opciones = _opciones with
        {
            TiempoMaximoInspeccionar = TimeSpan.FromMilliseconds(50),
            MargenConfirmacionTerminado = TimeSpan.FromMilliseconds(450),
            EsperaConfirmacionAlCancelar = TimeSpan.FromSeconds(3),
        };
        using var cancelacion = new CancellationTokenSource();

        var ejecucion = Ejecutor(opciones, lanzador, reloj).EjecutarAsync(EscribirNada, opciones.TiempoMaximoInspeccionar, 1024, cancelacion.Token);
        await lanzador.EnEspera.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await HastaQueAsync(() => reloj.Pendientes.Contains(TimeSpan.FromMilliseconds(500)));
        ejecucion.IsCompleted.Should().BeFalse("no ha vencido ningún temporizador y el lanzador no vuelve");
        _limitador.Degradado.Should().BeFalse("aún no se ha decidido nada");

        await cancelacion.CancelAsync();
        reloj.Pendientes.Should().Contain(TimeSpan.FromSeconds(3), "cancelar arma la espera de cancelación junto al tope");
        ejecucion.IsCompleted.Should().BeFalse("cancelada, la espera sigue hasta la espera de cancelación o el tope");
        _limitador.Degradado.Should().BeFalse("cancelar no decide nada por sí solo");

        reloj.VencerSinMoverLaMarca(TimeSpan.FromMilliseconds(500));
        var ejecutar = () => ejecucion.WaitAsync(TimeSpan.FromSeconds(10));

        await ejecutar.Should().ThrowAsync<EntradaPdfRetenidaException>();
        reloj.GetElapsedTime(0).Should().Be(TimeSpan.Zero, "la marca no se movió: por ella, aún quedaba todo el tope");
        _limitador.Libres.Should().Be(0);
        _limitador.Degradado.Should().BeTrue("vencido el tope, la decisión no se difiere aunque la marca diga que queda tiempo");
    }

    [Fact]
    public async Task Si_el_lanzador_no_vuelve_y_vence_antes_la_espera_de_cancelacion_la_decision_se_difiere_hasta_el_tope()
    {
        // El otro desenlace de la espera: vence la espera de cancelación (3 s) con el tope (10 s) lejos. Quien cancela se va con
        // la entrada retenida, y la herramienta solo se desactiva si el lanzador sigue sin volver cuando vence el tope.
        var reloj = new RelojDeEsperas();
        var lanzador = new LanzadorDoble(_ => Terminado(0, [])) { NoVolver = true };
        var opciones = _opciones with
        {
            TiempoMaximoInspeccionar = TimeSpan.FromMilliseconds(50),
            MargenConfirmacionTerminado = TimeSpan.FromMilliseconds(9950),
            EsperaConfirmacionAlCancelar = TimeSpan.FromSeconds(3),
        };
        using var cancelacion = new CancellationTokenSource();

        var ejecucion = Ejecutor(opciones, lanzador, reloj).EjecutarAsync(EscribirNada, opciones.TiempoMaximoInspeccionar, 1024, cancelacion.Token);
        await lanzador.EnEspera.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await HastaQueAsync(() => reloj.Pendientes.Contains(TimeSpan.FromSeconds(10)));
        await cancelacion.CancelAsync();
        reloj.Avanzar(TimeSpan.FromSeconds(3));
        var ejecutar = () => ejecucion.WaitAsync(TimeSpan.FromSeconds(10));

        await ejecutar.Should().ThrowAsync<EntradaPdfRetenidaException>("quien cancela no espera más que la espera de cancelación");
        _limitador.Degradado.Should().BeFalse("queda tope: el lanzador aún puede confirmar la muerte del hijo");

        reloj.Avanzar(TimeSpan.FromSeconds(7) - TimeSpan.FromTicks(1));
        _limitador.Degradado.Should().BeFalse("el tope aún no ha vencido");

        reloj.Avanzar(TimeSpan.FromTicks(1));
        await HastaQueAsync(() => _limitador.Degradado);
        _limitador.Libres.Should().Be(0, "el único turno se queda con el hijo quizá vivo");
    }

    [Fact]
    public async Task Si_vence_la_espera_de_cancelacion_con_el_tope_ya_pasado_por_la_marca_se_degrada_sin_esperar_mas()
    {
        // El desfase al revés: la espera de cancelación (3 s) vence primero en sus temporizadores, pero la marca ya pasó el tope
        // (10 s). Lo que queda del tope no puede ser negativo: la decisión diferida degrada en el acto, sin quedarse a medias.
        var reloj = new RelojDeEsperas();
        var lanzador = new LanzadorDoble(_ => Terminado(0, [])) { NoVolver = true };
        var opciones = _opciones with
        {
            TiempoMaximoInspeccionar = TimeSpan.FromMilliseconds(50),
            MargenConfirmacionTerminado = TimeSpan.FromMilliseconds(9950),
            EsperaConfirmacionAlCancelar = TimeSpan.FromSeconds(3),
        };
        using var cancelacion = new CancellationTokenSource();

        var ejecucion = Ejecutor(opciones, lanzador, reloj).EjecutarAsync(EscribirNada, opciones.TiempoMaximoInspeccionar, 1024, cancelacion.Token);
        await lanzador.EnEspera.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await HastaQueAsync(() => reloj.Pendientes.Contains(TimeSpan.FromSeconds(10)));
        await cancelacion.CancelAsync();
        reloj.MoverSoloLaMarca(TimeSpan.FromSeconds(11));
        reloj.Avanzar(TimeSpan.FromSeconds(3));
        var ejecutar = () => ejecucion.WaitAsync(TimeSpan.FromSeconds(10));

        await ejecutar.Should().ThrowAsync<EntradaPdfRetenidaException>();
        await HastaQueAsync(() => _limitador.Degradado);
        _limitador.Libres.Should().Be(0);
    }

    private EjecutorProcesoHerramientasPdf Ejecutor(OpcionesProcesoHerramientasPdf opciones, LanzadorDoble lanzador, TimeProvider reloj) =>
        new(opciones, _limitador, lanzador, NullLogger.Instance, reloj);

    private static Task EscribirNada(Stream destino, CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>
    /// Espera a algo que provoca otro hilo sin tocar el reloj del test. El plazo real solo acota un cuelgue: no decide nada,
    /// porque mientras se espera ningún temporizador del reloj de las esperas puede vencer.
    /// </summary>
    private static async Task HastaQueAsync(Func<bool> condicion)
    {
        var plazo = Stopwatch.StartNew();
        while (!condicion())
        {
            plazo.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10), "lo esperado no llegó");
            await Task.Delay(5);
        }
    }

    /// <summary>
    /// El reloj de las esperas del ejecutor con sus dos mitades por separado: los temporizadores (el tope de la espera, la
    /// espera de cancelación, lo que queda del tope al diferir) solo vencen al avanzarlo, y la marca de tiempo, con la que el
    /// ejecutor mide lo que queda del tope, avanza con ellos salvo con <see cref="VencerSinMoverLaMarca"/> (y sola con
    /// <see cref="MoverSoloLaMarca"/>). Así se fuerza lo
    /// que con el reloj del sistema pasaba a veces (#2188): el tope de la espera vence y la marca aún dice que queda tiempo.
    /// A diferencia de <see cref="RelojManual"/>, atiende <see cref="ITimer.Change"/>, que es como <c>CancelAfter</c> arma
    /// la espera de cancelación.
    /// </summary>
    private sealed class RelojDeEsperas : TimeProvider
    {
        private readonly object _cerrojo = new();
        private readonly List<Temporizador> _temporizadores = [];
        private long _ahora;
        private long _marca;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp()
        {
            lock (_cerrojo)
                return _marca;
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var temporizador = new Temporizador(this, callback, state);
            lock (_cerrojo)
            {
                temporizador.Programar(_ahora, dueTime, period);
                _temporizadores.Add(temporizador);
            }

            return temporizador;
        }

        /// <summary>Lo que falta para que venza cada temporizador vivo con un vencimiento programado.</summary>
        public IReadOnlyList<TimeSpan> Pendientes
        {
            get
            {
                lock (_cerrojo)
                    return [.. _temporizadores.Where(t => t.Vence != long.MaxValue).Select(t => TimeSpan.FromTicks(t.Vence - _ahora))];
            }
        }

        public void Avanzar(TimeSpan cuanto) => Mover(cuanto, moverMarca: true);

        public void VencerSinMoverLaMarca(TimeSpan cuanto) => Mover(cuanto, moverMarca: false);

        /// <summary>Solo la marca: ningún temporizador vence.</summary>
        public void MoverSoloLaMarca(TimeSpan cuanto)
        {
            lock (_cerrojo)
                _marca += cuanto.Ticks;
        }

        private void Mover(TimeSpan cuanto, bool moverMarca)
        {
            long destino;
            lock (_cerrojo)
                destino = _ahora + cuanto.Ticks;

            while (true)
            {
                Temporizador? siguiente;
                lock (_cerrojo)
                {
                    siguiente = _temporizadores.Where(t => t.Vence <= destino).MinBy(t => t.Vence);
                    var hasta = siguiente?.Vence ?? destino;
                    if (moverMarca)
                        _marca += Math.Max(0, hasta - _ahora);
                    _ahora = Math.Max(_ahora, hasta);
                    if (siguiente is null)
                        return;
                    siguiente.Vencido();
                }

                // Fuera del cerrojo: lo que despierta puede leer la hora, soltar este temporizador o armar otro.
                siguiente.Llamar();
            }
        }

        private sealed class Temporizador(RelojDeEsperas reloj, TimerCallback callback, object? state) : ITimer
        {
            private long _periodo;

            public long Vence { get; private set; } = long.MaxValue;

            /// <summary>Con el cerrojo del reloj tomado.</summary>
            public void Programar(long ahora, TimeSpan dueTime, TimeSpan period)
            {
                Vence = dueTime == Timeout.InfiniteTimeSpan ? long.MaxValue : ahora + dueTime.Ticks;
                _periodo = period == Timeout.InfiniteTimeSpan ? 0 : period.Ticks;
            }

            /// <summary>Con el cerrojo del reloj tomado.</summary>
            public void Vencido() => Vence = _periodo > 0 ? Vence + _periodo : long.MaxValue;

            public void Llamar() => callback(state);

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (reloj._cerrojo)
                    Programar(reloj._ahora, dueTime, period);
                return true;
            }

            public void Dispose()
            {
                lock (reloj._cerrojo)
                    reloj._temporizadores.Remove(this);
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    [Fact]
    public async Task Si_el_llamante_cancela_la_cancelacion_sigue_y_el_turno_se_suelta()
    {
        // Se cancela con el lanzador ya esperando: con un plazo fijo, la cancelación podía llegar antes de escribir la petición,
        // y el doble no confirma la muerte en ese tramo.
        var lanzador = new LanzadorDoble(_ => Terminado(0, [])) { Esperar = true };
        using var cancelacion = new CancellationTokenSource();

        var inspeccion = Unidor(lanzador).InspeccionarAsync(PdfA, cancelacion.Token);
        await lanzador.EnEspera.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await cancelacion.CancelAsync();
        var inspeccionar = () => inspeccion;

        await inspeccionar.Should().ThrowAsync<OperationCanceledException>();
        _limitador.Libres.Should().Be(1);
        _limitador.Degradado.Should().BeFalse("el lanzador confirmó la muerte al cancelar");
    }

    [Fact]
    public async Task Sin_turno_a_tiempo_pide_reintentar_sin_lanzar_nada()
    {
        var lanzador = new LanzadorDoble(_ => Terminado(0, []));
        using var ocupado = await _limitador.EntrarAsync(TimeSpan.Zero, CancellationToken.None);

        var unir = () => Unidor(lanzador).UnirAsync([PdfA, PdfB], CancellationToken.None);

        await unir.Should().ThrowAsync<PresupuestoMemoriaAgotadoException>("es el transitorio que la pantalla traduce a «inténtalo de nuevo»");
        lanzador.Llamadas.Should().Be(0);
    }

    [Fact]
    public async Task La_espera_de_turno_se_corta_si_el_llamante_cancela()
    {
        var lanzador = new LanzadorDoble(_ => Terminado(0, []));
        var opciones = _opciones with { EsperaMaximaTurno = TimeSpan.FromMinutes(5) };
        using var ocupado = await _limitador.EntrarAsync(TimeSpan.Zero, CancellationToken.None);
        using var cancelacion = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        var inspeccionar = () => new UnidorPdfEnProcesoAparte(opciones, _limitador, lanzador, NullLogger<UnidorPdfEnProcesoAparte>.Instance)
            .InspeccionarAsync(PdfA, cancelacion.Token);

        await inspeccionar.Should().ThrowAsync<OperationCanceledException>();
        lanzador.Llamadas.Should().Be(0);
    }

    [Fact]
    public void El_proceso_aparte_responde_a_una_inspeccion_y_a_una_union_reales_y_rechaza_una_peticion_que_no_cuadra()
    {
        var uno = UnionSobrePdfRealTests.Pdf("Uno");
        var dos = UnionSobrePdfRealTests.Pdf("Dos", "Tres");

        var inspeccion = Ejecutar(Peticion(ProtocoloProcesoHerramientasPdf.OperacionInspeccionar, dos));
        inspeccion.Codigo.Should().Be(ProcesoHerramientasPdf.CodigoRespuestaEscrita);
        ProtocoloProcesoHerramientasPdf.LeerInspeccion(inspeccion.Salida)!.Valor.NumeroPaginas.Should().Be(2);

        var union = Ejecutar(Peticion(ProtocoloProcesoHerramientasPdf.OperacionUnir, uno, dos));
        ProtocoloProcesoHerramientasPdf.LeerUnion(union.Salida)!.Valor.NumeroPaginas.Should().Be(3);

        Ejecutar(Peticion(byte.MaxValue, uno)).Codigo.Should().Be(ProcesoHerramientasPdf.CodigoPeticionInvalida, "operación desconocida");
        Ejecutar(Peticion(ProtocoloProcesoHerramientasPdf.OperacionInspeccionar, uno, dos)).Codigo
            .Should().Be(ProcesoHerramientasPdf.CodigoPeticionInvalida, "una inspección es de un solo PDF");
        Ejecutar(Peticion(ProtocoloProcesoHerramientasPdf.OperacionLeerTexto, uno, dos)).Codigo
            .Should().Be(ProcesoHerramientasPdf.CodigoPeticionInvalida, "una lectura es de un solo PDF");
        Ejecutar([.. Peticion(ProtocoloProcesoHerramientasPdf.OperacionInspeccionar, uno), 0]).Codigo
            .Should().Be(ProcesoHerramientasPdf.CodigoPeticionInvalida, "nada detrás de la petición");
        Ejecutar(Peticion(ProtocoloProcesoHerramientasPdf.OperacionInspeccionar, uno)[..^1]).Codigo
            .Should().Be(ProcesoHerramientasPdf.CodigoPeticionInvalida, "petición cortada");
    }

    private static byte[] Peticion(byte operacion, params byte[][] pdfs)
    {
        using var destino = new MemoryStream();
        ProtocoloProcesoHerramientasPdf.EscribirPeticionAsync(destino, operacion, pdfs, CancellationToken.None).GetAwaiter().GetResult();
        return destino.ToArray();
    }

    private static (int Codigo, byte[] Salida) Ejecutar(byte[] peticion)
    {
        using var salida = new MemoryStream();
        var codigo = ProcesoHerramientasPdf.Ejecutar(new MemoryStream(peticion), salida);
        return (codigo, salida.ToArray());
    }

    /// <summary>Anota cada entrada del registro con su nivel y su mensaje ya formateado.</summary>
    private sealed class RegistroDoble : ILogger<UnidorPdfEnProcesoAparte>
    {
        public List<(LogLevel Nivel, string Mensaje)> Entradas { get; } = [];

        /// <summary>Un proveedor de registro que lanza en cada entrada.</summary>
        public bool Fallar { get; init; }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (Fallar)
                throw new InvalidOperationException("el proveedor de registro falla");
            Entradas.Add((logLevel, formatter(state, exception)));
        }
    }

    /// <summary>
    /// Anota lo que se le pide y responde lo que diga el test, como el lanzador real: publica el PID del hijo al arrancar y
    /// confirma su muerte en el seguimiento al volver, salvo con <see cref="ProcesoAisladoSinTerminarException"/> o con
    /// <see cref="SinConfirmar"/>. Con <see cref="Esperar"/>, no responde hasta que se cancele; con <see cref="NoVolver"/>, no
    /// responde nunca, ni al cancelar (un hijo que no se pudo matar); con <see cref="Bloqueo"/>, se bloquea antes de devolver
    /// su tarea, como un <c>Process.Start</c> que no vuelve. Lo usa también <see cref="DivisorPdfEnProcesoAparteTests"/>.
    /// </summary>
    internal sealed class LanzadorDoble(Func<byte[], SalidaProcesoAislado> responder) : ILanzadorProcesoAislado
    {
        public const int IdHijo = 4321;

        public bool Esperar { get; init; }
        public bool NoVolver { get; init; }
        public bool SinConfirmar { get; init; }
        public ManualResetEventSlim? Bloqueo { get; init; }

        /// <summary>Con <see cref="Esperar"/> o <see cref="NoVolver"/>: la petición ya está escrita y el doble se queda esperando.</summary>
        public TaskCompletionSource EnEspera { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Llamadas { get; private set; }
        public byte[]? Entrada { get; private set; }
        public TimeSpan Tiempo { get; private set; }
        public int MaximoSalida { get; private set; }

        public async Task<SalidaProcesoAislado> EjecutarAsync(ProcessStartInfo inicio, Func<Stream, CancellationToken, Task> escribirEntrada,
            TimeSpan tiempoMaximo, int maximoBytesSalida, CancellationToken cancellationToken, SeguimientoProcesoAislado? seguimiento = null)
        {
            Llamadas++;
            Tiempo = tiempoMaximo;
            MaximoSalida = maximoBytesSalida;
            // Antes del primer await: bloquea a quien llama, que aún no tiene ninguna tarea que esperar.
            Bloqueo?.Wait();
            seguimiento?.Arrancado(IdHijo);
            using var entrada = new MemoryStream();
            await escribirEntrada(entrada, cancellationToken);
            Entrada = entrada.ToArray();
            if (Esperar || NoVolver)
                EnEspera.TrySetResult();
            if (Esperar)
            {
                try
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    seguimiento?.ConfirmarTerminado();
                    throw;
                }
            }

            if (NoVolver)
                await new TaskCompletionSource().Task;

            SalidaProcesoAislado salida;
            try
            {
                salida = responder(Entrada);
            }
            catch (Exception ex) when (ex is not ProcesoAisladoSinTerminarException && !SinConfirmar)
            {
                seguimiento?.ConfirmarTerminado();
                throw;
            }

            if (!SinConfirmar)
                seguimiento?.ConfirmarTerminado();
            return salida;
        }
    }
}
