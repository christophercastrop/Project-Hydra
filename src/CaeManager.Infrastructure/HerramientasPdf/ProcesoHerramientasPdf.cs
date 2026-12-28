using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using CaeManager.Application.Common;
using CaeManager.Domain.Common;
using CaeManager.Infrastructure.DocumentosIa;
using CaeManager.Infrastructure.Firmas;
using CaeManager.Infrastructure.Plantillas;
using Microsoft.Extensions.Logging.Abstractions;
using PdfSharp.Pdf;
using static CaeManager.Infrastructure.HerramientasPdf.ProtocoloProcesoHerramientasPdf;

namespace CaeManager.Infrastructure.HerramientasPdf;

/// <summary>
/// El lado del proceso aparte: <c>dotnet CaeManager.Web.dll --proceso-herramientas-pdf</c>. Program.cs entra aquí antes de
/// construir la aplicación (sin configuración, sin base de datos, sin registro), lee una petición de la entrada estándar,
/// abre los PDF con <see cref="PdfSharpUnidorPdf"/> (Unir, combinar subidas e inspeccionar antes de firmar en campo),
/// <see cref="PdfSharpDivisorPdf"/> (Dividir) o los lectores de los análisis (<see cref="LectorPdfEnProcesoAparte"/>) y escribe la
/// respuesta en la salida estándar (<see cref="ProtocoloProcesoHerramientasPdf"/>). Corre con el entorno vacío y el límite
/// de memoria que le pone <see cref="EjecutorProcesoHerramientasPdf"/>, que además lo mata si pasa de su tiempo. Es el único
/// sitio desde el que se llama a esos motores, también los de las plantillas, los formularios de Centro y la firma en campo, y el que
/// convierte páginas en imagen.
/// </summary>
public static class ProcesoHerramientasPdf
{
    public const string Argumento = "--proceso-herramientas-pdf";

    public const int CodigoRespuestaEscrita = 0;

    /// <summary>La petición no cuadra con el protocolo: un fallo de TALVEG, no del PDF.</summary>
    public const int CodigoPeticionInvalida = 2;

    /// <summary>El análisis agotó el límite de memoria del proceso.</summary>
    public const int CodigoSinMemoria = 3;

    /// <summary>El guardado de la subida falló. La salida puede contener un PDF parcial.</summary>
    public const int CodigoFalloGuardado = 4;

    /// <summary>No se pudo poner el tope de memoria: no se abrió nada. No dice nada del PDF.</summary>
    public const int CodigoSinTopeDeMemoria = 5;

    /// <summary>
    /// En Linux, se ofrece como primera víctima del OOM killer: el límite de .NET acota su montón, no el runtime ni la memoria
    /// nativa, y el proceso comparte el techo de memoria del contenedor con el proceso web. Si el contenedor se queda sin
    /// memoria, que muera este y no la aplicación. Subir el propio valor no necesita privilegios. Solo lo llama Program.cs al
    /// entrar en modo proceso aparte, nunca un test que corre dentro de su propio proceso.
    /// </summary>
    public static void PreferirComoVictimaDeFaltaDeMemoria()
    {
        if (!OperatingSystem.IsLinux())
            return;

        try
        {
            File.WriteAllText("/proc/self/oom_score_adj", "1000");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Mejor esfuerzo: sin esto sigue habiendo límite de montón y de tiempo.
        }
    }

    /// <summary>
    /// Pone al propio proceso el tope de memoria total que le pasó <see cref="EjecutorProcesoHerramientasPdf"/>, si le pasó
    /// alguno. El límite de .NET solo acota su montón, y quien convierte páginas en imagen es una librería nativa: sin esto un
    /// PDF de menos de 1 MB le hacía reservar casi 2 GB. Al llegar al tope la reserva falla y el proceso muere. Solo en Linux,
    /// donde corre la aplicación; si no se puede poner, no se abre ningún PDF. Solo lo llama Program.cs.
    /// </summary>
    /// <returns>Falso si había un tope que poner y no se pudo.</returns>
    public static bool AcotarMemoriaTotal()
    {
        if (!OperatingSystem.IsLinux()
            || !ulong.TryParse(Environment.GetEnvironmentVariable(VariableMemoriaTotal), CultureInfo.InvariantCulture, out var bytes))
            return true;

        var limite = new LimiteDelSistema { Actual = (nuint)bytes, Maximo = (nuint)bytes };
        return PonerLimite(LimiteDeDatos, ref limite) == 0;
    }

