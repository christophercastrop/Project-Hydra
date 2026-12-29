using System.Globalization;
using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using CaeManager.Application.Common;
using CaeManager.Application.HerramientasPdf;
using CaeManager.Domain.Common;
using CaeManager.Domain.Plantillas;
using CaeManager.Infrastructure.DocumentosIa;
using CaeManager.Infrastructure.Firmas;
using CaeManager.Infrastructure.HerramientasPdf;
using CaeManager.Infrastructure.Inbound.FormulariosCentro;
using CaeManager.Infrastructure.Plantillas;
using CaeManager.Web.Reportes;
using CaeManager.Web.Tests.Coordinacion;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PdfSharp.Fonts;
using Xunit;

namespace CaeManager.Web.Tests.HerramientasPdf;

/// <summary>
/// Medir, leer y rellenar una plantilla, componer un formulario de Centro, firmar en campo y convertir páginas en imagen, con el proceso aparte de verdad. El proceso de los tests
/// hace de proceso web: un PDF que acaba con quien lo abre acabaría con la propia ejecución de las pruebas si se abriera aquí.
/// </summary>
public sealed class PlantillasPdfEnProcesoAparteTests
{
    private readonly List<int> _arrancados = [];

    // El proceso aparte lo pone Program.cs; aquí hace falta para comparar con el motor en el propio proceso.
    public PlantillasPdfEnProcesoAparteTests() => GlobalFontSettings.FontResolver ??= new EmbeddedFontResolver();

    private LectorPdfEnProcesoAparte Lector() => Lector(
        new LanzadorProcesoAislado(NullLogger<LanzadorProcesoAislado>.Instance) { AlArrancar = id => { lock (_arrancados) _arrancados.Add(id); } });

    private static LectorPdfEnProcesoAparte Lector(ILanzadorProcesoAislado lanzador) => new(
        new OpcionesProcesoHerramientasPdf
        {
            RutaEnsamblado = Path.Combine(AppContext.BaseDirectory, "CaeManager.Web.dll"),
            TiempoMaximoLectura = TimeSpan.FromSeconds(60),
            TiempoMaximoRasterizado = TimeSpan.FromSeconds(60),
            EsperaMaximaTurno = TimeSpan.FromSeconds(60),
        },
        lanzador, NullLogger<LectorPdfEnProcesoAparte>.Instance, SondeoConRetrocesoTests.Doble<IAlertaOperativa>.CrearConArgumentos((_, _) => null));

    private static readonly ElementoRellenoPlantilla Texto =
        new(TipoElementoPlantilla.Texto, null, 1, 50, 50, 200, 20, "Ana Pérez", ElementoId: Guid.NewGuid());

    // PNG de un píxel.
    private static readonly byte[] Trazo = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");

    /// <returns>El fallo, o <c>null</c> si se pudo.</returns>
    private static async Task<Error?> AbrirAsync(LectorPdfEnProcesoAparte lector, string operacion, byte[] pdf)
    {
        switch (operacion)
        {
            case "medir":
                return Fallo(await new MedidorPaginasPdfEnProcesoAparte(lector).MedirAsync(pdf));
            case "campos":
                return Fallo(await new ExtractorCamposAcroFormEnProcesoAparte(lector).ExtraerAsync(pdf));
            case "rellenar":
                return Fallo(await new RellenadorPlantillaPdfEnProcesoAparte(lector).RellenarAsync(pdf, FormatoOrigenPlantilla.PdfVisual, [Texto]));
            case "formulario":
                return Fallo(await new CompositorFormularioCentroEnProcesoAparte(lector).ComponerAsync(
                    pdf, FormatoOrigenPlantilla.PdfVisual, [[Texto]], new HashSet<Guid>(), null, 1, default));
            case "firma":
                return Fallo(await new EstampadoFirmaEnCampoEnProcesoAparte(lector).EstamparAsync(
                    pdf, Trazo, null, "Ana Pérez", "GestorCae", DateTime.UtcNow, null));
            default:
                return Fallo((await new RasterizadorPaginasPdfEnProcesoAparte(lector).RasterizarAsync(pdf, [0], anchoPixeles: null)).Single());
        }
    }

    private static Error? Fallo<T>(Result<T> resultado) => resultado.EsFallido ? resultado.Error : null;

