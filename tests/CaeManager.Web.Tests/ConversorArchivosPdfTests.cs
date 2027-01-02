using CaeManager.Application.Common;
using CaeManager.Application.HerramientasPdf;
using CaeManager.Infrastructure.HerramientasPdf;
using CaeManager.Web.Documentos;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using SkiaSharp;
using UglyToad.PdfPig.Graphics.Operations.SpecialGraphicsState;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// UnificarAsync copiaba las páginas de cada PDF de entrada sin mirar
/// cuántas declaraba. Mismo vector que la bomba de píxeles de
/// <see cref="DimensionesImagenTests"/>, pero para el número de páginas en
/// vez de para las dimensiones de una imagen: un árbol de páginas compacto
/// puede declarar decenas de miles de páginas casi vacías muy por debajo del
/// tope de 10 MB de la subida, y ni ese tope ni el presupuesto del lote (que
/// cuentan bytes de fichero) lo detectan.
///
/// REC-176 (más abajo): esa guarda existía pero llegaba tarde -- para
/// leer PageCount hacía falta que PdfSharp ya hubiera abierto y parseado
/// el árbol de páginas completo, así que el coste que motivaba la guarda
/// ya se había pagado antes de que pudiera actuar. Los tests de esa
/// sección comprueban el MOMENTO del rechazo, no solo que ocurra -- ver su
/// comentario para la trampa de un test que pasaría igual sin el arreglo.
/// </summary>
public class ConversorArchivosPdfTests
{
    // Dirección de la derecha y de la parte superior de la foto en la página PDF (Y crece hacia arriba).
    [Theory]
    [InlineData(1, 1, 0, 0, 1)]
    [InlineData(2, -1, 0, 0, 1)]
    [InlineData(3, -1, 0, 0, -1)]
    [InlineData(4, 1, 0, 0, -1)]
    [InlineData(5, 0, -1, -1, 0)]
    [InlineData(6, 0, -1, 1, 0)]
    [InlineData(7, 0, 1, 1, 0)]
    [InlineData(8, 0, 1, -1, 0)]
    [InlineData(9, 1, 0, 0, 1)]
    [InlineData(0, 1, 0, 0, 1)] // APP1 truncado
    public async Task La_foto_se_dibuja_segun_el_exif_y_centrada(int orientacion, int dx, int dy, int arribaX, int arribaY)
    {
        using var bitmap = orientacion == 6 ? new SKBitmap(2400, 1200) : new SKBitmap(80, 40);
        bitmap.Erase(SKColors.White);
        using var imagen = SKImage.FromBitmap(bitmap);
        using var datos = imagen.Encode(SKEncodedImageFormat.Jpeg, 95);
        var jpeg = datos.ToArray();
        var valor = (byte)orientacion;
        byte[] tiff = orientacion % 2 == 0
            ? [0x4D, 0x4D, 0, 42, 0, 0, 0, 8, 0, 1, 1, 0x12, 0, 3, 0, 0, 0, 1, 0, valor, 0, 0, 0, 0, 0, 0]
            : [0x49, 0x49, 42, 0, 8, 0, 0, 0, 1, 0, 0x12, 1, 3, 0, 1, 0, 0, 0, valor, 0, 0, 0, 0, 0, 0, 0];
        if (orientacion == 0) tiff = tiff[..18];
        byte[] foto = [0xFF, 0xD8, 0xFF, 0xE1, 0, (byte)(8 + tiff.Length), .. "Exif\0\0"u8, .. tiff, .. jpeg.AsSpan(2)];

        var pdf = await ConversorArchivosPdf.UnificarAsync([(foto, "foto.jpg")], new ConversorWordFalso(), CombinadorPdfDePrueba.Real());

        using var documento = UglyToad.PdfPig.PdfDocument.Open(pdf.Contenido);
        var pagina = documento.GetPage(1);
        pagina.GetImages().Should().ContainSingle();
        // El PDF de una sola foto concatena las transformaciones de página e imagen antes de dibujarla.
        var matrices = pagina.Operations.TakeWhile(op => op.Operator != "Do").OfType<ModifyCurrentTransformationMatrix>().Reverse();
        (double X, double Y) EnPagina(double x, double y)
        {
            foreach (var m in matrices.Select(op => op.Value))
                (x, y) = (m[0] * x + m[2] * y + m[4], m[1] * x + m[3] * y + m[5]);
            return (x, y);
        }

        var centro = EnPagina(0.5, 0.5);
        centro.X.Should().BeApproximately(pagina.Width / 2, 0.1);
        centro.Y.Should().BeApproximately(pagina.Height / 2, 0.1);
        var derecha = EnPagina(1, 0.5);
        var arriba = EnPagina(0.5, 1);
        (Math.Sign(derecha.X - centro.X), Math.Sign(derecha.Y - centro.Y)).Should().Be((dx, dy));
        (Math.Sign(arriba.X - centro.X), Math.Sign(arriba.Y - centro.Y)).Should().Be((arribaX, arribaY));
        if (orientacion == 6)
        {
            // La foto grande girada debe agotar el alto disponible y mantener la proporción 2:1.
            var altoDisponible = pagina.Height - 2 * 20;
            (2 * Math.Abs(derecha.Y - centro.Y)).Should().BeApproximately(altoDisponible, 0.1);
            (2 * Math.Abs(arriba.X - centro.X)).Should().BeApproximately(altoDisponible / 2, 0.1);
        }
    }

