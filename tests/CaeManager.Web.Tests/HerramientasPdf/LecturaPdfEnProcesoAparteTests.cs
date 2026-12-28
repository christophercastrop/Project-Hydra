using System.Diagnostics;
using System.Text;
using CaeManager.Application.Common;
using CaeManager.Application.HerramientasPdf;
using CaeManager.Domain.Common;
using CaeManager.Infrastructure.DocumentosIa;
using CaeManager.Infrastructure.Firmas;
using CaeManager.Infrastructure.HerramientasPdf;
using CaeManager.Web.Tests.Coordinacion;
using CaeManager.Web.Tests.Email;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CaeManager.Web.Tests.HerramientasPdf;

/// <summary>
/// Las lecturas que hacen los análisis, con el proceso aparte de verdad (<c>dotnet CaeManager.Web.dll
/// --proceso-herramientas-pdf</c>). El proceso de los tests hace de proceso web: un PDF que acaba con quien lo lee acabaría
/// con la propia ejecución de las pruebas si se leyera aquí.
/// </summary>
public sealed class LecturaPdfEnProcesoAparteTests
{
    private const int Niveles = 100_000;
    private const long MaximoBytes = 50L * 1024 * 1024;

    private readonly List<int> _arrancados = [];

    private LectorPdfEnProcesoAparte Lector(double segundos = 60) => new(
        new OpcionesProcesoHerramientasPdf
        {
            RutaEnsamblado = Path.Combine(AppContext.BaseDirectory, "CaeManager.Web.dll"),
            TiempoMaximoLectura = TimeSpan.FromSeconds(segundos),
            EsperaMaximaTurno = TimeSpan.FromSeconds(60),
        },
        new LanzadorProcesoAislado(NullLogger<LanzadorProcesoAislado>.Instance) { AlArrancar = id => { lock (_arrancados) _arrancados.Add(id); } },
        NullLogger<LectorPdfEnProcesoAparte>.Instance, Alerta(_ => { }));

    private static IAlertaOperativa Alerta(Action<string> alEmitir) => SondeoConRetrocesoTests.Doble<IAlertaOperativa>.CrearConArgumentos((m, argumentos) =>
    {
        if (m.Name == nameof(IAlertaOperativa.Emitir)) alEmitir((string)argumentos[0]!);
        return null;
    });

    private static byte[] ConContenido(string contenido, string recursos = "") => UnionSobrePdfRealTests.PdfACano(
        "<< /Type /Catalog /Pages 2 0 R >>",
        "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
        $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Contents 4 0 R {recursos} >>",
        $"<< /Length {contenido.Length} >>\nstream\n{contenido}\nendstream");

    internal static readonly byte[] AnidadoEnLaPagina = ConContenido(new string('[', Niveles));

    internal static readonly byte[] AnidadoEnLaEstructura = UnionSobrePdfRealTests.PdfACano(
        "<< /Type /Catalog /Pages 2 0 R >>",
        "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
        "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Otro 4 0 R >>",
        new string('[', Niveles) + new string(']', Niveles));

    private static readonly byte[] ConMuchasOperaciones =
        ConContenido("BT /F1 10 Tf 50 700 Td " + new StringBuilder(21_000_000).Insert(0, "(a) Tj ", 3_000_000) + "ET",
            "/Resources << /Font << /F1 << /Type /Font /Subtype /Type1 /BaseFont /Helvetica >> >> >>");

    private static byte[] Pdf(string cual) => cual switch
    {
        "pagina" => AnidadoEnLaPagina,
        "estructura" => AnidadoEnLaEstructura,
        _ => ConMuchasOperaciones,
    };

    /// <returns>El fallo, o <c>null</c> si se leyó.</returns>
    private static async Task<Error?> LeerAsync(LectorPdfEnProcesoAparte lector, string lectura, byte[] pdf) => lectura switch
    {
        "texto" => Fallo(await new ExtractorTextoDigitalEnProcesoAparte(lector).ExtraerTextoPorPaginaAsync(pdf)),
        "clasificacion" => Fallo(await new ClasificadorDocumentoEnProcesoAparte(lector).ClasificarAsync(pdf, "documento.pdf")),
        "firmas" => Fallo(await new LocalizadorFirmasPdfEnProcesoAparte(lector).LocalizarAsync(pdf, CancellationToken.None)),
        _ => Fallo(await new ExtractorPalabrasPdfEnProcesoAparte(lector).ExtraerPalabrasAsync(pdf, MaximoBytes, CancellationToken.None)),
    };