    /// <summary>El fallo es del PDF y no se reintenta, no queda ningún proceso y el siguiente PDF se abre.</summary>
    [Theory]
    [InlineData("medir")]
    [InlineData("campos")]
    [InlineData("rellenar")]
    [InlineData("formulario")]
    [InlineData("firma")]
    public async Task Una_plantilla_que_acaba_con_quien_la_abre_da_un_fallo_y_la_siguiente_se_abre(string operacion)
    {
        var lector = Lector();

        var fallo = await AbrirAsync(lector, operacion, LecturaPdfEnProcesoAparteTests.AnidadoEnLaEstructura);

        fallo.Should().NotBeNull();
        fallo!.Codigo.Should().Be(ErroresPlantillaPdf.ArchivoNoValido);
        fallo.Mensaje.Should().Be(ErroresPlantillaPdf.MensajeArchivoNoValido);
        YaNoExisteNinguno(1);
        (await AbrirAsync(lector, operacion, UnionSobrePdfRealTests.Pdf("Uno"))).Should().BeNull();
        YaNoExisteNinguno(2);
    }

    [Theory]
    [InlineData("medir")]
    [InlineData("campos")]
    [InlineData("rellenar")]
    [InlineData("formulario")]
    [InlineData("firma")]
    public async Task Un_archivo_que_no_es_un_PDF_legible_da_el_mismo_fallo(string operacion)
    {
        var fallo = await AbrirAsync(Lector(), operacion, "%PDF-1.7 y nada más"u8.ToArray());

        fallo!.Codigo.Should().Be(ErroresPlantillaPdf.ArchivoNoValido);
    }

    /// <summary>
    /// La memoria la pide PDFium, fuera del montón de .NET: sin un tope del propio proceso llegaría a 1 GB y podría acabar con el
    /// contenedor entero. El tope solo existe en Linux, que es donde se despliega.
    /// </summary>
    [Fact]
    public async Task Una_pagina_que_pide_demasiada_memoria_nativa_acaba_con_el_proceso_aparte_y_la_siguiente_se_convierte()
    {
        if (!OperatingSystem.IsLinux())
            return;

        var lector = Lector();

        var fallo = await AbrirAsync(lector, "imagen", ConContenidoQueSeExpandeA(megas: 900));

        fallo.Should().NotBeNull();
        fallo!.Codigo.Should().Be(ErroresLecturaPdf.LimiteSuperado);
        YaNoExisteNinguno(1);
        lector.Turno.Degradado.Should().BeFalse();
        (await AbrirAsync(lector, "imagen", UnionSobrePdfRealTests.Pdf("Uno"))).Should().BeNull();
        YaNoExisteNinguno(2);
    }

    /// <summary>La mayor página que se admite (180 MiB de imagen) cabe en el tope de memoria.</summary>
    [Fact]
    public async Task Un_plano_en_el_limite_de_tamano_se_convierte_dentro_del_tope_de_memoria()
    {
        var plano = UnionSobrePdfRealTests.PdfACano(
            "<< /Type /Catalog /Pages 2 0 R >>", "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 3300 3300] >>");

        (await AbrirAsync(Lector(), "imagen", plano)).Should().BeNull();
    }

    [Fact]
    public async Task Las_paginas_que_no_caben_en_una_vuelta_no_se_devuelven_y_se_pueden_pedir_despues()
    {
        var pdf = ConPaginasRuidosas(5);
        var rasterizador = new RasterizadorPaginasPdfEnProcesoAparte(Lector());

        var primera = await rasterizador.RasterizarAsync(pdf, [0, 1, 2, 3, 4], anchoPixeles: null);

        primera.Should().OnlyContain(p => p.EsExitoso);
        primera.Count.Should().BeInRange(1, 4, "cinco páginas pasan de los 16 MiB de una vuelta");
        var pendientes = Enumerable.Range(primera.Count, 5 - primera.Count).ToList();
        (await rasterizador.RasterizarAsync(pdf, pendientes, anchoPixeles: null)).Should().NotBeEmpty().And.OnlyContain(p => p.EsExitoso);
    }

    /// <summary>Una página muy alargada se queda sin miniatura, y las demás de la misma petición la tienen.</summary>
    [Fact]
    public async Task Una_pagina_muy_alargada_no_tiene_miniatura_y_la_siguiente_si()
    {
        var pdf = ConPaginasRuidosas((14, 14_000), (595, 842));

        var paginas = await new RasterizadorPaginasPdfEnProcesoAparte(Lector()).RasterizarAsync(pdf, [0, 1], anchoPixeles: 168);

        paginas[0].Error.Codigo.Should().Be(ProtocoloPlantillaPdf.PaginaDemasiadoGrande);
        paginas[1].EsExitoso.Should().BeTrue();
    }

