using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using CaeManager.Application.Common;
using CaeManager.Application.Common.Archivos;
using CaeManager.Infrastructure.DependencyInjection;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.IntegrationTests.Arranque;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace CaeManager.IntegrationTests.Tenants;

public sealed class AntivirusClamdTests : IDisposable
{
    private readonly string _ruta = Directory.CreateTempSubdirectory("clamd-").FullName;

    public void Dispose() => Directory.Delete(_ruta, recursive: true);

    // Solo se usa el contrato que ya existía antes del adaptador, incluido el registro de producción.
    private ServiceProvider Componer(Socket? escucha = null, string plazo = "00:00:10")
    {
        var valores = new Dictionary<string, string?> { ["AlmacenamientoArchivos:Ruta"] = _ruta };
        if (escucha is not null)
        {
            valores["AlmacenamientoArchivos:ExigirAntivirus"] = "true";
            valores["AlmacenamientoArchivos:Clamd:Plazo"] = plazo;
            if (escucha.LocalEndPoint is IPEndPoint tcp)
                valores["AlmacenamientoArchivos:Clamd:Puerto"] = tcp.Port.ToString();
            else
                valores["AlmacenamientoArchivos:Clamd:SocketUnix"] = escucha.LocalEndPoint!.ToString();
        }

        var entorno = new EntornoDePrueba("Testing");
        var servicios = new ServiceCollection();
        servicios.AddInfrastructure(new ConfigurationBuilder().AddInMemoryCollection(valores).Build(), entorno);
        servicios.AddLogging();
        servicios.AddSingleton<IHostEnvironment>(entorno);
        servicios.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        servicios.AddScoped<ITenantActual>(_ => new TenantActualAmbiental { TenantId = Guid.NewGuid() });
        return servicios.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    [Fact]
    public async Task Por_defecto_no_registra_motor_y_permite_guardar()
    {
        using var servicios = Componer();
        using var ambito = servicios.CreateScope();
        Assert.Null(ambito.ServiceProvider.GetService<IAnalizadorAntivirusLocal>());
        var disco = ambito.ServiceProvider.GetRequiredService<IFileStorageService>();
        using var contenido = new MemoryStream([1]);
        await disco.GuardarAsync(contenido, "prueba.pdf");
    }

    [Fact]
    public async Task El_disco_envia_el_claro_completo_al_guardar_y_deniega_la_apertura_si_hay_deteccion()
    {
        using var escucha = Escuchar();
        using var servicios = Componer(escucha);
        using var ambito = servicios.CreateScope();
        Assert.NotNull(ambito.ServiceProvider.GetService<IAnalizadorAntivirusLocal>());
        var disco = ambito.ServiceProvider.GetRequiredService<IFileStorageService>();
        using var limite = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var muestra = new byte[100_003];
        new Random(42).NextBytes(muestra);
        using var contenido = new MemoryStream(muestra);
        var guardar = disco.GuardarAsync(contenido, "prueba.pdf", limite.Token);
        using (var sesion = await RecibirAsync(escucha, muestra, limite.Token))
        {
            await sesion.WriteAsync("stream: O"u8.ToArray(), limite.Token);
            await sesion.WriteAsync("K\0"u8.ToArray(), limite.Token);
        }

        var clave = await guardar;
        var abrir = disco.AbrirAsync(clave, limite.Token);
        using (var sesion = await RecibirAsync(escucha, muestra, limite.Token))
            await sesion.WriteAsync("stream: Firma.Prueba FOUND\0"u8.ToArray(), limite.Token);

        var error = await Assert.ThrowsAsync<AnalisisAntivirusException>(() => abrir);
        Assert.Equal(ResultadoAntivirus.Deteccion, error.Resultado);
        Assert.DoesNotContain("Firma.Prueba", error.ToString());
    }

    [Fact]
    public async Task El_silencio_del_motor_agota_el_plazo_y_no_publica_archivos()
    {
        using var escucha = Escuchar();
        using var servicios = Componer(escucha, "00:00:01");
        using var ambito = servicios.CreateScope();
        Assert.NotNull(ambito.ServiceProvider.GetService<IAnalizadorAntivirusLocal>());
        var disco = ambito.ServiceProvider.GetRequiredService<IFileStorageService>();
        using var limite = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var contenido = new MemoryStream([1, 2]);
        var guardar = disco.GuardarAsync(contenido, "prueba.pdf", limite.Token);
        using var sesion = await RecibirAsync(escucha, [1, 2], limite.Token);
        var error = await Assert.ThrowsAsync<AnalisisAntivirusException>(() => guardar.WaitAsync(limite.Token));
        Assert.Equal(ResultadoAntivirus.Indisponible, error.Resultado);
        Assert.Empty(Directory.GetFiles(_ruta, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Si_nadie_escucha_en_el_puerto_el_motor_no_lee_el_original_y_falla_cerrado()
    {
        using var puerto = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        puerto.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        using var servicios = Componer(puerto, "00:00:02");
        var motor = servicios.GetRequiredService<IAnalizadorAntivirusLocal>();
        using var limite = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var contenido = new MemoryStream([1]);
        Assert.Equal(ResultadoAntivirus.Indisponible, await motor.AnalizarAsync(contenido, limite.Token));
        Assert.Equal(0L, contenido.Position);
    }

    [Theory]
    [InlineData("")]
    [InlineData("stream: OK")]
    [InlineData("stream: NOT OK\0")]
    [InlineData("stream: OK extra\0")]
    [InlineData("stream:  FOUND\0")]
    [InlineData("INSTREAM size limit exceeded. ERROR\0")]
    public async Task Una_respuesta_incompleta_o_no_reconocida_es_indisponibilidad(string respuesta)
    {
        using var escucha = Escuchar();
        using var servicios = Componer(escucha);
        var motor = servicios.GetRequiredService<IAnalizadorAntivirusLocal>();
        using var limite = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var contenido = new MemoryStream([3]);
        var analisis = motor.AnalizarAsync(contenido, limite.Token);
        using (var sesion = await RecibirAsync(escucha, [3], limite.Token))
            await sesion.WriteAsync(Encoding.ASCII.GetBytes(respuesta), limite.Token);

        Assert.Equal(ResultadoAntivirus.Indisponible, await analisis);
        Assert.True(contenido.CanRead);
    }

    [Fact]
    public async Task Cancelar_mientras_se_espera_el_veredicto_propaga_la_cancelacion_y_conserva_el_flujo()
    {
        using var escucha = Escuchar();
        using var servicios = Componer(escucha);
        var motor = servicios.GetRequiredService<IAnalizadorAntivirusLocal>();
        using var limite = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var cancelacion = new CancellationTokenSource();
        using var contenido = new MemoryStream([4]);
        var analisis = motor.AnalizarAsync(contenido, cancelacion.Token);
        using var sesion = await RecibirAsync(escucha, [4], limite.Token);
        cancelacion.Cancel();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => analisis.WaitAsync(limite.Token));
        Assert.Equal(cancelacion.Token, error.CancellationToken);
        Assert.True(contenido.CanRead);
    }

    [Fact]
    public async Task El_socket_Unix_configurado_recibe_el_mismo_protocolo_en_Linux()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var escucha = Escuchar(new UnixDomainSocketEndPoint(Path.Combine(_ruta, "clamd.sock")));
        using var servicios = Componer(escucha);
        var motor = servicios.GetRequiredService<IAnalizadorAntivirusLocal>();
        using var limite = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var contenido = new MemoryStream([5]);
        var analisis = motor.AnalizarAsync(contenido, limite.Token);
        using (var sesion = await RecibirAsync(escucha, [5], limite.Token))
            await sesion.WriteAsync("stream: OK\0"u8.ToArray(), limite.Token);

        Assert.Equal(ResultadoAntivirus.Limpio, await analisis);
        Assert.Equal(contenido.Length, contenido.Position);
    }

    private static Socket Escuchar(EndPoint? destino = null)
    {
        destino ??= new IPEndPoint(IPAddress.Loopback, 0);
        var socket = new Socket(destino.AddressFamily, SocketType.Stream, ProtocolType.Unspecified);
        socket.Bind(destino);
        socket.Listen(1);
        return socket;
    }

    private static async Task<NetworkStream> RecibirAsync(Socket escucha, byte[] esperado, CancellationToken token)
    {
        var sesion = new NetworkStream(await escucha.AcceptAsync(token), ownsSocket: true);
        try
        {
            var orden = new byte[10];
            await sesion.ReadExactlyAsync(orden, token);
            Assert.Equal("zINSTREAM\0"u8.ToArray(), orden);
            var cabecera = new byte[4];
            var recibido = new byte[esperado.Length];
            var total = 0;
            while (true)
            {
                await sesion.ReadExactlyAsync(cabecera, token);
                var longitud = BinaryPrimitives.ReadInt32BigEndian(cabecera);
                if (longitud == 0) break;
                Assert.InRange(longitud, 1, esperado.Length - total);
                await sesion.ReadExactlyAsync(recibido.AsMemory(total, longitud), token);
                total += longitud;
            }

            Assert.Equal(esperado.Length, total);
            Assert.Equal(esperado, recibido);
            return sesion;
        }
        catch
        {
            sesion.Dispose();
            throw;
        }
    }
}
