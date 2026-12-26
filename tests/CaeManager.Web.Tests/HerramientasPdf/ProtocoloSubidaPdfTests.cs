using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using CaeManager.Application.Common;
using CaeManager.Infrastructure.HerramientasPdf;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PdfSharp.Pdf.IO;
using static CaeManager.Infrastructure.HerramientasPdf.ProtocoloProcesoHerramientasPdf;

namespace CaeManager.Web.Tests.HerramientasPdf;

public class ProtocoloSubidaPdfTests
{
    private static readonly byte[] InicioRespuesta = [Incorporado, .. "%PDF-"u8];

    [Fact]
    public async Task Solo_se_acepta_el_PDF_con_longitud_final_exacta_y_salida_correcta()
    {
        using var salida = new MemoryStream();
        EjecutarSubida(salida).Should().Be(ProcesoHerramientasPdf.CodigoRespuestaEscrita);
        var respuesta = salida.ToArray();
        respuesta[0].Should().Be(Incorporado);
        var pdf = respuesta[1..^sizeof(int)];
        pdf.AsSpan().StartsWith("%PDF-"u8).Should().BeTrue();
        BinaryPrimitives.ReadInt32LittleEndian(respuesta.AsSpan(^sizeof(int))).Should().Be(pdf.Length);

        var devuelto = await LeerAsync(respuesta);
        devuelto.Should().Equal(pdf);

        // Las posiciones se cuentan desde el primer byte del PDF, sin la confirmación de incorporación.
        var marca = devuelto.AsSpan().LastIndexOf("startxref"u8);
        marca.Should().BePositive();
        var tabla = devuelto.AsSpan(0, marca).LastIndexOf("xref"u8);
        tabla.Should().BePositive();
        var inicio = marca + "startxref"u8.Length;
        var fin = devuelto.AsSpan().LastIndexOf("%%EOF"u8);
        fin.Should().BeGreaterThan(inicio);
        var posicion = int.Parse(devuelto.AsSpan(inicio, fin - inicio), NumberStyles.Integer, CultureInfo.InvariantCulture);
        posicion.Should().Be(tabla);

        using var flujo = new MemoryStream(devuelto);
        using var documento = PdfReader.Open(flujo, PdfDocumentOpenMode.Import);
        documento.PageCount.Should().Be(1);

        Func<Task> truncada = () => LeerAsync(respuesta[..^1]);
        await truncada.Should().ThrowAsync<InvalidDataException>();
        Func<Task> fallo = () => LeerAsync(respuesta, ProcesoHerramientasPdf.CodigoFalloGuardado);
        await fallo.Should().ThrowAsync<InvalidDataException>("incluso si los últimos bytes parecen una longitud válida");

        BinaryPrimitives.WriteInt32LittleEndian(respuesta.AsSpan(^sizeof(int)), pdf.Length - 1);
        Func<Task> longitudIncorrecta = () => LeerAsync(respuesta);
        await longitudIncorrecta.Should().ThrowAsync<InvalidDataException>();
    }

    [Fact]
    public void La_escritura_que_supera_la_cota_no_envia_ni_un_byte_del_bloque()
    {
        using var salida = new MemoryStream();
        salida.WriteByte(Incorporado);
        using var flujo = new FlujoSalidaPdfSubida(salida, 6);
        flujo.Write("%PDF"u8);
        flujo.WriteByte((byte)'-');
        Action exceder = () => flujo.Write("1.7"u8.ToArray(), 0, 3);
        exceder.Should().Throw<InvalidDataException>();
        flujo.CotaSuperada.Should().BeTrue();
        Action otro = () => flujo.WriteByte((byte)'1');
        otro.Should().Throw<InvalidDataException>("el PDF ya quedó incompleto aunque quede un byte libre");
        flujo.Position.Should().Be(5);
        flujo.Length.Should().Be(5);
        salida.ToArray().Should().Equal(InicioRespuesta);
    }

    [Fact]
    public void Si_se_agota_la_cota_durante_Save_el_hijo_invalida_la_salida_parcial()
    {
        using var salida = new MemoryStream();
        using var acotada = new FlujoSalidaPdfSubida(salida, 64);
        EjecutarSubida(acotada).Should().Be(ProcesoHerramientasPdf.CodigoFalloGuardado);
        acotada.CotaSuperada.Should().BeTrue();
        salida.ToArray().AsSpan().StartsWith(InicioRespuesta).Should().BeTrue();
        salida.Length.Should().BeLessThanOrEqualTo(64);
    }