    private static Error? Fallo<T>(Result<T> resultado) => resultado.EsFallido ? resultado.Error : null;

    /// <summary>Quien lo pidió recibe un fallo que no se reintenta, no queda ningún proceso y el siguiente PDF se lee.</summary>
    [Theory]
    [InlineData("texto", "pagina")]
    [InlineData("texto", "estructura")]
    [InlineData("texto", "operaciones")]
    [InlineData("clasificacion", "pagina")]
    [InlineData("clasificacion", "estructura")]
    [InlineData("firmas", "estructura")]
    [InlineData("palabras", "operaciones")]
    public async Task Un_PDF_que_pasa_el_limite_acaba_con_el_proceso_aparte_y_el_siguiente_se_lee(string lectura, string pdf)
    {
        var lector = Lector();

        var fallo = await LeerAsync(lector, lectura, Pdf(pdf));

        fallo.Should().NotBeNull();
        fallo!.Codigo.Should().Be(ErroresLecturaPdf.LimiteSuperado);
        YaNoExisteNinguno();
        lector.Turno.Degradado.Should().BeFalse();
        (await LeerAsync(lector, lectura, UnionSobrePdfRealTests.Pdf("Uno"))).Should().BeNull();
        YaNoExisteNinguno();
    }

    /// <summary>Uno que se leería sin problema: solo el tiempo lo corta, porque el proceso no llega a arrancar en ese plazo.</summary>
    [Fact]
    public async Task Un_PDF_que_pasa_su_tiempo_se_corta()
    {
        var fallo = await LeerAsync(Lector(segundos: 0.02), "palabras", UnionSobrePdfRealTests.Pdf("Uno"));

        fallo.Should().NotBeNull();
        fallo!.Codigo.Should().Be(ErroresLecturaPdf.LimiteSuperado);
        YaNoExisteNinguno();
    }

    [Fact]
    public async Task Varios_PDF_que_pasan_el_limite_a_la_vez_no_dejan_procesos_ni_impiden_leer_los_demas()
    {
        var lector = Lector();

        var lecturas = Enumerable.Range(0, 9)
            .Select(i => LeerAsync(lector, "texto", i % 3 == 2 ? UnionSobrePdfRealTests.Pdf($"Hoja {i}") : AnidadoEnLaPagina));
        var fallos = await Task.WhenAll(lecturas);

        fallos.Count(f => f is null).Should().Be(3);
        fallos.Count(f => f?.Codigo == ErroresLecturaPdf.LimiteSuperado).Should().Be(6);
        _arrancados.Should().HaveCount(9);
        YaNoExisteNinguno();
    }

    [Fact]
    public async Task Un_PDF_corriente_da_lo_mismo_que_su_lector_en_el_propio_proceso()
    {
        var lector = Lector();
        var pdf = UnionSobrePdfRealTests.Pdf("Certificado de aptitud con texto suficiente para contar", "Segunda página, con acentos: ñ á");

        var texto = await new ExtractorTextoDigitalEnProcesoAparte(lector).ExtraerTextoPorPaginaAsync(pdf);
        var clasificacion = await new ClasificadorDocumentoEnProcesoAparte(lector).ClasificarAsync(pdf, "documento.pdf");
        var palabras = await new ExtractorPalabrasPdfEnProcesoAparte(lector).ExtraerPalabrasAsync(pdf, MaximoBytes, CancellationToken.None);

        texto.Valor.Should().Equal(new PdfSharpExtractorTextoDigitalService(NullLogger<PdfSharpExtractorTextoDigitalService>.Instance).ExtraerTextoPorPagina(pdf).Valor);
        texto.Valor.Should().HaveCount(2);
        clasificacion.Valor.Should().BeEquivalentTo(
            new PdfSharpClasificadorDocumentoService(NullLogger<PdfSharpClasificadorDocumentoService>.Instance).ClasificarPdf(pdf).Valor);
        palabras.Valor.Should().BeEquivalentTo(
            new PdfPigExtractorPalabrasPdf(NullLogger<PdfPigExtractorPalabrasPdf>.Instance)
                .ExtraerPalabras(pdf, MaximoBytes).Valor,
            opciones => opciones.WithStrictOrdering());
        palabras.Valor.SelectMany(p => p.Palabras).Should().Contain(p => p.Texto == "aptitud");
    }