    /// <summary>PDF con el número de páginas pedido, todas en blanco — el coste que se mide es el de copiarlas, no el de dibujar nada en ellas.</summary>
    private static byte[] CrearPdfConPaginas(int numeroPaginas)
    {
        using var documento = new PdfDocument();
        for (var i = 0; i < numeroPaginas; i++)
            documento.AddPage();

        using var salida = new MemoryStream();
        documento.Save(salida);
        return salida.ToArray();
    }

    [Fact]
    public async Task Un_pdf_que_declara_demasiadas_paginas_se_rechaza()
    {
        var bomba = CrearPdfConPaginas(2001);

        var convertir = async () => await ConversorArchivosPdf.UnificarAsync(
            [(bomba, "bomba.pdf")], new ConversorWordFalso(), CombinadorPdfDePrueba.Real());

        await convertir.Should().ThrowAsync<InvalidDataException>();
    }

    [Fact]
    public async Task Varios_pdfs_moderados_que_suman_demasiadas_paginas_tambien_se_rechazan()
    {
        // No basta con mirar cada archivo por separado: el límite es sobre
        // el combinado completo, no por archivo.
        (byte[] Contenido, string NombreArchivo)[] archivos =
        [
            (CrearPdfConPaginas(1200), "parte1.pdf"),
            (CrearPdfConPaginas(1200), "parte2.pdf"),
        ];

        var convertir = async () => await ConversorArchivosPdf.UnificarAsync(archivos, new ConversorWordFalso(), CombinadorPdfDePrueba.Real());

        await convertir.Should().ThrowAsync<InvalidDataException>();
    }

    [Fact]
    public async Task Un_pdf_de_tamano_normal_se_sigue_combinando()
    {
        // Control positivo: sin él, un guardia que rechazara todo también
        // pasaría el caso de arriba.
        var normal = CrearPdfConPaginas(5);

        var pdf = (await ConversorArchivosPdf.UnificarAsync([(normal, "documento.pdf")], new ConversorWordFalso(), CombinadorPdfDePrueba.Real())).Contenido;

        System.Text.Encoding.ASCII.GetString(pdf, 0, 5).Should().Be("%PDF-");
    }

    private static Task<PdfCombinado> UnificarAsync(params byte[][] pdfs) => ConversorArchivosPdf.UnificarAsync(
        [.. pdfs.Select((pdf, i) => (pdf, $"archivo-{i}.PDF"))], new ConversorWordFalso(), CombinadorPdfDePrueba.Real());