    /// <summary>En bytes. La pone quien lanza el proceso.</summary>
    internal const string VariableMemoriaTotal = "TALVEG_PDF_MEMORIA_TOTAL";

    /// <summary>RLIMIT_DATA: la memoria privada que el proceso puede escribir, con la de las librerías nativas. No cuenta el espacio solo reservado.</summary>
    private const int LimiteDeDatos = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct LimiteDelSistema
    {
        public nuint Actual;
        public nuint Maximo;
    }

    [DllImport("libc", EntryPoint = "setrlimit", SetLastError = true)]
    private static extern int PonerLimite(int recurso, ref LimiteDelSistema limite);

    /// <summary>
    /// Pasado cualquiera de los dos no se empieza otra página en la misma vuelta: el primero acota lo que el proceso web recibe
    /// de golpe, y el segundo, lo que se retiene el turno. La primera se hace siempre. Vale también para las copias de un formulario.
    /// </summary>
    internal const int BytesPorVuelta = 16 * 1024 * 1024;

    /// <summary>El tope de la respuesta, menos lo que ocupan sus códigos y longitudes.</summary>
    private const int MaximoBytesJuntos = ProtocoloPlantillaPdf.MaximoBytesPaginas - 1024 * 1024;

    private static readonly TimeSpan TiempoPorVuelta = TimeSpan.FromSeconds(5);

    private static IReadOnlyList<Result<byte[]>> Rasterizar(byte[] pdf, IReadOnlyList<int> indices, int? anchoPixeles)
    {
        var conversor = new PdfToPngRasterizadorPaginasPdfService(NullLogger<PdfToPngRasterizadorPaginasPdfService>.Instance);
        return EnUnaVuelta(indices,
            indice => anchoPixeles is { } ancho ? conversor.RasterizarMiniatura(pdf, indice, ancho) : conversor.RasterizarPagina(pdf, indice),
            pagina => pagina.EsExitoso ? pagina.Valor.Length : 0);
    }

    private static IReadOnlyList<ResultadoRellenoPlantilla> Componer(byte[] pdf, ProtocoloPlantillaPdf.Formulario formulario)
    {
        var compositor = new CompositorFormularioCentroPdf(new RellenadorPlantillaPdfService());
        return EnUnaVuelta(formulario.Copias,
            elementos => compositor.Componer(pdf, formulario.Formato, elementos, formulario.Abiertos,
                formulario.PaginaTabla, formulario.Repeticiones, CancellationToken.None),
            copia => copia.Pdf.Length);
    }

    private static List<TResultado> EnUnaVuelta<T, TResultado>(IReadOnlyList<T> pedidos, Func<T, TResultado> hacer, Func<TResultado, int> bytesDe)
    {
        var hechos = new List<TResultado>();
        var inicio = Stopwatch.GetTimestamp();
        long bytes = 0;
        foreach (var pedido in pedidos)
        {
            if (hechos.Count > 0 && (bytes >= BytesPorVuelta || Stopwatch.GetElapsedTime(inicio) >= TiempoPorVuelta))
                break;

            var hecho = hacer(pedido);
            // Juntas no cabrían en la respuesta: esta se vuelve a pedir y sale en la vuelta siguiente, sola.
            if (hechos.Count > 0 && bytes + bytesDe(hecho) > MaximoBytesJuntos)
                break;

            hechos.Add(hecho);
            bytes += bytesDe(hecho);
        }

        return hechos;
    }

