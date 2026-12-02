using System.Text.Json.Serialization;
using CaeManager.Application.BandejaSalida;
using CaeManager.Application.Common;
using CaeManager.Domain.Notificaciones;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.BandejaSalida;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.IntegrationTests.Arranque;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.BandejaSalida;

/// <summary>
/// Despachador de la bandeja de salida (IN-41b) con el cableado de producción: <see cref="ArnesDeArranqueRuntime"/> conecta
/// como <c>cae_app_runtime</c> con contexto firmado, los interceptores reales y <c>EnableRetryOnFailure</c> (por
/// <c>ConfiguracionDeContexto</c>), así que las transacciones del despachador corren dentro de la estrategia de ejecución
/// igual que en producción. X e Y son dos Tenants propietarios. Todo lo que se comprueba se lee como propietario, sin el
/// filtro de EF ni la RLS.
/// </summary>
public class DespachadorBandejaSalidaTests
{
    private static readonly Guid UsuarioDelEfecto = Guid.NewGuid();
    private readonly Tenant _tenantX = new("Tenant propietario X");
    private readonly Tenant _tenantY = new("Tenant propietario Y");
    private readonly RelojMovible _reloj = new(DateTimeOffset.UtcNow);

    [Fact]
    public async Task Una_reentrega_no_repite_el_efecto()
    {
        await using var arnes = await CrearArnesAsync(s => s.AddScoped<ISuscriptorEventoBandejaSalida, SuscriptorContable>());
        var evento = await RegistrarAsync(arnes, _tenantX.Id, "reentrega");
        var despachador = arnes.Servicios.GetRequiredService<DespachadorBandejaSalida>();

        (await despachador.DespacharTenantAsync(_tenantX.Id, CancellationToken.None)).Should().Be(1);
        (await EstadoAsync(arnes, evento)).Should().Be((short)EstadoEventoBandejaSalidaEsperado.Despachado);

        // Reentrega simulada: el despachador murió antes de cerrar el evento, que vuelve a estar pendiente.
        await ComoPropietarioAsync(arnes,
            """UPDATE "EventosBandejaSalida" SET "Estado" = 0, "DespachadoEnUtc" = NULL, "ReclamadoHastaUtc" = NULL WHERE "Id" = @id""",
            ("id", evento));
        (await despachador.DespacharTenantAsync(_tenantX.Id, CancellationToken.None)).Should().Be(1, "se vuelve a reclamar");

        (await EstadoAsync(arnes, evento)).Should().Be((short)EstadoEventoBandejaSalidaEsperado.Despachado);
        (await ContarEfectosAsync(arnes)).Should().Be(1, "la marca de procesado impide repetir el efecto");
        (await ContarMarcasAsync(arnes, evento)).Should().Be(1);
    }

    [Fact]
    public async Task Dos_despachos_concurrentes_del_mismo_evento_dejan_un_solo_efecto_y_una_sola_marca()
    {
        var encuentro = new PuntoDeEncuentro(participantes: 2);
        await using var arnes = await CrearArnesAsync(s =>
        {
            s.AddSingleton(encuentro);
            s.AddScoped<ISuscriptorEventoBandejaSalida, SuscriptorContableQueEspera>();
        });
        var evento = await RegistrarAsync(arnes, _tenantX.Id, "concurrente");
        var despachador = arnes.Servicios.GetRequiredService<DespachadorBandejaSalida>();

        // Sin pasar por el reclamo: los dos ven el evento sin marca, hacen su efecto y esperan al otro antes de guardar.
        // Cada uno abre su scope, su DbContext y su conexión física.
        await Task.WhenAll(
            Task.Run(() => despachador.DespacharEventoAsync(_tenantX.Id, evento, CancellationToken.None)),
            Task.Run(() => despachador.DespacharEventoAsync(_tenantX.Id, evento, CancellationToken.None)));

        encuentro.Llegaron.Should().Be(2, "los dos despachos llegaron a la vez al efecto: si no, el test no mide la carrera");
        (await ContarMarcasAsync(arnes, evento)).Should().Be(1);
        (await ContarEfectosAsync(arnes)).Should().Be(1, "el perdedor choca con la marca única y su efecto se deshace con ella");
        (await EstadoAsync(arnes, evento)).Should().Be((short)EstadoEventoBandejaSalidaEsperado.Despachado);
    }