    /// <summary>Con el proceso aparte real. Qué firma se puede conservar se prueba en <c>ConservacionPdfFirmadoTests</c>.</summary>
    [Fact]
    public async Task Solo_un_unico_PDF_con_una_firma_comprobada_se_devuelve_con_sus_mismos_bytes()
    {
        var firmado = HerramientasPdf.PdfFirmadoDePrueba.Crear();
        var conservado = await UnificarAsync(firmado);
        conservado.Contenido.Should().Equal(firmado);
        conservado.Firmas.Should().Equal(FirmaEnArchivoSubido.ConFirmaQueSeConserva);

        foreach (var (pdf, firma) in new[]
        {
            (CrearPdfConPaginas(1), FirmaEnArchivoSubido.SinFirma),
            (HerramientasPdf.UnionSobrePdfRealTests.ConCampoDeFirma(CrearPdfConPaginas(1)), FirmaEnArchivoSubido.ConFirma),
            (HerramientasPdf.PdfFirmadoDePrueba.Crear("/OpenAction << /S /JavaScript /JS (x) >>"), FirmaEnArchivoSubido.ConFirma),
            (HerramientasPdf.UnionSobrePdfRealTests.PdfConFirmaIndeterminada(), FirmaEnArchivoSubido.NoSeSabe),
        })
        {
            var reescrito = await UnificarAsync(pdf);
            reescrito.Firmas.Should().Equal(firma);
            reescrito.Contenido.Should().NotEqual(pdf);
            System.Text.Encoding.Latin1.GetString(reescrito.Contenido).Should().NotContain("/ByteRange").And.NotContain("/JavaScript");
        }

        var unido = await UnificarAsync(firmado, CrearPdfConPaginas(1));
        unido.Firmas.Should().Equal(FirmaEnArchivoSubido.ConFirma, FirmaEnArchivoSubido.SinFirma);
        using var flujo = new MemoryStream(unido.Contenido);
        using var documento = PdfReader.Open(flujo, PdfDocumentOpenMode.Import);
        documento.PageCount.Should().Be(2);
    }