    /// <summary>
    /// El fallo de un motor de plantillas es del PDF: ni su texto ni el de PDFsharp salen de aquí, porque pueden llevar contenido
    /// del archivo.
    /// </summary>
    private static Result<T> AbriendoPlantilla<T>(Func<T> abrir)
    {
        try
        {
            return Result.Exito(abrir());
        }
        catch (CamposAcroFormFaltantesException)
        {
            return Fallo(ErroresPlantillaPdf.CamposInexistentes);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return Fallo(ErroresPlantillaPdf.ArchivoNoValido);
        }

        static Result<T> Fallo(string codigo) => Result.Fallo<T>(Error.Crear(codigo, ProtocoloPlantillaPdf.MensajeDePlantilla(codigo)));
    }

    public static int Ejecutar(Stream entrada, Stream salida)
    {
        try
        {
            var peticion = ProtocoloProcesoHerramientasPdf.LeerPeticion(entrada);
            if (peticion is null)
                return CodigoPeticionInvalida;

            switch (peticion.Operacion)
            {
                case OperacionSubida:
                case OperacionSubidaConPaginas:
                    return CombinarSubida(entrada, salida, peticion.CantidadSubida, peticion.Operacion == OperacionSubidaConPaginas);

                case ProtocoloProcesoHerramientasPdf.OperacionAbrirParaDividir:
                    ProtocoloProcesoHerramientasPdf.EscribirApertura(salida, Divisor().AbrirParaMedir(peticion.Pdfs[0]));
                    break;

                case ProtocoloProcesoHerramientasPdf.OperacionExtraerTramo:
                    var tramo = peticion.Tramo!;
                    ProtocoloProcesoHerramientasPdf.EscribirTramo(salida,
                        Divisor().ExtraerTramo(peticion.Pdfs[0], tramo.PaginaInicial, tramo.PaginaFinal, tramo.Cota));
                    break;

                case ProtocoloProcesoHerramientasPdf.OperacionInspeccionar:
                    ProtocoloProcesoHerramientasPdf.EscribirInspeccion(salida, Unidor().Inspeccionar(peticion.Pdfs[0]));
                    break;

                case OperacionInspeccionarParaFirmar:
                    EscribirInspeccion(salida, Unidor().InspeccionarParaFirmar(peticion.Pdfs[0]));
                    break;

                case OperacionLeerTexto:
                    ProtocoloLecturaPdf.EscribirTexto(salida,
                        new PdfSharpExtractorTextoDigitalService(NullLogger<PdfSharpExtractorTextoDigitalService>.Instance).ExtraerTextoPorPagina(peticion.Pdfs[0]));
                    break;

                case OperacionClasificar:
                    ProtocoloLecturaPdf.EscribirClasificacion(salida,
                        new PdfSharpClasificadorDocumentoService(NullLogger<PdfSharpClasificadorDocumentoService>.Instance).ClasificarPdf(peticion.Pdfs[0]));
                    break;

                case OperacionLocalizarFirmas:
                    ProtocoloLecturaPdf.EscribirFirmas(salida,
                        new PdfSharpLocalizadorFirmas(NullLogger<PdfSharpLocalizadorFirmas>.Instance).Localizar(peticion.Pdfs[0]));
                    break;

                case OperacionLeerPalabras:
                    // El tope de tamaño de cada herramienta ya lo comprobó el proceso web.
                    ProtocoloLecturaPdf.EscribirPalabras(salida,
                        new PdfPigExtractorPalabrasPdf(NullLogger<PdfPigExtractorPalabrasPdf>.Instance).ExtraerPalabras(peticion.Pdfs[0], MaximoBytesPdfLectura));
                    break;

                case OperacionMedirPaginas:
                    ProtocoloPlantillaPdf.EscribirMedidas(salida, AbriendoPlantilla(() => PdfSharpMedidorPaginas.Medir(peticion.Pdfs[0])));
                    break;

                case OperacionLeerCampos:
                    ProtocoloPlantillaPdf.EscribirCampos(salida, AbriendoPlantilla(() => new ExtractorCamposAcroFormService().Extraer(peticion.Pdfs[0])));
                    break;

                case OperacionRellenar:
                    if (ProtocoloPlantillaPdf.LeerParametrosRelleno(peticion.Pdfs[1]) is not { } relleno)
                        return CodigoPeticionInvalida;
                    ProtocoloPlantillaPdf.EscribirRelleno(salida, AbriendoPlantilla(() =>
                        new RellenadorPlantillaPdfService().Rellenar(peticion.Pdfs[0], relleno.Formato, relleno.Elementos)));
                    break;

                case OperacionComponerFormulario:
                    if (ProtocoloPlantillaPdf.LeerParametrosFormulario(peticion.Pdfs[1]) is not { } formulario)
                        return CodigoPeticionInvalida;
                    ProtocoloPlantillaPdf.EscribirFormularios(salida, AbriendoPlantilla(() => Componer(peticion.Pdfs[0], formulario)));
                    break;

                case OperacionEstamparFirma:
                    if (ProtocoloPlantillaPdf.LeerParametrosFirma(peticion.Pdfs[1]) is not { } firma)
                        return CodigoPeticionInvalida;
                    ProtocoloPlantillaPdf.EscribirFirmado(salida, AbriendoPlantilla(() => new EstampadoFirmaEnCampoPdfService().Estampar(
                        peticion.Pdfs[0], firma.FirmaPng, firma.SelloPng, firma.FirmanteNombre, firma.FirmanteRol, firma.FirmadoEnUtc, firma.Ubicacion)));
                    break;

                case OperacionRasterizar:
                    if (ProtocoloPlantillaPdf.LeerParametrosRasterizado(peticion.Pdfs[1]) is not { } rasterizado)
                        return CodigoPeticionInvalida;
                    ProtocoloPlantillaPdf.EscribirPaginas(salida, Rasterizar(peticion.Pdfs[0], rasterizado.Indices, rasterizado.AnchoPixeles));
                    break;

                default:
                    ProtocoloProcesoHerramientasPdf.EscribirUnion(salida, Unidor().Unir(peticion.Pdfs));
                    break;
            }

            return CodigoRespuestaEscrita;
        }
        catch (OutOfMemoryException)
        {
            // El motor deja pasar la falta de memoria a propósito: aquí es el límite duro haciendo su trabajo.
            return CodigoSinMemoria;
        }
    }