    /// <summary>Cada una cabe en la respuesta y las dos juntas no: la segunda se pide en la vuelta siguiente.</summary>
    [Fact]
    public async Task Dos_paginas_grandes_que_no_caben_juntas_salen_en_dos_vueltas()
    {
        var pdf = ConPaginasRuidosas((890, 1260), (2380, 2947));
        var rasterizador = new RasterizadorPaginasPdfEnProcesoAparte(Lector());

        var primera = await rasterizador.RasterizarAsync(pdf, [0, 1], anchoPixeles: null);
        var segunda = await rasterizador.RasterizarAsync(pdf, [1], anchoPixeles: null);

        var pequena = primera.Should().ContainSingle().Which;
        pequena.EsExitoso.Should().BeTrue();
        pequena.Valor.Length.Should().BeLessThan(ProcesoHerramientasPdf.BytesPorVuelta, "el control: tras ella se empieza otra");
        var grande = segunda.Should().ContainSingle().Which;
        grande.EsExitoso.Should().BeTrue();
        (pequena.Valor.Length + grande.Valor.Length).Should().BeGreaterThan(ProtocoloPlantillaPdf.MaximoBytesPaginas, "el control");
    }

    /// <summary>Una página que no existe falla sola: las demás de la misma petición llegan.</summary>
    [Fact]
    public async Task Una_pagina_que_no_se_puede_convertir_no_se_lleva_a_las_demas()
    {
        var paginas = await new RasterizadorPaginasPdfEnProcesoAparte(Lector())
            .RasterizarAsync(UnionSobrePdfRealTests.Pdf("Uno", "Dos"), [0, 7, 1], anchoPixeles: 100);

        paginas.Select(p => p.EsExitoso).Should().Equal(true, false, true);
        paginas[1].Error.Codigo.Should().Be(ProtocoloPlantillaPdf.FalloConversion);
        _arrancados.Should().ContainSingle();
    }

    [Fact]
    public async Task Una_plantilla_corriente_da_lo_mismo_que_su_motor_en_el_propio_proceso()
    {
        var lector = Lector();
        var pdf = UnionSobrePdfRealTests.PdfACano(
            "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [4 0 R] /DA (/Helv 10 Tf 0 g) >> >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Annots [4 0 R] >>",
            "<< /Type /Annot /Subtype /Widget /FT /Tx /T (NIF) /Rect [50 700 250 720] /P 3 0 R >>");

        var medidas = await new MedidorPaginasPdfEnProcesoAparte(lector).MedirAsync(pdf);
        var campos = await new ExtractorCamposAcroFormEnProcesoAparte(lector).ExtraerAsync(pdf);
        var rellena = await new RellenadorPlantillaPdfEnProcesoAparte(lector).RellenarAsync(pdf, FormatoOrigenPlantilla.PdfVisual, [Texto]);

        medidas.Valor.Should().Equal(PdfSharpMedidorPaginas.Medir(pdf)).And.Equal(new TamanoPaginaPdf(595, 842));
        campos.Valor.Should().Equal(new ExtractorCamposAcroFormService().Extraer(pdf)).And.ContainSingle(c => c.NombreCampo == "NIF");
        rellena.Valor.ValoresNoReconocidos.Should().BeEmpty();
        PdfSharpMedidorPaginas.Medir(rellena.Valor.Pdf).Should().ContainSingle();
        rellena.Valor.Pdf.Length.Should().BeGreaterThan(pdf.Length, "lleva el texto y su fuente");
    }

    [Fact]
    public async Task La_firma_en_campo_anade_una_pagina_con_los_datos_y_una_imagen_ilegible_no_estampa_nada()
    {
        var estampador = new EstampadoFirmaEnCampoEnProcesoAparte(Lector());
        var pdf = UnionSobrePdfRealTests.Pdf("Uno");

        var firmado = await estampador.EstamparAsync(pdf, Trazo, Trazo, "Ñíguez Pérez", "GestorCae",
            new DateTime(2026, 7, 1, 10, 30, 0, DateTimeKind.Utc), "Teruel");
        var sinImagen = await estampador.EstamparAsync(pdf, [1, 2, 3], null, "Ana", "GestorCae", DateTime.UtcNow, null);

        using var leido = UglyToad.PdfPig.PdfDocument.Open(firmado.Valor);
        leido.NumberOfPages.Should().Be(2);
        leido.GetPage(2).Text.Should().Contain("Ñíguez Pérez").And.Contain("01/07/2026 12:30").And.Contain("Teruel");
        sinImagen.EsFallido.Should().BeTrue();
    }

