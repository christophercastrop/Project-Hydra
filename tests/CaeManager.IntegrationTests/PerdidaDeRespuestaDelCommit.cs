using System.Data;
using System.Data.Common;
using System.Net;
using System.Net.Sockets;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;

namespace CaeManager.IntegrationTests;

/// <summary>Falla una vez después del COMMIT real, con opción de intercalar otra escritura antes del reintento.</summary>
internal sealed class PerdidaDeRespuestaDelCommit(
    Func<Task>? despuesDeConfirmar = null, bool fallarPrimerIntento = false, bool romperConexion = false,
    Func<DbContext?, bool>? cuando = null)
    : DbTransactionInterceptor
{
    public bool Provocada { get; private set; }
    /// <summary>La operación intercalada terminó sin excepción.</summary>
    public bool IntercaladaTerminada { get; private set; }
    public bool ConexionRota { get; private set; }
    public int IntentosDeConfirmacion { get; private set; }

    /// <summary>No pierde la respuesta del COMMIT: deja solo el fallo previo al primero.</summary>
    public void Desarmar() => Provocada = true;

    public override ValueTask<InterceptionResult> TransactionCommittingAsync(
        DbTransaction transaction, TransactionEventData eventData, InterceptionResult result,
        CancellationToken cancellationToken = default)
    {
        IntentosDeConfirmacion++;
        if (fallarPrimerIntento && IntentosDeConfirmacion == 1)
            throw new TimeoutException("Fallo transitorio antes de enviar el primer COMMIT.");
        return ValueTask.FromResult(result);
    }

    public override async Task TransactionCommittedAsync(
        DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        // Con «cuando», deja pasar las confirmaciones anteriores del mismo contexto (lecturas en instantánea).
        if (Provocada || cuando is not null && !cuando(eventData.Context)) return;
        Provocada = true;
        if (despuesDeConfirmar is not null)
        {
            // La segunda llamada debe abrir su propio ámbito de aprovisionamiento y su propia
            // estrategia de EF, sin heredar los AsyncLocal del comando que acaba de confirmar.
            Task intercalada;
            using (ExecutionContext.SuppressFlow())
                intercalada = Task.Run(despuesDeConfirmar);
            await intercalada;
            IntercaladaTerminada = true;
        }
        if (romperConexion)
        {
            // Solo termina la sesión de esta prueba. Npgsql recibe el error de transporte en la conexión del COMMIT.
            var conexion = (NpgsqlConnection)eventData.Context!.Database.GetDbConnection();
            await using var terminar = new NpgsqlCommand("SELECT pg_terminate_backend(pg_backend_pid())", conexion);
            try
            {
                await terminar.ExecuteNonQueryAsync(cancellationToken);
            }
            catch (NpgsqlException)
            {
                ConexionRota = conexion.FullState == ConnectionState.Broken;
                throw;
            }
        }
        throw new TimeoutException("Respuesta del COMMIT perdida después de confirmar.");
    }
}

/// <summary>Deja pasar el COMMIT y corta la primera respuesta del servidor antes de entregarla a Npgsql.</summary>
internal sealed class CorteDeRespuestaDelCommit : DbTransactionInterceptor, IAsyncDisposable
{
    private readonly TcpListener _escucha = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _fin = new();
    private readonly Task _reenvio;
    private volatile bool _cortarRespuesta;
    private volatile CancellationTokenSource? _sesion;

    public string Cadena { get; }
    public bool RespuestaDescartada { get; private set; }
    public bool FalloDeTransporte { get; private set; }
    public bool CommitObservado { get; private set; }
    public int IntentosDeConfirmacion { get; private set; }

    public CorteDeRespuestaDelCommit(string cadenaRuntime)
    {
        var destino = new NpgsqlConnectionStringBuilder(cadenaRuntime);
        _escucha.Start();
        _reenvio = ReenviarAsync(destino.Host!, destino.Port, _fin.Token);
        destino.Host = IPAddress.Loopback.ToString();
        destino.Port = ((IPEndPoint)_escucha.LocalEndpoint).Port;
        destino.Pooling = false;
        Cadena = destino.ConnectionString;
    }

    /// <summary>
    /// Corta la conexión abierta sin esperar a que el servidor responda. Si está confirmando, no se entera y sigue con ello:
    /// PostgreSQL solo mira si el cliente sigue ahí al leer de él o escribirle.
    /// </summary>
    public void CortarSinEsperarRespuesta()
    {
        _cortarRespuesta = false;
        _sesion!.Cancel();
    }

    public override ValueTask<InterceptionResult> TransactionCommittingAsync(
        DbTransaction transaction, TransactionEventData eventData, InterceptionResult result,
        CancellationToken cancellationToken = default)
    {
        // EF todavía no ha enviado el COMMIT. La verificación posterior necesita el canal de vuelta intacto.
        _cortarRespuesta = ++IntentosDeConfirmacion == 1;
        return ValueTask.FromResult(result);
    }

    public override Task TransactionFailedAsync(
        DbTransaction transaction, TransactionErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        FalloDeTransporte = eventData.Exception is NpgsqlException
            && eventData.Context!.Database.GetDbConnection() is NpgsqlConnection { FullState: ConnectionState.Broken };
        return Task.CompletedTask;
    }

    public override Task TransactionCommittedAsync(
        DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        CommitObservado = true;
        return Task.CompletedTask;
    }

    private async Task ReenviarAsync(string host, int puerto, CancellationToken ct)
    {
        // Un solo DbContext abre sus conexiones en serie, incluida la que consulta el XID tras el corte.
        while (!ct.IsCancellationRequested)
        {
            using var origen = await _escucha.AcceptTcpClientAsync(ct);
            using var servidor = new TcpClient { NoDelay = true };
            await servidor.ConnectAsync(host, puerto, ct);
            using var sesion = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _sesion = sesion;
            var ida = origen.GetStream().CopyToAsync(servidor.GetStream(), sesion.Token);
            var vuelta = DevolverAsync(servidor.GetStream(), origen.GetStream(), sesion.Token);
            await Task.WhenAny(ida, vuelta);
            await sesion.CancelAsync();
            try
            {
                await Task.WhenAll(ida, vuelta);
            }
            catch (OperationCanceledException) when (sesion.IsCancellationRequested) { }
        }
    }

    private async Task DevolverAsync(NetworkStream servidor, NetworkStream origen, CancellationToken ct)
    {
        var bloque = new byte[8192];
        int leidos;
        while ((leidos = await servidor.ReadAsync(bloque, ct)) > 0)
        {
            if (_cortarRespuesta)
            {
                _cortarRespuesta = false;
                RespuestaDescartada = true;
                return;
            }
            await origen.WriteAsync(bloque.AsMemory(0, leidos), ct);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _fin.CancelAsync();
        try { await _reenvio; }
        catch (OperationCanceledException) when (_fin.IsCancellationRequested) { }
        finally
        {
            _escucha.Stop();
            _fin.Dispose();
        }
    }
}