    private static int CombinarSubida(Stream entrada, Stream salida, int cantidad, bool exigirPaginas)
    {
        var guardando = false;
        try
        {
            using var combinado = new PdfDocument();
            Span<byte> longitud = stackalloc byte[BytesLongitudSubida];
            for (var i = 0; i < cantidad; i++)
            {
                entrada.ReadExactly(longitud);
                var bytes = BinaryPrimitives.ReadInt32LittleEndian(longitud);
                if (bytes is < 0 or > MaximoBytesPdfSubida)
                    return CodigoPeticionInvalida;

                var pdf = new byte[bytes];
                entrada.ReadExactly(pdf);
                var estado = PdfSharpUnidorPdf.IncorporarSubida(combinado, pdf, exigirPaginas, esLaUnica: cantidad == 1);
                salida.WriteByte(estado);
                salida.Flush();
                if (FirmaDeEntradaIncorporada(estado) is null)
                    return CodigoRespuestaEscrita;
            }

            if (entrada.ReadByte() != -1)
                return CodigoPeticionInvalida;

            // Una vez incorporadas todas las entradas, cualquier fallo invalida la salida entera.
            guardando = true;
            using var resultado = new FlujoSalidaPdfSubida(salida, MaximoBytesPdfSubida);
            combinado.Save(resultado, closeStream: false);
            if (resultado.CotaSuperada)
                return CodigoFalloGuardado;
            BinaryPrimitives.WriteInt32LittleEndian(longitud, (int)resultado.Length);
            salida.Write(longitud);
            salida.Flush();
            return CodigoRespuestaEscrita;
        }
        catch (EndOfStreamException) when (!guardando)
        {
            return CodigoPeticionInvalida;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (guardando)
                return CodigoFalloGuardado;

            // Nunca enviar texto de PDFsharp: puede incluir contenido del archivo.
            salida.WriteByte(NoConvertible);
            return CodigoRespuestaEscrita;
        }
    }

    private static PdfSharpUnidorPdf Unidor() => new(NullLogger<PdfSharpUnidorPdf>.Instance);

    private static PdfSharpDivisorPdf Divisor() => new(NullLogger<PdfSharpDivisorPdf>.Instance);
}
