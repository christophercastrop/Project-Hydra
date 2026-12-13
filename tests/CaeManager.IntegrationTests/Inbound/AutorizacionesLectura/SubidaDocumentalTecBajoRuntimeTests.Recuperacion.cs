using System.Data.Common;
using System.Text.Json;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Senales;
using CaeManager.Domain.BandejaSalida;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.Senales;
using CaeManager.Infrastructure.BandejaSalida;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Web.Features.Inbound.TenantTec.Servicios;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

public partial class SubidaDocumentalTecBajoRuntimeTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task El_despachador_recupera_la_senal_perdida_del_Documento_vigente(bool renovar)
    {
        var evento = await SubirConSenalAsync(perder: true, renovar: renovar);
        (await SenalesAsync()).Should().Be(0);
        await DespacharAsync();

        await using var tce = Runtime(Tce);
        var senal = await tce.SenalesInbound.SingleAsync();
        (senal.TenantOrigenId, senal.Tipo, senal.ObjetoId).Should().Be((Tec.Id, TipoSenalInbound.DocumentoSubido, evento.AgregadoId));
        await ComprobarEntregaAsync(evento.Id);
        await using var otro = Runtime(OtroTce);
        (await otro.SenalesInbound.AnyAsync()).Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task La_recuperacion_respeta_la_entrega_inmediata_incluso_si_ya_se_proceso(bool procesar)
    {
        var evento = await SubirConSenalAsync(perder: false);
        await using var tce = Runtime(Tce);
        var inicial = await tce.SenalesInbound.SingleAsync();
        if (procesar)
        {
            inicial.MarcarProcesada(DateTime.UtcNow.AddMinutes(1));
            await tce.SaveChangesAsync();
        }

        await DespacharAsync();
        await ComprobarEntregaAsync(evento.Id);
        (await tce.SenalesInbound.AsNoTracking().SingleAsync()).Id.Should().Be(inicial.Id);
    }

    [Fact]
    public async Task Una_revocacion_posterior_a_la_subida_resuelve_el_evento_sin_avisar()
    {
        var evento = await SubirConSenalAsync(perder: true);
        await using var tec = Runtime(Tec);
        tec.RevocacionesLecturaTenantTce.Add(RevocacionLecturaTenantTce.Revocar(Tce.Id, Tec.Usuario, DateTime.UtcNow));
        await tec.SaveChangesAsync();

        await DespacharAsync();
        await ComprobarEntregaAsync(evento.Id);
        (await SenalesAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Solo_Sistema_del_Tenant_TEC_puede_recuperar_su_evento_de_subida_pendiente()
    {
        var evento = await SubirConSenalAsync(perder: true);
        await using var usuario = Runtime(Tec);
        var otroTipo = EventoBandejaSalida.Registrar("Prueba.OtroTipo", 1, evento.AgregadoId, evento.Payload,
            evento.ClaveIdempotencia, DateTime.UtcNow);
        usuario.EventosBandejaSalida.Add(otroTipo);
        await usuario.SaveChangesAsync();
        await DenegarAsync(usuario, evento.Id);
        await using (var sinFirma = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(Cadena)))
        {
            await sinFirma.OpenAsync();
            await using var orden = new NpgsqlCommand("SELECT public.app_inbound_recuperar_senal(@id)", sinFirma);
            orden.Parameters.AddWithValue("id", evento.Id);
            Func<Task> llamada = () => orden.ExecuteNonQueryAsync();
            (await llamada.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("42501");
        }

        await using var sistema = Sistema(Tec);
        await using var ambito = sistema.CreateAsyncScope();
        var db = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        // Sin ámbito explícito el origen firmado es anónimo, aunque la prueba haya fijado el Tenant.
        await DenegarAsync(db, evento.Id);
        using (AmbitoTenantExplicito.Establecer(OtroTec.Id))
        {
            await using var ajeno = Sistema(OtroTec);
            await using var otroAmbito = ajeno.CreateAsyncScope();
            await DenegarAsync(otroAmbito.ServiceProvider.GetRequiredService<CaeManagerDbContext>(), evento.Id);
        }
        using (AmbitoTenantExplicito.Establecer(Tec.Id))
        {
            await DenegarAsync(db, Guid.NewGuid());
            await DenegarAsync(db, otroTipo.Id);
            var inventado = Guid.NewGuid();
            db.EventosBandejaSalida.Add(EventoBandejaSalida.Registrar(evento.Tipo, 1, inventado,
                JsonSerializer.Serialize(new { DocumentoId = inventado }), inventado.ToString("D"), DateTime.UtcNow));
            Func<Task> fabricar = () => db.SaveChangesAsync();
            (await fabricar.Should().ThrowAsync<DbUpdateException>()).Which.InnerException
                .Should().BeOfType<PostgresException>().Which.SqlState.Should().Be("42501");
            db.ChangeTracker.Clear();
            // Ni siquiera el proceso de fondo puede usar la vía inmediata con un Documento libre.
            Func<Task> directa = () => db.Database.ExecuteSqlAsync(
                $"SELECT public.app_inbound_senalar('DocumentoSubido', {evento.AgregadoId})");
            (await directa.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("42501");
        }
        (await SenalesAsync()).Should().Be(0);

        await DespacharAsync();
        await ComprobarEntregaAsync(evento.Id);
        using (AmbitoTenantExplicito.Establecer(Tec.Id))
        {
            await DenegarAsync(db, evento.Id);
            // Una marca confirmada basta, incluso antes de la transacción que cierra el evento.
            await usuario.Database.ExecuteSqlAsync($"""
                UPDATE "EventosBandejaSalida" SET "Estado" = 0, "DespachadoEnUtc" = NULL WHERE "Id" = {evento.Id}
                """);
            await DenegarAsync(db, evento.Id);
        }
    }

    [Fact]
    public async Task La_recuperacion_exige_READ_COMMITTED_incluso_para_un_evento_valido()
    {
        var evento = await SubirConSenalAsync(perder: true);
        using var tenant = AmbitoTenantExplicito.Establecer(Tec.Id);
        await using var sistema = Sistema(Tec);
        await using var ambito = sistema.CreateAsyncScope();
        var db = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        await using var transaccion = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead);
        await DenegarAsync(db, evento.Id, "25000");
        await transaccion.RollbackAsync();
        (await SenalesAsync()).Should().Be(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task La_recuperacion_rechaza_una_clave_o_una_carga_que_no_corresponde_al_agregado(bool alterarClave)
    {
        var agregado = Guid.NewGuid();
        var otro = Guid.NewGuid();
        var evento = EventoBandejaSalida.Registrar(DocumentoSubidoPorTec.TipoEstable, 1, agregado,
            JsonSerializer.Serialize(new { DocumentoId = alterarClave ? agregado : otro }),
            (alterarClave ? otro : agregado).ToString("D"), DateTime.UtcNow);
        await using var usuario = Runtime(Tec);
        usuario.EventosBandejaSalida.Add(evento);
        await usuario.SaveChangesAsync();

        using var tenant = AmbitoTenantExplicito.Establecer(Tec.Id);
        await using var sistema = Sistema(Tec);
        await using var ambito = sistema.CreateAsyncScope();
        var db = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        // Sin lectura vigente una llamada admitida terminaría sin señal. El rechazo lo acredita el 42501.
        await DenegarAsync(db, evento.Id);
        (await SenalesAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Dos_recuperaciones_concurrentes_del_mismo_evento_dejan_una_sola_senal()
    {
        var evento = await SubirConSenalAsync(perder: true);
        using var tenant = AmbitoTenantExplicito.Establecer(Tec.Id);
        await using var sistema = Sistema(Tec);
        await using var primero = sistema.CreateAsyncScope();
        await using var segundo = sistema.CreateAsyncScope();
        var db = primero.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var otro = segundo.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        await using var transaccion = await db.Database.BeginTransactionAsync();
        // Reservar el evento antes de insertar la señal para que el índice único no pueda causar la espera.
        await db.Database.ExecuteSqlAsync($"""
            SELECT 1 FROM "EventosBandejaSalida" WHERE "Id" = {evento.Id} FOR UPDATE
            """);
        await otro.Database.OpenConnectionAsync();
        var pidPrimero = ((NpgsqlConnection)db.Database.GetDbConnection()).ProcessID;
        var pidSegundo = ((NpgsqlConnection)otro.Database.GetDbConnection()).ProcessID;
        pidSegundo.Should().NotBe(pidPrimero);
        var concurrente = RecuperarAsync(otro, evento.Id);
        await EsperarBloqueoDeRecuperacionAsync(pidPrimero, pidSegundo, concurrente);
        concurrente.IsCompleted.Should().BeFalse();
        await RecuperarAsync(db, evento.Id);
        await transaccion.CommitAsync();
        await concurrente.WaitAsync(TimeSpan.FromSeconds(60));

        await using var tce = Runtime(Tce);
        var senal = await tce.SenalesInbound.SingleAsync();
        (senal.TenantOrigenId, senal.Tipo, senal.ObjetoId).Should().Be((Tec.Id, TipoSenalInbound.DocumentoSubido, evento.AgregadoId));
    }

    [Fact]
    public async Task Un_fallo_tras_insertar_revierte_el_aviso_y_la_marca_y_reintenta_cuando_toca()
    {
        var evento = await SubirConSenalAsync(perder: true);
        var fallo = new FalloTrasRecuperar();
        // El plazo leído de PostgreSQL ya tiene precisión de microsegundos.
        var primerDespachoUtc = evento.SiguienteIntentoEnUtc.AddMinutes(1);
        var reintentoEsperadoUtc = primerDespachoUtc + EventoBandejaSalida.EsperaBaseTrasFallo;
        await DespacharAsync(primerDespachoUtc, fallo);
        fallo.Ejecutado.Should().BeTrue();
        await using var tec = Runtime(Tec);
        var pendiente = await tec.EventosBandejaSalida.AsNoTracking().SingleAsync(e => e.Id == evento.Id);
        pendiente.Estado.Should().Be(EstadoEventoBandejaSalida.Pendiente);
        pendiente.Intentos.Should().Be(1);
        pendiente.SiguienteIntentoEnUtc.Should().Be(reintentoEsperadoUtc);
        (await tec.ProcesamientosEventoBandejaSalida.AnyAsync(p => p.EventoId == evento.Id)).Should().BeFalse();
        (await SenalesAsync()).Should().Be(0);

        await DespacharAsync(reintentoEsperadoUtc.AddMicroseconds(-1));
        (await SenalesAsync()).Should().Be(0);
        await DespacharAsync(reintentoEsperadoUtc);
        await ComprobarEntregaAsync(evento.Id);
        (await SenalesAsync()).Should().Be(1);
    }

    [Fact]
    public async Task El_cierre_de_la_version_anterior_sin_marca_deja_el_evento_para_la_nueva()
    {
        var evento = await SubirConSenalAsync(perder: true);
        await using var tec = Runtime(Tec);
        var anterior = await tec.EventosBandejaSalida.SingleAsync(e => e.Id == evento.Id);
        anterior.MarcarDespachado(evento.SiguienteIntentoEnUtc);
        await tec.SaveChangesAsync();
        await tec.Entry(anterior).ReloadAsync();
        anterior.Estado.Should().Be(EstadoEventoBandejaSalida.Pendiente);
        anterior.DespachadoEnUtc.Should().BeNull();
        anterior.ReclamadoHastaUtc.Should().BeNull();
        anterior.SiguienteIntentoEnUtc.Should().Be(evento.SiguienteIntentoEnUtc.AddMinutes(2));
        await DespacharAsync(anterior.SiguienteIntentoEnUtc);
        await ComprobarEntregaAsync(evento.Id);
        (await SenalesAsync()).Should().Be(1);
    }

    [Fact]
    public async Task Down_retira_solo_la_recuperacion_y_Up_la_restituye()
    {
        const string migracion = "20261213130000_RecuperaSenalesInbound";
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(Cadena, n => n.MigrationsAssembly("CaeManager.Migrations.PostgreSQL")).Options;
        await using var db = new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(),
            new TenantActualAmbiental { TenantId = Tec.Id });
        var anteriores = db.Database.GetMigrations().TakeWhile(id => id != migracion);
        var migrador = db.GetService<IMigrator>();
        await ComprobarAsync(true);
        await migrador.MigrateAsync(anteriores.Last());
        await ComprobarAsync(false);
        await migrador.MigrateAsync(migracion);
        await ComprobarAsync(true);

        async Task ComprobarAsync(bool instalada)
        {
            (await db.Database.SqlQuery<bool>($"""
                SELECT to_regprocedure('public.app_inbound_senalar(text,uuid)') IS NOT NULL
                   AND (to_regprocedure('public.app_inbound_recuperar_senal(uuid)') IS NOT NULL) = {instalada}
                   AND (to_regprocedure('public.conservar_senal_documento_inbound()') IS NOT NULL) = {instalada}
                   AND EXISTS (SELECT 1 FROM pg_trigger WHERE tgname = 'registrar_senal_documento_inbound'
                               AND tgrelid = 'public."EventosBandejaSalida"'::regclass) = {instalada}
                   AND EXISTS (SELECT 1 FROM pg_trigger WHERE tgname = 'conservar_senal_documento_inbound'
                               AND tgrelid = 'public."EventosBandejaSalida"'::regclass) = {instalada} AS "Value"
                """).SingleAsync()).Should().BeTrue();
        }
    }

    private async Task<EventoBandejaSalida> SubirConSenalAsync(bool perder, bool renovar = false)
    {
        var fila = await PrepararAsync(Tce, Tec, "Norte", "Ana");
        var fallos = new PerderSenalInmediata();
        await using var proveedor = Aplicacion(Tec, servicios =>
        {
            if (perder)
                servicios.ConfigureDbContext<CaeManagerDbContext>(o => o.AddInterceptors(fallos));
        });
        var cantidad = renovar ? 2 : 1;
        using var tenant = AmbitoTenantExplicito.Establecer(Tec.Id);
        for (var i = 0; i < cantidad; i++)
        {
            await using var ambito = proveedor.CreateAsyncScope();
            var respuesta = await SubirAsync(ambito.ServiceProvider, fila.Id);
            respuesta.Resultado.Should().Be(ResultadoSubidaTec.Subido, respuesta.Mensaje);
        }
        fallos.Intentos.Should().Be(perder ? 2 * cantidad : 0);

        await using var tec = Runtime(Tec);
        var vigente = await tec.Documentos.SingleAsync(d => d.SustituidoEnUtc == null);
        var eventos = await tec.EventosBandejaSalida.Where(e => e.Tipo == DocumentoSubidoPorTec.TipoEstable).ToListAsync();
        eventos.Should().HaveCount(cantidad);
        var evento = eventos.Single(e => e.AgregadoId == vigente.Id);
        evento.ClaveIdempotencia.Should().Be(vigente.Id.ToString("D"));
        evento.Estado.Should().Be(EstadoEventoBandejaSalida.Pendiente);
        evento.SiguienteIntentoEnUtc.Should().Be(evento.OcurridoEnUtc.AddMinutes(2));
        using var carga = JsonDocument.Parse(evento.Payload);
        carga.RootElement.EnumerateObject().Single().Name.Should().Be("DocumentoId");
        carga.RootElement.GetProperty("DocumentoId").GetGuid().Should().Be(vigente.Id);
        return evento;
    }

    private async Task EsperarBloqueoDeRecuperacionAsync(int pidPrimero, int pidSegundo, Task concurrente)
    {
        await using var observador = new NpgsqlConnection(Cadena);
        await observador.OpenAsync();
        await using var espera = new NpgsqlCommand("""
            SELECT EXISTS (
                SELECT 1 FROM pg_stat_activity
                 WHERE datname = current_database() AND usename = 'cae_app_runtime'
                   AND pid = @segundo AND wait_event_type = 'Lock'
                   AND @primero = ANY(pg_blocking_pids(pid)))
            """, observador);
        espera.Parameters.AddWithValue("primero", pidPrimero);
        espera.Parameters.AddWithValue("segundo", pidSegundo);
        var limite = DateTime.UtcNow.AddSeconds(30);
        while (!concurrente.IsCompleted && DateTime.UtcNow < limite)
        {
            if ((bool)(await espera.ExecuteScalarAsync())!)
                return;
            await Task.Delay(25);
        }
        if (concurrente.IsCompleted)
            await concurrente;
        throw new InvalidOperationException($"La segunda recuperación ({pidSegundo}) no esperó el bloqueo del evento de la primera ({pidPrimero}).");
    }

    private static Task RecuperarAsync(CaeManagerDbContext contexto, Guid id) =>
        contexto.Database.ExecuteSqlAsync($"SELECT public.app_inbound_recuperar_senal({id})");

    private static async Task DenegarAsync(CaeManagerDbContext contexto, Guid id, string estadoSql = "42501")
    {
        Func<Task> llamada = () => RecuperarAsync(contexto, id);
        (await llamada.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(estadoSql);
    }

    private async Task ComprobarEntregaAsync(Guid id)
    {
        await using var tec = Runtime(Tec);
        (await tec.EventosBandejaSalida.SingleAsync(e => e.Id == id)).Estado.Should().Be(EstadoEventoBandejaSalida.Despachado);
        (await tec.ProcesamientosEventoBandejaSalida.SingleAsync(p => p.EventoId == id))
            .Suscriptor.Should().Be("Inbound.RecuperarSenalDocumento");
    }

    private ServiceProvider Sistema(Sesion sesion, DateTime? ahora = null, DbCommandInterceptor? fallo = null) =>
        Aplicacion(sesion, servicios =>
        {
            servicios.AddSingleton<ICurrentUserService>(new CurrentUserServiceFalso());
            servicios.AddSingleton<IActorAuditoria>(new ActorAuditoriaFijoFalso());
            if (ahora is { } instante)
                servicios.AddSingleton<TimeProvider>(new RelojFijo(instante));
            if (fallo is not null)
                servicios.ConfigureDbContext<CaeManagerDbContext>(o => o.AddInterceptors(fallo));
        });

    private async Task DespacharAsync(DateTime? ahora = null, DbCommandInterceptor? fallo = null)
    {
        using var actor = AmbitoActorAuditoria.EstablecerSistema();
        await using var sistema = Sistema(Tec, ahora ?? DateTime.UtcNow.AddMinutes(3), fallo);
        var despachador = sistema.GetRequiredService<DespachadorBandejaSalida>();
        await despachador.DespacharTenantAsync(Tec.Id, CancellationToken.None);
    }

    private sealed class RelojFijo(DateTime instante) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(instante);
    }

    private sealed class PerderSenalInmediata : DbCommandInterceptor
    {
        public int Intentos { get; private set; }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!command.CommandText.Contains("app_inbound_senalar(", StringComparison.Ordinal))
                return ValueTask.FromResult(result);
            Intentos++;
            throw new TimeoutException("Se perdió la señal inmediata.");
        }
    }

    private sealed class FalloTrasRecuperar : DbCommandInterceptor
    {
        public bool Ejecutado { get; private set; }

        public override ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
            int result, CancellationToken cancellationToken = default)
        {
            if (!command.CommandText.Contains("app_inbound_recuperar_senal(", StringComparison.Ordinal))
                return ValueTask.FromResult(result);
            Ejecutado = true;
            throw new InvalidOperationException("Fallo después del INSERT y antes de la marca.");
        }
    }
}