    /// <summary>Un lote de copias no abre un proceso por cada una, y una que no se puede componer no deja las demás a medias.</summary>
    [Fact]
    public async Task Las_copias_de_un_formulario_se_componen_en_un_solo_proceso()
    {
        var compositor = new CompositorFormularioCentroEnProcesoAparte(Lector());
        var pdf = UnionSobrePdfRealTests.Pdf("Uno");
        Task<Result<IReadOnlyList<ResultadoRellenoPlantilla>>> Componer(params IReadOnlyList<ElementoRellenoPlantilla>[] copias) =>
            compositor.ComponerAsync(pdf, FormatoOrigenPlantilla.PdfVisual, copias, new HashSet<Guid>(), null, 1, default);

        var copias = (await Componer([Texto], [Texto with { Valor = "Bruno Gil" }], [Texto with { Valor = "Celia Ros" }])).Valor;

        copias.Select(c => { using var p = UglyToad.PdfPig.PdfDocument.Open(c.Pdf); return p.GetPage(1).Text; }).Should().SatisfyRespectively(
            t => t.Should().Contain("Ana Pérez"), t => t.Should().Contain("Bruno Gil"), t => t.Should().Contain("Celia Ros"));
        _arrancados.Should().ContainSingle();
        (await Componer([Texto], [Texto with { Ancho = 1 }])).Error.Codigo.Should().Be(ErroresPlantillaPdf.ArchivoNoValido);
    }

    [Fact]
    public async Task Si_faltan_los_campos_configurados_se_distingue_de_un_archivo_ilegible()
    {
        var rellena = await new RellenadorPlantillaPdfEnProcesoAparte(Lector()).RellenarAsync(
            UnionSobrePdfRealTests.Pdf("Sin campos"), FormatoOrigenPlantilla.PdfConCampos, [Texto with { NombreCampoAcroForm = "NIF" }]);

        rellena.Error.Codigo.Should().Be(ErroresPlantillaPdf.CamposInexistentes);
    }

    /// <summary>
    /// 137 (sin memoria en el servidor), 143 (una parada), 150 (no hay runtime) y 5 (no se pudo poner el tope) no los decide el
    /// PDF: darlo por dañado haría sustituir una plantilla que está bien. 134 y 139 sí son suyos.
    /// </summary>
    [Theory]
    [InlineData(137, true)]
    [InlineData(143, true)]
    [InlineData(150, true)]
    [InlineData(5, true)]
    [InlineData(134, false)]
    [InlineData(139, false)]
    public async Task Un_proceso_que_interrumpe_el_sistema_no_es_un_PDF_danado(int codigo, bool interrumpido)
    {
        var lector = Lector(new UnidorPdfEnProcesoAparteTests.LanzadorDoble(
            _ => new SalidaProcesoAislado(DesenlaceProcesoAislado.Terminado, codigo, ReadOnlyMemory<byte>.Empty, 4321)));

        foreach (var operacion in new[] { "medir", "campos", "rellenar", "formulario", "firma", "imagen" })
        {
            var abrir = () => AbrirAsync(lector, operacion, [1, 2, 3]);
            if (interrumpido)
                await abrir.Should().ThrowAsync<ProcesoPdfInterrumpidoException>(operacion);
            else
                (await abrir())!.Codigo.Should().Be(operacion == "imagen" ? ErroresLecturaPdf.LimiteSuperado : ErroresPlantillaPdf.ArchivoNoValido);
        }
    }

    [Fact]
    public async Task Pasarse_de_tiempo_no_se_dice_como_un_PDF_danado()
    {
        var lector = Lector(new UnidorPdfEnProcesoAparteTests.LanzadorDoble(
            _ => new SalidaProcesoAislado(DesenlaceProcesoAislado.TiempoAgotado, null, ReadOnlyMemory<byte>.Empty, 4321)));

        foreach (var operacion in new[] { "medir", "campos", "rellenar", "formulario", "firma" })
        {
            var fallo = await AbrirAsync(lector, operacion, [1, 2, 3]);
            fallo.Should().Be(Error.Crear(ErroresPlantillaPdf.TiempoAgotado, ErroresPlantillaPdf.MensajeTiempoAgotado), operacion);
        }
    }

