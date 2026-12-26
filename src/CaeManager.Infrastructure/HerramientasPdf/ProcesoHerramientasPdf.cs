using System.Buffers.Binary;
using Microsoft.Extensions.Logging.Abstractions;
using PdfSharp.Pdf;
using static CaeManager.Infrastructure.HerramientasPdf.ProtocoloProcesoHerramientasPdf;

namespace CaeManager.Infrastructure.HerramientasPdf;

/// <summary>
/// El lado del proceso aparte: <c>dotnet CaeManager.Web.dll --proceso-herramientas-pdf</c>. Program.cs entra aquí antes de
/// construir la aplicación (sin configuración, sin base de datos, sin registro), lee una petición de la entrada estándar,
/// abre los PDF con <see cref="PdfSharpUnidorPdf"/> (Unir, combinar subidas e inspeccionar antes de firmar en campo) o <see cref="PdfSharpDivisorPdf"/> (Dividir) y escribe la
/// respuesta en la salida estándar (<see cref="ProtocoloProcesoHerramientasPdf"/>). Corre con el entorno vacío y el límite
/// de memoria que le pone <see cref="EjecutorProcesoHerramientasPdf"/>, que además lo mata si pasa de su tiempo. Es el único
/// sitio desde el que se llama a esos dos motores. Tras combinar, la miniatura de la subida múltiple y la detección
/// de campos de esa pantalla y del alta individual aún pueden abrir y descomprimir el PDF en el proceso web.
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