    [Theory]
    [InlineData(false, ProcesoHerramientasPdf.CodigoFalloGuardado)]
    [InlineData(true, ProcesoHerramientasPdf.CodigoSinMemoria)]
    public void Un_fallo_durante_Save_no_anade_NoConvertible_ni_devuelve_exito(bool sinMemoria, int codigo)
    {
        using var salida = new SalidaInterrumpida(sinMemoria);
        EjecutarSubida(salida).Should().Be(codigo);
        salida.ToArray().Should().Equal(InicioRespuesta);
    }

    private sealed class SalidaInterrumpida(bool sinMemoria) : MemoryStream
    {
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            // Fallar dentro de Save justo después de la confirmación y de «%PDF-».
            base.Write(buffer[..Math.Min(buffer.Length, InicioRespuesta.Length - (int)Length)]);
            if (Length == InicioRespuesta.Length)
            {
                if (sinMemoria)
                    throw new OutOfMemoryException();
                throw new PdfSharp.PdfSharpException();
            }
        }
    }

    private static int EjecutarSubida(Stream salida)
    {
        var pdf = UnionSobrePdfRealTests.Pdf("Documento");
        using var entrada = new MemoryStream();
        using var escritor = new BinaryWriter(entrada);
        escritor.Write(OperacionSubidaConPaginas);
        escritor.Write(1);
        escritor.Write(pdf.Length);
        escritor.Write(pdf);
        entrada.Position = 0;
        return ProcesoHerramientasPdf.Ejecutar(entrada, salida);
    }

    [Theory]
    [InlineData(Incorporado, FirmaEnArchivoSubido.SinFirma)]
    [InlineData(IncorporadoConFirma, FirmaEnArchivoSubido.ConFirma)]
    [InlineData(IncorporadoSinSaberFirma, FirmaEnArchivoSubido.NoSeSabe)]
    [InlineData(IncorporadoConFirmaQueSeConserva, FirmaEnArchivoSubido.ConFirmaQueSeConserva)]
    public async Task Los_cuatro_estados_de_incorporacion_entregan_el_PDF_y_dicen_si_llevaba_firma(byte estado, FirmaEnArchivoSubido firma)
    {
        using var salida = new MemoryStream();
        EjecutarSubida(salida);
        var respuesta = salida.ToArray();
        respuesta[0] = estado;

        var resultado = await CombinarAsync(respuesta, ProcesoHerramientasPdf.CodigoRespuestaEscrita);

        resultado.Firmas.Should().Equal(firma);
        resultado.Contenido.Should().Equal(respuesta[1..^sizeof(int)]);
    }

    [Fact]
    public async Task En_una_union_no_se_acepta_que_un_archivo_se_conserve_tal_como_llego()
    {
        using var salida = new MemoryStream();
        EjecutarSubida(salida);
        byte[] respuesta = [IncorporadoConFirmaQueSeConserva, .. salida.ToArray()];

        await FluentActions.Awaiting(() => CombinarAsync(respuesta, ProcesoHerramientasPdf.CodigoRespuestaEscrita, cantidad: 2))
            .Should().ThrowAsync<InvalidDataException>();
        respuesta[0] = IncorporadoConFirma;
        (await CombinarAsync(respuesta, ProcesoHerramientasPdf.CodigoRespuestaEscrita, cantidad: 2)).Firmas.Should().HaveCount(2, "control");
    }

    private static async Task<byte[]> LeerAsync(byte[] respuesta, int codigo = ProcesoHerramientasPdf.CodigoRespuestaEscrita) =>
        (await CombinarAsync(respuesta, codigo)).Contenido;

    private static Task<PdfCombinado> CombinarAsync(byte[] respuesta, int codigo, int cantidad = 1)
    {
        var combinador = new CombinadorPdfSubida(new OpcionesProcesoHerramientasPdf(), new LimitadorProcesosAislados(1),
            new Lanzador(respuesta, codigo, cantidad), NullLogger<CombinadorPdfSubida>.Instance);
        return combinador.CombinarAsync(cantidad, 1, (_, _) => throw new InvalidOperationException(), true, null, CancellationToken.None);
    }

    private sealed class Lanzador(byte[] respuesta, int codigo, int cantidad) : ILanzadorProcesoAislado
    {
        public Task<SalidaProcesoAislado> EjecutarAsync(ProcessStartInfo inicio, Func<Stream, CancellationToken, Task> escribirEntrada,
            TimeSpan tiempoMaximo, int maximoBytesSalida, CancellationToken cancellationToken, SeguimientoProcesoAislado? seguimiento = null)
        {
            seguimiento?.ConfirmarTerminado();
            maximoBytesSalida.Should().Be(cantidad + MaximoBytesPdfSubida + sizeof(int));
            return Task.FromResult(new SalidaProcesoAislado(DesenlaceProcesoAislado.Terminado, codigo, respuesta, 1));
        }
    }
}