    // La lectura de /Count y su plazo se prueban en LectorRecuentoPaginasPdfSinAbrirTests.
    [Fact]
    public async Task La_subida_admite_dos_mil_paginas_aunque_Unir_tenga_otro_tope()
    {
        var entrada = CrearPdfConPaginas(1000);
        var resultado = await ConversorArchivosPdf.UnificarAsync([(entrada, "a.pdf"), (entrada, "b.pdf")],
            new ConversorWordFalso(), CombinadorPdfDePrueba.Real());

        using var flujo = new MemoryStream(resultado.Contenido);
        using var pdf = PdfSharp.Pdf.IO.PdfReader.Open(flujo, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
        pdf.PageCount.Should().Be(2000);
    }

    /// <summary>
    /// La prueba de integración que observa el MOMENTO, no el resultado.
    ///
    /// Este PDF declara trailer→Root→Pages→Count en texto plano (999 999
    /// páginas), así que el pre-escaneo lo detecta y rechaza. Pero el resto
    /// del fichero es basura deliberada: no hay tabla xref válida ni forma
    /// reconocible más allá de esos dos objetos. Medido con un probe
    /// standalone contra PdfSharp 6.2.4: <c>PdfReader.Open</c> sobre estos
    /// bytes exactos lanza <c>PdfSharp.Pdf.IO.PdfReaderException</c>
    /// ("Unexpected token 'endobj'") para los cuatro <see
    /// cref="PdfSharp.Pdf.IO.PdfDocumentOpenMode"/> públicos -- PdfSharp
    /// jamás llega a devolver un PageCount para este documento.
    ///
    /// Solo el recuento previo puede devolver el mensaje de exceso de páginas. Si llegara
    /// a abrir el documento, el hijo comunicaría un fallo de lectura.
    /// </summary>
    [Fact]
    public async Task El_rechazo_ocurre_sin_que_PdfSharp_llegue_a_abrir_el_documento()
    {
        var convertir = async () => await ConversorArchivosPdf.UnificarAsync(
            [(CrearPdfSinTablaDeReferencias(), "bomba.pdf")], new ConversorWordFalso(), CombinadorPdfDePrueba.Real());

        var excepcion = await convertir.Should().ThrowAsync<InvalidDataException>();
        excepcion.Which.Message.Should().Contain("2000 páginas");
    }

    private static byte[] CrearPdfSinTablaDeReferencias() =>
        System.Text.Encoding.Latin1.GetBytes(
            "%PDF-1.4\n" +
            "1 0 obj\n<</Type/Catalog/Pages 2 0 R>>\nendobj\n" +
            "2 0 obj\n<</Type/Pages/Count 999999/Kids[]>>\nendobj\n" +
            "AQUI NO HAY TABLA XREF VALIDA, SOLO BASURA DELIBERADA\n" +
            "trailer\n<</Root 1 0 R/Size 3>>\n" +
            "startxref\n0\n%%EOF");

    [Fact]
    public async Task El_conversor_entrega_el_PDF_sin_abrirlo_ni_validarlo_en_el_proceso_web()
    {
        var ilegible = CrearPdfSinTablaDeReferencias();
        using var flujo = new MemoryStream(ilegible, writable: false);
        Action abrir = () =>
        {
            using var documento = PdfReader.Open(flujo, PdfDocumentOpenMode.Import);
        };
        abrir.Should().Throw<PdfReaderException>();

        var combinador = new Eco();
        var resultado = await ConversorArchivosPdf.UnificarAsync([(ilegible, "uno.pdf")],
            new ConversorWordFalso(), combinador);

        combinador.Recibido.Should().Equal(CrearPdfSinTablaDeReferencias());
        Assert.Same(ilegible, resultado.Contenido);
    }

    private sealed class Eco : ICombinadorPdfSubida
    {
        public byte[] Recibido { get; private set; } = [];

        public async Task<PdfCombinado> CombinarAsync(int cantidad, long bytesEntrada, Func<int, CancellationToken, Task<byte[]>> obtenerPdf,
            bool exigirPaginas, Action<int?>? alCambiarOrigen, CancellationToken cancellationToken)
        {
            Recibido = await obtenerPdf(0, cancellationToken);
            return new PdfCombinado(Recibido, [FirmaEnArchivoSubido.SinFirma]);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_sustituto_y_el_hijo_notifican_una_sola_vez_el_origen_final(bool real)
    {
        ICombinadorPdfSubida combinador = real ? CombinadorPdfDePrueba.Real() : new CombinadorPdfDePrueba();
        var avisos = new List<int?>();
        var pdf = CrearPdfConPaginas(1);
        await ConversorArchivosPdf.UnificarAsync([(pdf, "a.pdf"), (pdf, "b.pdf")],
            new ConversorWordFalso(), combinador, alCambiarOrigen: avisos.Add);
        avisos.Should().ContainSingle().Which.Should().BeNull();

        avisos.Clear();
        Func<Task> fallo = () => ConversorArchivosPdf.UnificarAsync([(pdf, "a.pdf"), (CrearPdfConPaginas(2000), "b.pdf")],
            new ConversorWordFalso(), combinador, alCambiarOrigen: avisos.Add);
        await fallo.Should().ThrowAsync<InvalidDataException>();
        avisos.Should().ContainSingle().Which.Should().Be(1);
    }

    private sealed class Word(Func<byte[], CancellationToken, Task<byte[]>> convertir) : IConversorWordPdfService
    {
        public Task<byte[]> ConvertirAPdfAsync(byte[] contenidoDocx, CancellationToken cancellationToken = default) =>
            convertir(contenidoDocx, cancellationToken);
    }

    [Fact]
    public async Task Cancelar_mientras_Word_se_cierra_no_ocupa_turno_ni_retiene_los_resultados_anteriores()
    {
        var presupuesto = new PresupuestoMemoriaDocumentos(
            Microsoft.Extensions.Options.Options.Create(new OpcionesPresupuestoMemoriaDocumentos()), TimeProvider.System);
        var turnos = new LimitadorProcesosAislados(1);
        var combinador = CombinadorPdfDePrueba.Real(turnos);
        using var cancelar = new CancellationTokenSource();
        var cerrando = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var terminar = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pdf = CrearPdfConPaginas(1);
        var conversorWord = new Word(async (bytes, token) =>
        {
            if (bytes[0] == 1)
                return pdf;
            cerrando.SetResult();
            await terminar.Task;
            token.ThrowIfCancellationRequested();
            return pdf;
        });

        using (var lectura = await presupuesto.ReservarAsync(100))
        using (var imagen = await presupuesto.ReservarAsync(200))
        {
            var tarea = ConversorArchivosPdf.UnificarAsync([([1], "uno.docx"), ([2], "dos.docx")],
                conversorWord, combinador, lectura, imagen, cancellationToken: cancelar.Token);
            try
            {
                await cerrando.Task.WaitAsync(TimeSpan.FromSeconds(10));
                cancelar.Cancel();
                turnos.Libres.Should().Be(1);
                presupuesto.Reservado.Should().Be(300 + pdf.Length);
            }
            finally
            {
                terminar.TrySetResult();
            }
            Func<Task> fin = () => tarea;
            await fin.Should().ThrowAsync<OperationCanceledException>();
            presupuesto.Reservado.Should().Be(300);
        }

        turnos.Degradado.Should().BeFalse();
        presupuesto.Reservado.Should().Be(0);
    }

    [Fact]
    public async Task Con_el_turno_PDF_ocupado_Word_conserva_su_token_su_aviso_y_su_indice()
    {
        var turnos = new LimitadorProcesosAislados(1);
        using var ocupado = await turnos.EntrarAsync(TimeSpan.Zero, CancellationToken.None);
        using var cancelar = new CancellationTokenSource();
        var avisos = new List<int?>();
        var conversor = new Word((_, token) =>
        {
            token.Should().Be(cancelar.Token);
            throw new ConversionWordPdfOcupadaException();
        });
        Func<Task> convertir = () => ConversorArchivosPdf.UnificarAsync([([1], "uno.pdf"), ([2], "dos.docx")],
            conversor, CombinadorPdfDePrueba.Real(turnos), alCambiarOrigen: avisos.Add, cancellationToken: cancelar.Token);

        await convertir.Should().ThrowAsync<ConversionWordPdfOcupadaException>();
        avisos.Should().ContainSingle().Which.Should().Be(1);
    }

    [Fact]
    public async Task Sin_margen_para_el_segundo_Word_no_se_pide_turno_y_se_devuelve_la_ampliacion()
    {
        var presupuesto = new PresupuestoMemoriaDocumentos(
            Microsoft.Extensions.Options.Options.Create(new OpcionesPresupuestoMemoriaDocumentos()), TimeProvider.System);
        using var lectura = await presupuesto.ReservarAsync(presupuesto.Maximo - 10);
        var llamadas = 0;
        var conversor = new Word((_, _) =>
        {
            llamadas++;
            return Task.FromResult(new byte[10]);
        });
        Func<Task> convertir = () => ConversorArchivosPdf.UnificarAsync([([1], "uno.docx"), ([2], "dos.docx")],
            conversor, new Eco(), lectura);

        await convertir.Should().ThrowAsync<PresupuestoMemoriaAgotadoException>();
        llamadas.Should().Be(2);
        presupuesto.Reservado.Should().Be(presupuesto.Maximo - 10);
    }

    [Fact]
    public async Task Si_la_escritura_del_hijo_sigue_pendiente_se_retienen_tambien_los_bytes_de_Word()
    {
        var presupuesto = new PresupuestoMemoriaDocumentos(
            Microsoft.Extensions.Options.Options.Create(new OpcionesPresupuestoMemoriaDocumentos()), TimeProvider.System);
        using (var lectura = await presupuesto.ReservarAsync(100))
        using (var imagen = await presupuesto.ReservarAsync(200))
        {
            var pendiente = new EntradaPendiente();
            Func<Task> convertir = () => ConversorArchivosPdf.UnificarAsync([([1], "uno.docx"), ([2, 3], "dos.pdf")],
                new Word((_, _) => Task.FromResult(new byte[50])), pendiente, lectura, imagen);
            await convertir.Should().ThrowAsync<PresupuestoMemoriaAgotadoException>();
            pendiente.Peso.Should().Be(52, "cuentan el PDF de Word y el segundo archivo, no el tamaño del docx");
        }

        presupuesto.Reservado.Should().Be(350);
    }

    [Fact]
    public async Task La_combinacion_cancelada_devuelve_ambas_reservas_solo_al_confirmarse_el_fin_del_proceso()
    {
        var plazo = TimeSpan.FromSeconds(10);
        var presupuesto = new PresupuestoMemoriaDocumentos(
            Microsoft.Extensions.Options.Options.Create(new OpcionesPresupuestoMemoriaDocumentos()), TimeProvider.System);
        using var ajena = await presupuesto.ReservarAsync(17);
        var turno = new LimitadorProcesosAislados(1);
        var lanzador = new LanzadorConCierrePendiente();
        var combinador = new CombinadorPdfSubida(new OpcionesProcesoHerramientasPdf
        {
            EsperaConfirmacionAlCancelar = TimeSpan.FromMilliseconds(50),
            RutaEnsamblado = Path.Combine(AppContext.BaseDirectory, "CaeManager.Web.dll")
        }, turno, lanzador, NullLogger<CombinadorPdfSubida>.Instance);
        using var ciclo = new CancellationTokenSource();
        var pdf = CrearPdfConPaginas(1);
        var bytes = pdf.Length * 4L;
        try
        {
            using (var lectura = await presupuesto.ReservarAsync(bytes))
            using (var imagen = await presupuesto.ReservarAsync(200))
            {
                var trabajo = ConversorArchivosPdf.UnificarAsync([(pdf, "uno.pdf")],
                    new ConversorWordFalso(), combinador, lectura, imagen, cancellationToken: ciclo.Token);
                await lanzador.Arranque.Task.WaitAsync(plazo);
                await ciclo.CancelAsync();
                await Assert.ThrowsAsync<PresupuestoMemoriaAgotadoException>(() => trabajo.WaitAsync(plazo));
            }

            turno.Libres.Should().Be(0);
            presupuesto.Reservado.Should().Be(ajena.Bytes + bytes + 200);
        }
        finally
        {
            lanzador.Salir.TrySetResult();
        }

        for (var i = 0; i < 200 && (turno.Libres != 1 || presupuesto.Reservado != ajena.Bytes); i++)
            await Task.Delay(25);
        turno.Libres.Should().Be(1);
        turno.Degradado.Should().BeFalse();
        presupuesto.Reservado.Should().Be(ajena.Bytes);
    }

    private sealed class LanzadorConCierrePendiente : ILanzadorProcesoAislado
    {
        public TaskCompletionSource Arranque { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Salir { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<SalidaProcesoAislado> EjecutarAsync(System.Diagnostics.ProcessStartInfo inicio,
            Func<Stream, CancellationToken, Task> escribirEntrada, TimeSpan tiempoMaximo, int maximoBytesSalida,
            CancellationToken cancellationToken, SeguimientoProcesoAislado? seguimiento = null)
        {
            seguimiento!.Arrancado(1234);
            Arranque.TrySetResult();
            await Salir.Task;
            GC.KeepAlive(escribirEntrada);
            seguimiento.ConfirmarTerminado();
            throw new OperationCanceledException(cancellationToken);
        }
    }

    private sealed class EntradaPendiente : ICombinadorPdfSubida
    {
        public long Peso { get; private set; }

        public Task<PdfCombinado> CombinarAsync(int cantidad, long bytesEntrada, Func<int, CancellationToken, Task<byte[]>> obtenerPdf,
            bool exigirPaginas, Action<int?>? alCambiarOrigen, CancellationToken cancellationToken)
        {
            Peso = bytesEntrada;
            throw new EntradaPdfRetenidaException();
        }
    }

    private sealed class ConversorWordFalso : IConversorWordPdfService
    {
        public Task<byte[]> ConvertirAPdfAsync(byte[] contenidoDocx, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
