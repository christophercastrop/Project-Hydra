using CaeManager.Application.Common;
using CaeManager.Application.HerramientasPdf;
using CaeManager.Web.Documentos;
using FluentAssertions;
using PdfSharp.Pdf;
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

        var pdf = await ConversorArchivosPdf.UnificarAsync([(normal, "documento.pdf")], new ConversorWordFalso(), CombinadorPdfDePrueba.Real());

        System.Text.Encoding.ASCII.GetString(pdf, 0, 5).Should().Be("%PDF-");
    }

    // La lectura de /Count y su plazo se prueban en LectorRecuentoPaginasPdfSinAbrirTests.
    [Fact]
    public async Task La_subida_admite_dos_mil_paginas_aunque_Unir_tenga_otro_tope()
    {
        var entrada = CrearPdfConPaginas(1000);
        var resultado = await ConversorArchivosPdf.UnificarAsync([(entrada, "a.pdf"), (entrada, "b.pdf")],
            new ConversorWordFalso(), CombinadorPdfDePrueba.Real());

        using var flujo = new MemoryStream(resultado);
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
        var bombaIlegible = System.Text.Encoding.Latin1.GetBytes(
            "%PDF-1.4\n" +
            "1 0 obj\n<</Type/Catalog/Pages 2 0 R>>\nendobj\n" +
            "2 0 obj\n<</Type/Pages/Count 999999/Kids[]>>\nendobj\n" +
            "AQUI NO HAY TABLA XREF VALIDA, SOLO BASURA DELIBERADA\n" +
            "trailer\n<</Root 1 0 R/Size 3>>\n" +
            "startxref\n0\n%%EOF");

        var convertir = async () => await ConversorArchivosPdf.UnificarAsync(
            [(bombaIlegible, "bomba.pdf")], new ConversorWordFalso(), CombinadorPdfDePrueba.Real());

        var excepcion = await convertir.Should().ThrowAsync<InvalidDataException>();
        excepcion.Which.Message.Should().Contain("2000 páginas");
    }

    [Fact]
    public async Task Si_la_escritura_del_hijo_sigue_pendiente_se_conservan_ambas_reservas_y_se_pide_reintentar()
    {
        var presupuesto = new PresupuestoMemoriaDocumentos(
            Microsoft.Extensions.Options.Options.Create(new OpcionesPresupuestoMemoriaDocumentos()), TimeProvider.System);
        using (var lectura = await presupuesto.ReservarAsync(100))
        using (var imagen = await presupuesto.ReservarAsync(200))
        {
            Func<Task> convertir = () => ConversorArchivosPdf.UnificarAsync([(CrearPdfConPaginas(1), "uno.pdf")],
                new ConversorWordFalso(), new EntradaPendiente(), lectura, imagen);
            await convertir.Should().ThrowAsync<PresupuestoMemoriaAgotadoException>();
        }

        presupuesto.Reservado.Should().Be(300);
    }

    private sealed class EntradaPendiente : ICombinadorPdfSubida
    {
        public Task<byte[]> CombinarAsync(int cantidad, Func<int, CancellationToken, Task<byte[]>> obtenerPdf,
            bool exigirPaginas, Action<int?>? alCambiarOrigen, CancellationToken cancellationToken) =>
            throw new EntradaPdfRetenidaException();
    }

    private sealed class ConversorWordFalso : IConversorWordPdfService
    {
        public Task<byte[]> ConvertirAPdfAsync(byte[] contenidoDocx, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