    [Fact]
    public async Task El_despacho_de_un_Tenant_no_reclama_ni_marca_ni_procesa_nada_del_otro()
    {
        await using var arnes = await CrearArnesAsync(s => s.AddScoped<ISuscriptorEventoBandejaSalida, SuscriptorContable>());
        var deX = await RegistrarAsync(arnes, _tenantX.Id, "x");
        var deY = await RegistrarAsync(arnes, _tenantY.Id, "y");

        (await arnes.Servicios.GetRequiredService<DespachadorBandejaSalida>().DespacharTenantAsync(_tenantX.Id, CancellationToken.None))
            .Should().Be(1, "solo el de X");

        (await EstadoAsync(arnes, deX)).Should().Be((short)EstadoEventoBandejaSalidaEsperado.Despachado);
        (await EstadoAsync(arnes, deY)).Should().Be((short)EstadoEventoBandejaSalidaEsperado.Pendiente);
        (await EscalarComoPropietarioAsync<bool>(arnes,
            """SELECT "ReclamadoHastaUtc" IS NULL AND "Intentos" = 0 FROM "EventosBandejaSalida" WHERE "Id" = @id""", ("id", deY)))
            .Should().BeTrue("el de Y ni se reclamó ni se intentó");
        (await ContarMarcasAsync(arnes, deY)).Should().Be(0);
        (await EscalarComoPropietarioAsync<long>(arnes,
            """SELECT count(*) FROM "NotificacionesUsuario" WHERE "UsuarioDestinatarioId" = @u AND "TenantId" = @t""",
            ("u", UsuarioDelEfecto), ("t", _tenantY.Id)))
            .Should().Be(0, "ningún efecto en Y");
        (await EscalarComoPropietarioAsync<long>(arnes,
            """SELECT count(*) FROM "ProcesamientosEventoBandejaSalida" WHERE "TenantId" <> @t""", ("t", _tenantX.Id)))
            .Should().Be(0, "toda marca lleva el Tenant del evento");
    }

    [Fact]
    public async Task Sin_ambito_de_Tenant_el_reclamo_no_toca_nada()
    {
        await using var arnes = await CrearArnesAsync(_ => { });
        var deX = await RegistrarAsync(arnes, _tenantX.Id, "x");

        using (var ambito = arnes.Servicios.CreateScope())
        {
            var reclamados = await DespachadorBandejaSalida.ReclamarLoteAsync(
                ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>(), _tenantX.Id, 50, _reloj.GetUtcNow().UtcDateTime,
                DespachadorBandejaSalida.PlazoReclamo, CancellationToken.None);
            reclamados.Should().BeEmpty("sin Tenant fijado, cero filas aunque el SQL nombre el Tenant");
        }

        (await EscalarComoPropietarioAsync<bool>(arnes,
            """SELECT "ReclamadoHastaUtc" IS NULL FROM "EventosBandejaSalida" WHERE "Id" = @id""", ("id", deX)))
            .Should().BeTrue();
    }