    /// <summary>
    /// El archivo dice tener tres páginas y solo se llega a dos, o la tercera no está: puede ser la que dice «No apto» o la del
    /// Trabajador que se daría de baja, así que no se devuelve ninguna.
    /// </summary>
    [Theory]
    [InlineData("texto", false)]
    [InlineData("clasificacion", false)]
    [InlineData("palabras", false)]
    [InlineData("texto", true)]
    [InlineData("clasificacion", true)]
    [InlineData("palabras", true)]
    public async Task Un_PDF_al_que_le_falta_una_pagina_no_se_da_por_leido(string lectura, bool enElArbol)
    {
        var fallo = await LeerAsync(Lector(), lectura, ConTresPaginas(enElArbol ? "3 0 R 4 0 R 9 0 R" : "3 0 R 4 0 R"));

        fallo.Should().NotBeNull();
        if (!enElArbol || lectura == "palabras")
            fallo!.Codigo.Should().Be(ErroresLecturaPdf.PaginasIncompletas);
        (await LeerAsync(Lector(), lectura, ConTresPaginas("3 0 R 4 0 R 5 0 R"))).Should().BeNull("control: con las tres se lee");
    }

    internal static byte[] ConTresPaginas(string paginas) => UnionSobrePdfRealTests.PdfACano(
        "<< /Type /Catalog /Pages 2 0 R >>",
        $"<< /Type /Pages /Kids [{paginas}] /Count 3 >>",
        "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Contents 6 0 R /Resources << /Font << /F1 7 0 R >> >> >>",
        "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Contents 6 0 R /Resources << /Font << /F1 7 0 R >> >> >>",
        "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Contents 6 0 R /Resources << /Font << /F1 7 0 R >> >> >>",
        "<< /Length 38 >>\nstream\nBT /F1 10 Tf 50 700 Td (Una hoja) Tj ET\nendstream",
        "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>");

    /// <summary>Se puede subir un PDF de hasta 200 MiB: uno que pasa de 50 no puede quedarse sin leer por su tamaño.</summary>
    [Theory]
    [InlineData("texto")]
    [InlineData("clasificacion")]
    [InlineData("firmas")]
    public async Task Un_PDF_de_mas_de_50_MiB_se_lee(string lectura)
    {
        var pdf = UnionSobrePdfRealTests.PdfACano(
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Contents 4 0 R /Resources << /Font << /F1 5 0 R >> /XObject << /Foto 6 0 R >> >> >>",
            "<< /Length 38 >>\nstream\nBT /F1 10 Tf 50 700 Td (Una hoja) Tj ET\nendstream",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>",
            $"<< /Type /XObject /Subtype /Image /Width 1 /Height 1 /ColorSpace /DeviceGray /BitsPerComponent 8 /Length {MaximoBytes + 1} >>\nstream\n"
                + new string('0', (int)MaximoBytes + 1) + "\nendstream");

        (await LeerAsync(Lector(), lectura, pdf)).Should().BeNull();
    }

    /// <summary>La firma está detrás de los topes del recorrido: decir «no hay firmas», o dar solo las vistas, sería falso.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Un_formulario_que_no_se_recorre_entero_no_da_por_buenas_las_firmas_vistas(bool muchos)
    {
        var fallo = await LeerAsync(Lector(), "firmas", ConFirmaDetrasDe(muchos ? 5_100 : 40, enCadena: !muchos));

        fallo.Should().NotBeNull();
        fallo!.Codigo.Should().Be("VerificadorFirmaPdf.DemasiadosCampos");
        (await LeerAsync(Lector(), "firmas", ConFirmaDetrasDe(20, enCadena: !muchos))).Should().BeNull("control: dentro de los topes se recorre");
    }