    [Fact]
    public async Task Sin_turno_a_tiempo_no_se_abre_y_se_dice_que_es_transitorio()
    {
        var lector = new LectorPdfEnProcesoAparte(
            new OpcionesProcesoHerramientasPdf { EsperaMaximaTurno = TimeSpan.Zero },
            new UnidorPdfEnProcesoAparteTests.LanzadorDoble(_ => throw new InvalidOperationException("No debe arrancar.")),
            NullLogger<LectorPdfEnProcesoAparte>.Instance, SondeoConRetrocesoTests.Doble<IAlertaOperativa>.CrearConArgumentos((_, _) => null));
        using var turno = await lector.Turno.EntrarAsync(TimeSpan.Zero, CancellationToken.None);

        foreach (var operacion in new[] { "medir", "campos", "rellenar", "formulario", "firma", "imagen" })
        {
            var abrir = () => AbrirAsync(lector, operacion, [1, 2, 3]);
            await abrir.Should().ThrowAsync<PresupuestoMemoriaAgotadoException>(operacion);
        }
    }

    private static byte[] ConContenidoQueSeExpandeA(int megas)
    {
        using var comprimido = new MemoryStream();
        using (var zlib = new ZLibStream(comprimido, CompressionLevel.Fastest, leaveOpen: true))
        {
            var blancos = new byte[1024 * 1024];
            Array.Fill(blancos, (byte)' ');
            for (var i = 0; i < megas; i++)
                zlib.Write(blancos);
            zlib.Write("0 0 100 100 re f"u8);
        }

        return UnionSobrePdfRealTests.PdfACano(
            "<< /Type /Catalog /Pages 2 0 R >>", "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Contents 4 0 R >>",
            $"<< /Filter /FlateDecode /Length {comprimido.Length} >>\nstream\n{Encoding.Latin1.GetString(comprimido.ToArray())}\nendstream");
    }

    /// <summary>Cada página repite, sin escalarla, la misma imagen de ruido, que en PNG apenas comprime: unos 6 MiB por cada A4. Las columnas
    /// van a distinta altura, porque iguales se comprimirían unas con otras.</summary>
    private static byte[] ConPaginasRuidosas(int cuantas) =>
        ConPaginasRuidosas([.. Enumerable.Repeat((595, 842), cuantas)]);

    private static byte[] ConPaginasRuidosas(params (int Ancho, int Alto)[] paginas)
    {
        const int ancho = 1240, alto = 1754;
        var cuantas = paginas.Length;
        var ruido = new byte[ancho * alto * 3];
        new Random(1).NextBytes(ruido);
        return UnionSobrePdfRealTests.PdfACano(
        [
            "<< /Type /Catalog /Pages 2 0 R >>",
            $"<< /Type /Pages /Kids [{string.Join(' ', Enumerable.Range(0, cuantas).Select(i => $"{i + 4} 0 R"))}] /Count {cuantas} >>",
            $"<< /Type /XObject /Subtype /Image /Width {ancho} /Height {alto} /ColorSpace /DeviceRGB /BitsPerComponent 8 /Length {ruido.Length} >>\nstream\n"
                + Encoding.Latin1.GetString(ruido) + "\nendstream",
            .. paginas.Select((p, i) =>
                $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {p.Ancho} {p.Alto}] /Contents {i + 4 + cuantas} 0 R /Resources << /XObject << /Foto 3 0 R >> >> >>"),
            .. paginas.Select(p => string.Join('\n',
                    from x in Enumerable.Range(0, (p.Ancho + 594) / 595)
                    from y in Enumerable.Range(0, (p.Alto + 841) / 842 + (p.Ancho > 595 ? 1 : 0))
                    select string.Create(CultureInfo.InvariantCulture, $"q 595.2 0 0 841.92 {x * 595.2} {y * 841.92 - x * 100} cm /Foto Do Q")))
                .Select(dibujar => $"<< /Length {dibujar.Length} >>\nstream\n{dibujar}\nendstream"),
        ]);
    }

    private void YaNoExisteNinguno(int arrancados)
    {
        _arrancados.Should().HaveCount(arrancados);
        foreach (var id in _arrancados)
        {
            var existe = () =>
            {
                using var proceso = Process.GetProcessById(id);
                return !proceso.HasExited;
            };
            try
            {
                existe().Should().BeFalse("el proceso {0} ya respondió o se cortó", id);
            }
            catch (ArgumentException)
            {
                // Ya no existe.
            }
        }
    }
}