    [Fact]
    public async Task Si_falla_el_guardado_del_comando_no_queda_ni_el_cambio_de_dominio_ni_el_evento()
    {
        await using var arnes = await CrearArnesAsync(_ => { });
        await RegistrarAsync(arnes, _tenantX.Id, "repetida");

        // El «comando»: un cambio de dominio y un hecho cuya clave choca con el índice único, en el mismo SaveChanges.
        var cambio = new NotificacionUsuario(UsuarioDelEfecto, "Cambio de dominio", "Del comando que falla");
        var guardar = async () =>
        {
            using var _ = AmbitoTenantExplicito.Establecer(_tenantX.Id);
            using var ambito = arnes.Servicios.CreateScope();
            var dbContext = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
            dbContext.NotificacionesUsuario.Add(cambio);
            ambito.ServiceProvider.GetRequiredService<IBandejaSalidaEventos>().Registrar(new HechoDePrueba(Guid.NewGuid(), "repetida"));
            await dbContext.SaveChangesAsync();
        };

        (await guardar.Should().ThrowAsync<DbUpdateException>())
            .Which.InnerException.Should().BeOfType<PostgresException>()
            .Which.ConstraintName.Should().Be("UX_EventosBandejaSalida_Clave");

        (await EscalarComoPropietarioAsync<long>(arnes, """SELECT count(*) FROM "NotificacionesUsuario" WHERE "Id" = @id""", ("id", cambio.Id)))
            .Should().Be(0, "el cambio de dominio se deshizo con el evento");
        (await EscalarComoPropietarioAsync<long>(arnes, """SELECT count(*) FROM "EventosBandejaSalida" WHERE "ClaveIdempotencia" = 'repetida'"""))
            .Should().Be(1, "solo el registrado antes");
    }

    [Fact]
    public async Task Un_suscriptor_que_falla_gasta_intentos_con_espera_hasta_Fallido_sin_repetir_al_que_ya_marco()
    {
        await using var arnes = await CrearArnesAsync(s =>
        {
            s.AddScoped<ISuscriptorEventoBandejaSalida, SuscriptorContable>();
            s.AddScoped<ISuscriptorEventoBandejaSalida, SuscriptorQueFalla>();
        });
        var evento = await RegistrarAsync(arnes, _tenantX.Id, "fallo");
        var despachador = arnes.Servicios.GetRequiredService<DespachadorBandejaSalida>();

        (await despachador.DespacharTenantAsync(_tenantX.Id, CancellationToken.None)).Should().Be(1);

        var tras1 = await FilaAsync(arnes, evento);
        tras1.Estado.Should().Be((short)EstadoEventoBandejaSalidaEsperado.Pendiente);
        tras1.Intentos.Should().Be(1);
        tras1.SiguienteIntentoEnUtc.Should().BeAfter(_reloj.GetUtcNow().UtcDateTime, "espera antes de reintentar");
        tras1.ReclamadoHastaUtc.Should().BeNull("el reclamo se libera");
        tras1.UltimoError.Should().StartWith($"Suscriptor {SuscriptorQueFalla.NombreEstable}: InvalidOperationException");
        (await despachador.DespacharTenantAsync(_tenantX.Id, CancellationToken.None)).Should().Be(0, "en espera no se reclama");

        for (var intento = 2; intento <= 5; intento++)
        {
            _reloj.Fijar((await FilaAsync(arnes, evento)).SiguienteIntentoEnUtc.AddSeconds(1));
            (await despachador.DespacharTenantAsync(_tenantX.Id, CancellationToken.None)).Should().Be(1);
            (await FilaAsync(arnes, evento)).Intentos.Should().Be(intento);
        }

        var final = await FilaAsync(arnes, evento);
        final.Estado.Should().Be((short)EstadoEventoBandejaSalidaEsperado.Fallido);
        final.DespachadoEnUtc.Should().BeNull();
        (await ContarEfectosAsync(arnes)).Should().Be(1, "el suscriptor que ya marcó no se repite en los reintentos");
        (await EscalarComoPropietarioAsync<long>(arnes,
            """SELECT count(*) FROM "ProcesamientosEventoBandejaSalida" WHERE "EventoId" = @id AND "Suscriptor" = @s""",
            ("id", evento), ("s", SuscriptorQueFalla.NombreEstable)))
            .Should().Be(0, "el que falla no deja marca");

        _reloj.Fijar(_reloj.GetUtcNow().AddDays(30));
        (await despachador.DespacharTenantAsync(_tenantX.Id, CancellationToken.None)).Should().Be(0, "un Fallido no se reclama");
    }

    // ── Arnés ────────────────────────────────────────────────────────────────

