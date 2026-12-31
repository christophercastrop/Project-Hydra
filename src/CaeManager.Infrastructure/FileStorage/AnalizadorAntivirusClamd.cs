using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using CaeManager.Application.Common.Archivos;
using Microsoft.Extensions.Configuration;

namespace CaeManager.Infrastructure.FileStorage;

/// <summary>Una conexión local por análisis. INSTREAM transmite solo el contenido, sin nombres ni rutas.</summary>
internal sealed class AnalizadorAntivirusClamd : IAnalizadorAntivirusLocal
{
    private static readonly byte[] Orden = "zINSTREAM\0"u8.ToArray();
    private readonly EndPoint _destino;
    private readonly TimeSpan _plazo;

    internal AnalizadorAntivirusClamd(IConfiguration configuracion)
    {
        _plazo = configuracion.GetValue("Plazo", TimeSpan.FromSeconds(30));
        if (_plazo <= TimeSpan.Zero || _plazo > TimeSpan.FromMinutes(5))
            throw new InvalidOperationException("AlmacenamientoArchivos:Clamd:Plazo debe ser positivo y de cinco minutos como máximo.");

        // El protocolo lleva el original en claro. No se admiten nombres de red ni direcciones remotas.
        if (configuracion["SocketUnix"] is { } ruta)
        {
            if (!ruta.StartsWith('/') || ruta.Contains('\0'))
                throw new InvalidOperationException("AlmacenamientoArchivos:Clamd:SocketUnix requiere una ruta absoluta.");
            _destino = new UnixDomainSocketEndPoint(ruta);
        }
        else
        {
            var puerto = configuracion.GetValue("Puerto", 3310);
            if (puerto is < 1 or > IPEndPoint.MaxPort)
                throw new InvalidOperationException("AlmacenamientoArchivos:Clamd:Puerto está fuera de rango.");
            _destino = new IPEndPoint(IPAddress.Loopback, puerto);
        }
    }

    public async Task<ResultadoAntivirus> AnalizarAsync(Stream contenido, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var limite = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limite.CancelAfter(_plazo);
        var token = limite.Token;
        try
        {
            using var socket = new Socket(_destino.AddressFamily, SocketType.Stream, ProtocolType.Unspecified);
            await socket.ConnectAsync(_destino, token);
            using var sesion = new NetworkStream(socket);
            await sesion.WriteAsync(Orden, token);
            await EnviarAsync(contenido, sesion, token);
            var resultado = await LeerVeredictoAsync(sesion, token);
            token.ThrowIfCancellationRequested();
            return resultado;
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ResultadoAntivirus.Indisponible;
        }
    }

    private static async Task EnviarAsync(Stream contenido, Stream sesion, CancellationToken token)
    {
        // Cada bloque lleva su longitud en orden de red. El de longitud cero marca el fin del original.
        var bloque = new byte[sizeof(int) + 16 * 1024];
        try
        {
            int leidos;
            do
            {
                token.ThrowIfCancellationRequested();
                leidos = await contenido.ReadAsync(bloque.AsMemory(sizeof(int)), token);
                BinaryPrimitives.WriteInt32BigEndian(bloque, leidos);
                await sesion.WriteAsync(bloque.AsMemory(0, sizeof(int) + leidos), token);
            } while (leidos != 0);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bloque);
        }
    }

    private static async Task<ResultadoAntivirus> LeerVeredictoAsync(Stream sesion, CancellationToken token)
    {
        var respuesta = new byte[1024];
        var total = 0;
        while (total < respuesta.Length)
        {
            var leidos = await sesion.ReadAsync(respuesta.AsMemory(total), token);
            if (leidos == 0) break;
            var fin = respuesta.AsSpan(total, leidos).IndexOf((byte)0);
            total += leidos;
            if (fin < 0) continue;
            if (fin != leidos - 1) break;

            var mensaje = respuesta.AsSpan(0, total - 1);
            if (mensaje.SequenceEqual("stream: OK"u8)) return ResultadoAntivirus.Limpio;
            if (mensaje.StartsWith("stream: "u8) && mensaje.EndsWith(" FOUND"u8)
                && mensaje.Length > "stream: "u8.Length + " FOUND"u8.Length)
                return ResultadoAntivirus.Deteccion;
            break;
        }

        return ResultadoAntivirus.Indisponible;
    }
}