    private static byte[] ConFirmaDetrasDe(int campos, bool enCadena)
    {
        const string firma = "<< /FT /Sig /T (Firma) /V << /Type /Sig /ByteRange [0 1 2 3] /Contents <00> >> >>";
        var formulario = enCadena
            ? string.Concat(Enumerable.Repeat("<< /T (G) /Kids [", campos)) + firma + string.Concat(Enumerable.Repeat("] >>", campos))
            : firma + string.Concat(Enumerable.Range(0, campos).Select(i => $" << /FT /Tx /T (C{i}) >>"));
        return UnionSobrePdfRealTests.PdfACano(
            $"<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [{formulario}] >> >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] >>");
    }

    [Fact]
    public async Task Las_firmas_de_un_PDF_firmado_llegan_iguales()
    {
        var pdf = PdfFirmadoDePrueba.Crear();

        var situadas = await new LocalizadorFirmasPdfEnProcesoAparte(Lector()).LocalizarAsync(pdf, CancellationToken.None);

        situadas.Valor.Should().ContainSingle();
        situadas.Valor.Should().BeEquivalentTo(
            new PdfSharpLocalizadorFirmas(NullLogger<PdfSharpLocalizadorFirmas>.Instance).Localizar(pdf).Valor);
    }

    [Theory]
    [InlineData("foto.jpg")]
    [InlineData("FOTO.JPEG")]
    [InlineData("escaneo.png")]
    [InlineData("foto.heic")]
    public async Task Una_imagen_suelta_se_reconoce_por_la_extension_sin_arrancar_ningun_proceso(string nombreArchivo)
    {
        var clasificacion = await new ClasificadorDocumentoEnProcesoAparte(Lector()).ClasificarAsync([1, 2, 3], nombreArchivo);

        clasificacion.Valor.Tipo.Should().Be(TipoContenidoDocumento.Imagen);
        clasificacion.Valor.TotalPaginas.Should().Be(1);
        _arrancados.Should().BeEmpty();
    }

    /// <summary>Sin turno no se ha leído nada: es transitorio, y quien lo pidió no puede tomarlo por un PDF sin texto.</summary>
    [Fact]
    public async Task Sin_turno_a_tiempo_no_se_lee_y_se_dice_que_es_transitorio()
    {
        var lector = new LectorPdfEnProcesoAparte(
            new OpcionesProcesoHerramientasPdf { EsperaMaximaTurno = TimeSpan.Zero },
            new UnidorPdfEnProcesoAparteTests.LanzadorDoble(_ => throw new InvalidOperationException("No debe arrancar.")),
            NullLogger<LectorPdfEnProcesoAparte>.Instance, Alerta(_ => { }));
        using var turno = await lector.Turno.EntrarAsync(TimeSpan.Zero, CancellationToken.None);

        foreach (var lectura in new[] { "texto", "clasificacion", "firmas", "palabras" })
        {
            var leer = () => LeerAsync(lector, lectura, [1, 2, 3]);
            await leer.Should().ThrowAsync<PresupuestoMemoriaAgotadoException>();
        }
    }

    /// <summary>La instancia se queda sin leer hasta reiniciarla: solo el registro no avisaría a nadie.</summary>
    [Fact]
    public async Task Si_no_consta_que_terminara_el_proceso_se_avisa_a_la_guardia_sin_nada_del_Documento()
    {
        var avisos = new List<string>();
        var lector = new LectorPdfEnProcesoAparte(
            new OpcionesProcesoHerramientasPdf(),
            new UnidorPdfEnProcesoAparteTests.LanzadorDoble(_ => throw new ProcesoAisladoSinTerminarException(4321)),
            NullLogger<LectorPdfEnProcesoAparte>.Instance, Alerta(avisos.Add));

        var leer = () => LeerAsync(lector, "palabras", [1, 2, 3]);

        await leer.Should().ThrowAsync<EntradaPdfRetenidaException>();
        avisos.Should().Equal(
            "Sin servicio en esta instancia hasta reiniciarla: La lectura automática de PDF, las plantillas, los formularios de Centro, la firma en campo y las páginas en imagen. No se pudo confirmar que terminara un proceso aislado.");
    }

    private void YaNoExisteNinguno()
    {
        _arrancados.Should().NotBeEmpty();
        foreach (var id in _arrancados)
        {
            var existe = true;
            try
            {
                using var proceso = Process.GetProcessById(id);
                existe = !proceso.HasExited;
            }
            catch (ArgumentException)
            {
                existe = false;
            }

            existe.Should().BeFalse("el proceso {0} ya respondió o se cortó", id);
        }
    }
}