    private async Task<ArnesDeArranqueRuntime> CrearArnesAsync(Action<IServiceCollection> suscriptores)
    {
        var arnes = await ArnesDeArranqueRuntime.CrearAsync(datosDePruebaActivos: false, serviciosAdicionales: s =>
        {
            // El registro de producción de la bandeja (InfrastructureServiceCollectionExtensions) y un reloj que el test mueve.
            s.AddSingleton<TimeProvider>(_reloj);
            s.AddScoped<IBandejaSalidaEventos, BandejaSalidaEventos>();
            s.AddSingleton<DespachadorBandejaSalida>();
            s.AddScoped<ITransaccionDeComando, TransaccionDeComando>();
            suscriptores(s);
        });

        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(arnes.CadenaPropietario).Options;
        await using var propietario = new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), new TenantActualAmbiental());
        propietario.Tenants.AddRange(_tenantX, _tenantY);
        await propietario.SaveChangesAsync();
        return arnes;
    }

    private static async Task<Guid> RegistrarAsync(ArnesDeArranqueRuntime arnes, Guid tenantId, string clave)
    {
        using var _ = AmbitoTenantExplicito.Establecer(tenantId);
        using var ambito = arnes.Servicios.CreateScope();
        var agregado = Guid.NewGuid();
        ambito.ServiceProvider.GetRequiredService<IBandejaSalidaEventos>().Registrar(new HechoDePrueba(agregado, clave));
        await ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>().SaveChangesAsync();

        return await EscalarComoPropietarioAsync<Guid>(arnes,
            """SELECT "Id" FROM "EventosBandejaSalida" WHERE "AgregadoId" = @a AND "TenantId" = @t""", ("a", agregado), ("t", tenantId));
    }

    private static Task<short> EstadoAsync(ArnesDeArranqueRuntime arnes, Guid evento) =>
        EscalarComoPropietarioAsync<short>(arnes, """SELECT "Estado" FROM "EventosBandejaSalida" WHERE "Id" = @id""", ("id", evento));

    private static Task<long> ContarEfectosAsync(ArnesDeArranqueRuntime arnes) =>
        EscalarComoPropietarioAsync<long>(arnes,
            """SELECT count(*) FROM "NotificacionesUsuario" WHERE "UsuarioDestinatarioId" = @u""", ("u", UsuarioDelEfecto));

    private static Task<long> ContarMarcasAsync(ArnesDeArranqueRuntime arnes, Guid evento) =>
        EscalarComoPropietarioAsync<long>(arnes,
            """SELECT count(*) FROM "ProcesamientosEventoBandejaSalida" WHERE "EventoId" = @id""", ("id", evento));

    private static async Task<(short Estado, int Intentos, DateTime SiguienteIntentoEnUtc, DateTime? ReclamadoHastaUtc,
        DateTime? DespachadoEnUtc, string? UltimoError)> FilaAsync(ArnesDeArranqueRuntime arnes, Guid evento)
    {
        await using var conexion = new NpgsqlConnection(arnes.CadenaPropietario);
        await conexion.OpenAsync();
        await using var orden = new NpgsqlCommand(
            """
            SELECT "Estado", "Intentos", "SiguienteIntentoEnUtc", "ReclamadoHastaUtc", "DespachadoEnUtc", "UltimoError"
            FROM "EventosBandejaSalida" WHERE "Id" = @id
            """, conexion);
        orden.Parameters.AddWithValue("id", evento);
        await using var lector = await orden.ExecuteReaderAsync();
        (await lector.ReadAsync()).Should().BeTrue();
        return (lector.GetInt16(0), lector.GetInt32(1), lector.GetDateTime(2),
            lector.IsDBNull(3) ? null : lector.GetDateTime(3),
            lector.IsDBNull(4) ? null : lector.GetDateTime(4),
            lector.IsDBNull(5) ? null : lector.GetString(5));
    }

    private static async Task<T> EscalarComoPropietarioAsync<T>(ArnesDeArranqueRuntime arnes, string sql, params (string Nombre, object Valor)[] parametros)
    {
        await using var conexion = new NpgsqlConnection(arnes.CadenaPropietario);
        await conexion.OpenAsync();
        await using var orden = new NpgsqlCommand(sql, conexion);
        foreach (var (nombre, valor) in parametros)
            orden.Parameters.AddWithValue(nombre, valor);
        return (T)(await orden.ExecuteScalarAsync())!;
    }

    private static async Task ComoPropietarioAsync(ArnesDeArranqueRuntime arnes, string sql, params (string Nombre, object Valor)[] parametros)
    {
        await using var conexion = new NpgsqlConnection(arnes.CadenaPropietario);
        await conexion.OpenAsync();
        await using var orden = new NpgsqlCommand(sql, conexion);
        foreach (var (nombre, valor) in parametros)
            orden.Parameters.AddWithValue(nombre, valor);
        (await orden.ExecuteNonQueryAsync()).Should().Be(1);
    }

    // ── Dobles ───────────────────────────────────────────────────────────────

    /// <summary>Valores congelados de EstadoEventoBandejaSalida, escritos aquí para que el test no se mueva si el enum cambia.</summary>
    private enum EstadoEventoBandejaSalidaEsperado : short
    {
        Pendiente = 0,
        Despachado = 1,
        Fallido = 2,
    }

    private sealed record HechoDePrueba(Guid Agregado, [property: JsonIgnore] string Clave) : IEventoDominio
    {
        [JsonIgnore] public string Tipo => "Pruebas.Hecho";
        [JsonIgnore] public short VersionEsquema => 1;
        [JsonIgnore] public Guid AgregadoId => Agregado;
        [JsonIgnore] public string ClaveIdempotencia => Clave;
    }

    /// <summary>Efecto contable y sin idempotencia propia: una notificación por llamada. Solo la marca lo protege.</summary>
    private class SuscriptorContable(CaeManagerDbContext dbContext) : ISuscriptorEventoBandejaSalida
    {
        public virtual string Nombre => "Pruebas.Contable";

        public bool Atiende(string tipo) => tipo == "Pruebas.Hecho";

        public virtual Task ProcesarAsync(EventoBandejaSalidaLeido evento, CancellationToken cancellationToken)
        {
            dbContext.NotificacionesUsuario.Add(new NotificacionUsuario(UsuarioDelEfecto, "Efecto", $"Evento {evento.Id}"));
            return Task.CompletedTask;
        }
    }

    private sealed class SuscriptorContableQueEspera(CaeManagerDbContext dbContext, PuntoDeEncuentro encuentro)
        : SuscriptorContable(dbContext)
    {
        public override async Task ProcesarAsync(EventoBandejaSalidaLeido evento, CancellationToken cancellationToken)
        {
            await base.ProcesarAsync(evento, cancellationToken);
            await encuentro.EsperarAsync();
        }
    }

    private sealed class SuscriptorQueFalla : ISuscriptorEventoBandejaSalida
    {
        public const string NombreEstable = "Pruebas.QueFalla";

        public string Nombre => NombreEstable;

        public bool Atiende(string tipo) => tipo == "Pruebas.Hecho";

        public Task ProcesarAsync(EventoBandejaSalidaLeido evento, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Fallo provocado por el test.");
    }

    /// <summary>Deja pasar cuando han llegado todos los participantes, o a los 10 s (y entonces el test lo detecta).</summary>
    private sealed class PuntoDeEncuentro(int participantes)
    {
        private readonly TaskCompletionSource _todos = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _llegados;

        public int Llegaron => Volatile.Read(ref _llegados);

        public async Task EsperarAsync()
        {
            if (Interlocked.Increment(ref _llegados) >= participantes)
                _todos.TrySetResult();
            await Task.WhenAny(_todos.Task, Task.Delay(TimeSpan.FromSeconds(10)));
        }
    }

    private sealed class RelojMovible(DateTimeOffset inicio) : TimeProvider
    {
        private DateTimeOffset _ahora = inicio;

        public override DateTimeOffset GetUtcNow() => _ahora;

        public void Fijar(DateTime utc) => _ahora = new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc));

        public void Fijar(DateTimeOffset momento) => _ahora = momento;
    }

}
