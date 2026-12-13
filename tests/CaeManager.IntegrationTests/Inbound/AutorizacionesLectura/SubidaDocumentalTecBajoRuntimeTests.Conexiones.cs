using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AutorizacionesLectura.Commands.SubirDocumentoRequerimientoTec;
using CaeManager.Application.Inbound.ConsentimientoLectura;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.DecidirAsignacionTrabajador;
using CaeManager.Domain.Common;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Web.Features.Inbound.TenantTec.Servicios;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

public partial class SubidaDocumentalTecBajoRuntimeTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Con_dos_conexiones_la_subida_que_gana_no_se_atasca_con_la_retirada_o_el_rechazo(bool retirada)
    {
        var fila = await PrepararAsync(Tce, Tec, "Norte", "Ana");
        await using var tec = Runtime(Tec);
        var asignacionId = (await tec.AsignacionesTrabajadorContratoAcceso.AsNoTracking().SingleAsync()).Id;
        var conjunto = DosConexiones();
        using var plazo = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        // Si X-2 aún no tiene conexión al terminar el FOR SHARE, el cambio ocupa la última plaza
        // y espera a la subida, que a su vez no puede leer X-2.
        async Task CambiarAsync()
        {
            await using var otra = Runtime(retirada ? Tec : Tce);
            otra.Database.SetConnectionString(conjunto.ConnectionString);
            await using var transaccion = await otra.Database.BeginTransactionAsync(plazo.Token);
            await CambiarAsignacionAsync(otra, retirada, fila.ContratoAccesoId, asignacionId, plazo.Token);
            await transaccion.CommitAsync(plazo.Token);
        }

        var cruce = new CambioTrasBloquear(CambiarAsync,
            pid => EsperarBloqueoDeAsignacionAsync(conjunto, pid, retirada, plazo.Token));
        await using var proveedor = Aplicacion(Tec, servicios => servicios.ConfigureDbContext<CaeManagerDbContext>(
            opciones => opciones.UseNpgsql(conjunto.ConnectionString).AddInterceptors(cruce)));
        using var tenant = AmbitoTenantExplicito.Establecer(Tec.Id);
        await using var ambito = proveedor.CreateAsyncScope();
        var respuesta = await SubirAsync(ambito.ServiceProvider, fila.Id, plazo.Token);
        cruce.Cambio.Should().NotBeNull();
        await cruce.Cambio!;
        cruce.EsperaObservada.Should().BeTrue();
        respuesta.Resultado.Should().Be(ResultadoSubidaTec.Subido, respuesta.Mensaje);
        (await tec.Documentos.SingleAsync()).TrabajadorId.Should().Be(fila.SujetoId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task La_lectura_esta_reservada_sin_instantanea_mientras_la_subida_espera_la_retirada_o_el_rechazo(bool retirada)
    {
        var fila = await PrepararAsync(Tce, Tec, "Norte", "Ana");
        await using var tec = Runtime(Tec);
        var asignacionId = (await tec.AsignacionesTrabajadorContratoAcceso.AsNoTracking().SingleAsync()).Id;
        var conjunto = DosConexiones();
        var observador = new AperturasDeSubida();
        await using var proveedor = Aplicacion(Tec, servicios => servicios.ConfigureDbContext<CaeManagerDbContext>(
            opciones => opciones.UseNpgsql(conjunto.ConnectionString).AddInterceptors(observador)));
        using var tenant = AmbitoTenantExplicito.Establecer(Tec.Id);
        await using var ambito = proveedor.CreateAsyncScope();
        var escritura = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>().Database.GetDbConnection();
        using var plazo = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        // El cambio retiene el bloqueo desde otra sesión de runtime para que la subida pueda
        // reservar las dos plazas y llegar a la espera de PostgreSQL antes del COMMIT.
        await using var otra = Runtime(retirada ? Tec : Tce);
        await using var transaccion = await otra.Database.BeginTransactionAsync(plazo.Token);
        await CambiarAsignacionAsync(otra, retirada, fila.ContratoAccesoId, asignacionId, plazo.Token);
        var subida = SubirAsync(ambito.ServiceProvider, fila.Id, plazo.Token);
        var pid = ((NpgsqlConnection)otra.Database.GetDbConnection()).ProcessID;
        var sinTransaccion = await EsperarBloqueoDeAsignacionAsync(conjunto, pid, retirada, plazo.Token);
        // PostgreSQL también muestra como idle una conexión devuelta al pool.
        observador.LecturaAbierta(escritura);
        sinTransaccion.Should().Be(1, "la lectura debe seguir sin transacción durante la espera de la escritura");
        await transaccion.CommitAsync(plazo.Token);

        var respuesta = await subida;
        respuesta.Resultado.Should().Be(ResultadoSubidaTec.Error);
        respuesta.Mensaje.Should().Be(SubirDocumentoRequerimientoTecErrores.SujetoNoAsignado.Mensaje);
        (await tec.Documentos.AnyAsync()).Should().BeFalse();
        _almacen.Archivos.Should().BeEmpty();
    }

    [Fact]
    public async Task La_subida_libera_la_lectura_antes_del_reintento_de_EF_y_al_cancelarlo()
    {
        var fila = await PrepararAsync(Tce, Tec, "Norte", "Ana");
        var conjunto = DosConexiones();
        var observador = new AperturasDeSubida();
        await using var proveedor = Aplicacion(Tec, servicios => servicios.ConfigureDbContext<CaeManagerDbContext>(
            opciones => opciones.UseNpgsql(conjunto.ConnectionString).AddInterceptors(observador)));
        using var tenant = AmbitoTenantExplicito.Establecer(Tec.Id);
        await using var ambito = proveedor.CreateAsyncScope();
        var bloqueo = ambito.ServiceProvider.GetRequiredService<IBloqueoAsignacionTrabajadorContrato>();
        var escritura = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>().Database.GetDbConnection();
        using var plazo = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var lecturas = new List<DbConnection>();

        Task<Result> InterrumpirAsync(CancellationToken ct)
        {
            lecturas.Add(observador.LecturaAbierta(escritura));
            if (lecturas.Count == 1)
                throw new TimeoutException("Fallo transitorio antes de leer X-2.");

            lecturas[0].State.Should().Be(ConnectionState.Closed);
            plazo.Cancel();
            return Task.FromCanceled<Result>(ct);
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            bloqueo.EjecutarConAsignacionBloqueadaAsync(fila.ContratoAccesoId, fila.SujetoId, InterrumpirAsync, plazo.Token));
        lecturas.Should().HaveCount(2).And.OnlyContain(c => c.State == ConnectionState.Closed);
    }

    private sealed class AperturasDeSubida : DbConnectionInterceptor
    {
        private readonly ConcurrentQueue<DbConnection> _conexiones = new();

        public DbConnection LecturaAbierta(DbConnection escritura) =>
            _conexiones.Where(c => c != escritura && c.State == ConnectionState.Open)
                .Should().ContainSingle("la subida debe mantener abierta la conexión de lectura").Which;

        public override Task ConnectionOpenedAsync(
            DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            _conexiones.Enqueue(connection);
            return Task.CompletedTask;
        }
    }

    private NpgsqlConnectionStringBuilder DosConexiones() =>
        new(BaseDatosPostgresDePruebas.CadenaComoRuntime(Cadena))
        {
            ApplicationName = $"subida-tec-{Guid.NewGuid():N}",
            MaxPoolSize = 2,
            Timeout = 30
        };

    private async Task CambiarAsignacionAsync(
        CaeManagerDbContext otra, bool retirada, Guid contratoId, Guid asignacionId, CancellationToken ct)
    {
        if (retirada)
        {
            var asignacion = await otra.AsignacionesTrabajadorContratoAcceso.SingleAsync(a => a.Id == asignacionId, ct);
            await new DecisionesTenantTecRepository(otra).BloquearAsignacionParaRetirarAsync(contratoId, asignacion.TrabajadorId, ct);
            asignacion.Retirar(Tec.Usuario, DateTime.UtcNow);
            await otra.SaveChangesAsync(ct);
        }
        else
            (await new DecisorAsignacionTrabajadorTceEnBase(otra)
                .DecidirAsync(contratoId, asignacionId, confirmar: false, superarCupo: false, ct))
                .Should().Be(RespuestaDecisionAsignacion.RechazadaTrasConfirmar);
    }

    private async Task<int> EsperarBloqueoDeAsignacionAsync(
        NpgsqlConnectionStringBuilder conjunto, int bloqueador, bool retirada, CancellationToken ct)
    {
        await using var observador = new NpgsqlConnection(Cadena);
        await observador.OpenAsync(ct);
        await using var espera = new NpgsqlCommand("""
            SELECT count(*) FILTER (WHERE state = 'idle' AND xact_start IS NULL)::int
              FROM pg_stat_activity
             WHERE datname = current_database() AND application_name = @nombre AND usename = 'cae_app_runtime'
            HAVING bool_or(wait_event_type = 'Lock' AND (wait_event = 'advisory') = @retirada
                           AND @bloqueador = ANY(pg_blocking_pids(pid)))
            """, observador);
        espera.Parameters.AddWithValue("nombre", conjunto.ApplicationName!);
        espera.Parameters.AddWithValue("retirada", retirada);
        espera.Parameters.AddWithValue("bloqueador", bloqueador);
        while (true)
        {
            if (await espera.ExecuteScalarAsync(ct) is int sinTransaccion)
                return sinTransaccion;
            await Task.Delay(25, ct);
        }
    }

    private sealed class CambioTrasBloquear(Func<Task> cambiar, Func<int, Task> esperar)
        : DbCommandInterceptor, IDbTransactionInterceptor
    {
        private Guid? _transaccionDeSubida;
        public Task? Cambio { get; private set; }
        public bool EsperaObservada { get; private set; }

        public override ValueTask<int> NonQueryExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("AsignacionesTrabajadorContratoAcceso", StringComparison.Ordinal)
                && command.CommandText.Contains("FOR SHARE", StringComparison.Ordinal))
            {
                Cambio.Should().BeNull("la subida debe completar el primer intento");
                _transaccionDeSubida = eventData.Context!.Database.CurrentTransaction!.TransactionId;
                Cambio = cambiar();
            }
            return ValueTask.FromResult(result);
        }

        async ValueTask<InterceptionResult> IDbTransactionInterceptor.TransactionCommittingAsync(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken)
        {
            if (eventData.TransactionId == _transaccionDeSubida)
            {
                // La lectura ya devolvió su plaza, pero la escritura aún conserva ambos bloqueos.
                await esperar(((NpgsqlConnection)transaction.Connection!).ProcessID);
                EsperaObservada = true;
            }
            return result;
        }
    }
}
