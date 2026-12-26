using System.Diagnostics.Metrics;
using CaeManager.Application.Common;
using CaeManager.Application.Documentos.Verificacion;
using CaeManager.Application.Tenants;
using CaeManager.Application.Tests.Comercial;
using CaeManager.Application.Trabajadores.Deteccion;
using CaeManager.Domain.DocumentosIa;
using CaeManager.Domain.Notificaciones;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Coordinacion;
using CaeManager.Infrastructure.DocumentosIa;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Infrastructure.Persistence.Repositories;
using CaeManager.Web.Tests.Coordinacion;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CaeManager.Web.Tests.DocumentosIa;

/// <summary>
/// Un intento pierde el liderazgo, se queda suspendido y despierta cuando otro ya recuperó el trabajo. Cada intento usa su
/// propio <see cref="CaeManagerDbContext"/>. El reclamo (FOR UPDATE SKIP LOCKED) es de PostgreSQL y aquí se imita; la misma
/// intercalación con el reclamo real está en <c>IntentoAntiguoDeAnalisisIaBajoRuntimeTests</c>.
/// </summary>
public class IntentoAntiguoDeAnalisisIaTests : IAsyncLifetime
{
    private static readonly AsyncLocal<Guid?> Marca = new();

    private readonly SqliteConnection _conexion = new("Data Source=:memory:;Foreign Keys=False");
    private readonly Domain.Tenants.Tenant _tenant = new("Tenant propietario de prueba");
    private readonly Guid _solicitante = Guid.NewGuid();

    public async Task InitializeAsync()
    {
        await _conexion.OpenAsync();
        await using var contexto = CrearContexto();
        var guion = contexto.Database.GenerateCreateScript();
        foreach (var tabla in new[] { "TrabajosAnalisisDocumento", "NotificacionesUsuario", "DeteccionesTrabajador" })
        {
            var inicio = guion.IndexOf($"CREATE TABLE \"{tabla}\"", StringComparison.Ordinal);
            inicio.Should().BeGreaterThanOrEqualTo(0, $"el guion generado debe incluir la tabla {tabla}");
            await contexto.Database.ExecuteSqlRawAsync(guion[inicio..(guion.IndexOf("\n);", inicio, StringComparison.Ordinal) + 3)]);
        }
    }

    public async Task DisposeAsync() => await _conexion.DisposeAsync();

    [Theory]
    [InlineData(true, "Ya tenía una revisión por resolver.")]
    [InlineData(true, null)]
    [InlineData(false, "Ya tenía una revisión por resolver.")]
    [InlineData(false, null)]
    public async Task El_intento_antiguo_no_cierra_ni_avisa_ni_cuenta_el_trabajo_que_otro_recupero(bool elOtroTermina, string? motivo)
    {
        var (trabajo, campanas, contados) = await ProcesarAsync(motivo, () => RecuperarDesdeOtroContextoAsync(elOtroTermina));

        trabajo.Estado.Should().Be(elOtroTermina ? EstadoTrabajoAnalisisDocumento.Completado : EstadoTrabajoAnalisisDocumento.Procesando);
        trabajo.Intentos.Should().Be(1, "lo sumó la recuperación");
        trabajo.MotivoDescarte.Should().BeNull();
        campanas.Should().HaveCount(elOtroTermina ? 1 : 0, "solo avisa quien cierra el trabajo");
        contados.Should().Be(0, "el intento antiguo no cuenta un análisis que no cerró");
    }

    [Fact]
    public async Task Si_nadie_lo_recupero_el_intento_cierra_avisa_y_cuenta()
    {
        var (trabajo, campanas, contados) = await ProcesarAsync(motivo: null, () => Task.CompletedTask);

        trabajo.Estado.Should().Be(EstadoTrabajoAnalisisDocumento.Completado);
        campanas.Should().ContainSingle();
        contados.Should().Be(1);
    }

    /// <summary>El servicio de detección no guarda: sus propuestas se confirman con el cierre del trabajo.</summary>
    [Fact]
    public async Task Una_deteccion_completada_deja_guardadas_sus_propuestas()
    {
        var (trabajo, campanas, contados) = await ProcesarAsync(null, () => Task.CompletedTask, TipoAnalisisDocumento.DeteccionTrabajadores);

        trabajo.Estado.Should().Be(EstadoTrabajoAnalisisDocumento.Completado);
        campanas.Should().ContainSingle();
        contados.Should().Be(1);
        (await LeerDeteccionesAsync()).Should().ContainSingle().Which.DocumentoId.Should().Be(trabajo.DocumentoId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Las_propuestas_de_un_intento_que_otro_recupero_no_se_guardan(bool elOtroTermina)
    {
        var (trabajo, campanas, contados) = await ProcesarAsync(
            null, () => RecuperarDesdeOtroContextoAsync(elOtroTermina), TipoAnalisisDocumento.DeteccionTrabajadores);

        trabajo.Estado.Should().Be(elOtroTermina ? EstadoTrabajoAnalisisDocumento.Completado : EstadoTrabajoAnalisisDocumento.Procesando);
        campanas.Should().HaveCount(elOtroTermina ? 1 : 0);
        contados.Should().Be(0);
        (await LeerDeteccionesAsync()).Should().BeEmpty("son del intento que ya no tenía el trabajo");
    }

    [Fact]
    public async Task Si_falla_el_guardado_de_una_deteccion_el_reintento_no_duplica_sus_propuestas()
    {
        var (trabajo, campanas, contados) = await ProcesarAsync(
            null, () => Task.CompletedTask, TipoAnalisisDocumento.DeteccionTrabajadores, new FalloDelPrimerGuardadoDeDetecciones());

        trabajo.Estado.Should().Be(EstadoTrabajoAnalisisDocumento.Completado);
        trabajo.Intentos.Should().Be(1, "el primer intento consta como fallido");
        campanas.Should().ContainSingle("solo avisa el intento que se guardó");
        contados.Should().Be(1);
        (await LeerDeteccionesAsync()).Should().ContainSingle();
    }

    private async Task<List<DeteccionTrabajador>> LeerDeteccionesAsync()
    {
        await using var lectura = CrearContexto();
        return await lectura.DeteccionesTrabajador.AsNoTracking().ToListAsync();
    }

    [Fact]
    public async Task Una_recuperacion_que_llega_tarde_no_reabre_el_trabajo_que_su_intento_acaba_de_cerrar()
    {
        await using var intento = CrearContexto();
        var propio = new TrabajoAnalisisDocumento(Guid.NewGuid(), _solicitante, TipoAnalisisDocumento.VerificacionIa);
        propio.MarcarEnProceso();
        intento.TrabajosAnalisisDocumento.Add(propio);
        await intento.SaveChangesAsync();

        await using var otro = CrearContexto();
        var estancado = await otro.TrabajosAnalisisDocumento.SingleAsync();
        propio.MarcarCompletado();
        await intento.SaveChangesAsync();
        estancado.RecuperarSiEstancado(TimeSpan.Zero, DateTime.UtcNow);

        await otro.Invoking(c => c.SaveChangesAsync()).Should().ThrowAsync<DbUpdateConcurrencyException>();
        await using var lectura = CrearContexto();
        (await lectura.TrabajosAnalisisDocumento.AsNoTracking().SingleAsync()).Estado.Should().Be(EstadoTrabajoAnalisisDocumento.Completado);
    }

    /// <summary>Devolver un trabajo al apagarse no suma intento: el reclamo siguiente solo se distingue por cuándo empezó.</summary>
    [Fact]
    public async Task Una_recuperacion_que_llega_tarde_no_da_por_fallido_un_reclamo_nuevo_tras_un_apagado()
    {
        await using var apagada = CrearContexto();
        var trabajo = new TrabajoAnalisisDocumento(Guid.NewGuid(), _solicitante, TipoAnalisisDocumento.VerificacionIa);
        trabajo.RegistrarFallo("primero");
        trabajo.RegistrarFallo("segundo");
        trabajo.MarcarEnProceso();
        apagada.TrabajosAnalisisDocumento.Add(trabajo);
        await apagada.SaveChangesAsync();

        await using var recuperacion = CrearContexto();
        var estancado = await recuperacion.TrabajosAnalisisDocumento.SingleAsync();

        trabajo.DevolverAPendienteTrasCancelacion();
        await apagada.SaveChangesAsync();
        await using var nueva = CrearContexto();
        var reclamado = await ReclamarAsync(nueva);
        reclamado!.Intentos.Should().Be(estancado.Intentos, "control: Estado e Intentos vuelven a coincidir");

        estancado.RecuperarSiEstancado(TimeSpan.Zero, DateTime.UtcNow);
        estancado.Estado.Should().Be(EstadoTrabajoAnalisisDocumento.Fallido, "control: era el último intento");
        await recuperacion.Invoking(c => c.SaveChangesAsync()).Should().ThrowAsync<DbUpdateConcurrencyException>();

        reclamado.MarcarCompletado();
        await nueva.SaveChangesAsync();
        await using var lectura = CrearContexto();
        (await lectura.TrabajosAnalisisDocumento.AsNoTracking().SingleAsync()).Estado.Should().Be(EstadoTrabajoAnalisisDocumento.Completado);
    }

    /// <summary>Lo que hace la otra réplica: recupera el trabajo estancado, lo vuelve a reclamar y, si toca, lo termina.</summary>
    private async Task RecuperarDesdeOtroContextoAsync(bool termina)
    {
        await using var otro = CrearContexto();
        var trabajo = await otro.TrabajosAnalisisDocumento.SingleAsync();
        trabajo.RecuperarSiEstancado(TimeSpan.Zero, DateTime.UtcNow);
        await otro.SaveChangesAsync();
        trabajo.MarcarEnProceso();
        await otro.SaveChangesAsync();
        if (!termina) return;

        trabajo.MarcarCompletado();
        otro.NotificacionesUsuario.Add(new NotificacionUsuario(_solicitante, "Verificación automática terminada", "Revisado.", "/documentos", "Ver"));
        await otro.SaveChangesAsync();
    }

    private async Task<(TrabajoAnalisisDocumento Trabajo, List<NotificacionUsuario> Campanas, long Contados)> ProcesarAsync(
        string? motivo, Func<Task> mientrasEstabaSuspendido, TipoAnalisisDocumento tipo = TipoAnalisisDocumento.VerificacionIa,
        IInterceptor? alGuardar = null)
    {
        await using (var siembra = CrearContexto())
        {
            siembra.TrabajosAnalisisDocumento.Add(new TrabajoAnalisisDocumento(Guid.NewGuid(), _solicitante, tipo));
            await siembra.SaveChangesAsync();
        }

        var tenants = new TenantsQueryContextFalso();
        tenants.ListaTenants.Add(_tenant);
        await using var proveedor = new ServiceCollection()
            .AddSingleton<ITenantsQueryContext>(tenants)
            .AddScoped(_ => CrearContexto(alGuardar))
            .AddScoped<IUnitOfWork>(sp => sp.GetRequiredService<CaeManagerDbContext>())
            .AddScoped<INotificacionUsuarioRepository, NotificacionUsuarioRepository>()
            .AddScoped(sp =>
            {
                var contexto = sp.GetRequiredService<CaeManagerDbContext>();
                return SondeoConRetrocesoTests.Doble<ITrabajoAnalisisDocumentoRepository>.Crear(m =>
                    m.Name == nameof(ITrabajoAnalisisDocumentoRepository.ReclamarSiguientePendienteAsync) ? ReclamarAsync(contexto) : null);
            })
            .AddSingleton<IVerificacionIaDocumentoService>(new VerificacionSuspendida(motivo, mientrasEstabaSuspendido))
            .AddScoped<IDeteccionTrabajadoresService>(sp =>
                new DeteccionSinGuardar(sp.GetRequiredService<CaeManagerDbContext>(), mientrasEstabaSuspendido))
            .BuildServiceProvider();

        var marca = Guid.NewGuid();
        long contados = 0;
        var contador = CaeManager.Application.Common.Observabilidad.DocumentosProcesados;
        using var oyente = new MeterListener
        {
            InstrumentPublished = (instrumento, l) =>
            {
                if (ReferenceEquals(instrumento, contador)) l.EnableMeasurementEvents(instrumento);
            },
        };
        oyente.SetMeasurementEventCallback<long>((_, medida, _, _) =>
        {
            if (Marca.Value == marca) Interlocked.Add(ref contados, medida);
        });
        oyente.Start();

        var lider = new LiderDeUnCiclo();
        using var servicio = new ProcesadorAnalisisDocumentoHostedService(
            proveedor.GetRequiredService<IServiceScopeFactory>(), lider, SondeoConRetrocesoTests.Doble<IAlertaOperativa>.Crear(),
            TimeProvider.System, NullLogger<ProcesadorAnalisisDocumentoHostedService>.Instance);

        Marca.Value = marca;
        await servicio.StartAsync(CancellationToken.None);
        await lider.CicloTerminado.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await servicio.StopAsync(CancellationToken.None);

        await using var lectura = CrearContexto();
        return (await lectura.TrabajosAnalisisDocumento.AsNoTracking().SingleAsync(),
            await lectura.NotificacionesUsuario.AsNoTracking().ToListAsync(), Interlocked.Read(ref contados));
    }

    private static async Task<TrabajoAnalisisDocumento?> ReclamarAsync(CaeManagerDbContext contexto)
    {
        var trabajo = await contexto.TrabajosAnalisisDocumento
            .FirstOrDefaultAsync(t => t.Estado == EstadoTrabajoAnalisisDocumento.Pendiente);
        if (trabajo is null) return null;
        trabajo.MarcarEnProceso();
        await contexto.SaveChangesAsync();
        return trabajo;
    }

    private CaeManagerDbContext CrearContexto(IInterceptor? alGuardar = null)
    {
        var tenant = new TenantActualAmbiental { TenantId = _tenant.Id };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>().UseSqlite(_conexion).AddInterceptors(new TenantSelladoInterceptor(tenant));
        if (alGuardar is not null) opciones.AddInterceptors(alGuardar);
        return new CaeManagerDbContext(opciones.Options,
            new EphemeralDataProtectionProvider(), tenant);
    }

    private sealed class VerificacionSuspendida(string? motivo, Func<Task> mientras) : IVerificacionIaDocumentoService
    {
        public async Task<string?> ProcesarDocumentoAsync(EncargoVerificacionIa encargo, CancellationToken cancellationToken = default)
        {
            await mientras();
            return motivo;
        }
    }

    /// <summary>Como el servicio real: propone en el contexto que recibe y no guarda.</summary>
    private sealed class DeteccionSinGuardar(CaeManagerDbContext contexto, Func<Task> mientras) : IDeteccionTrabajadoresService
    {
        public async Task<string?> ProcesarDocumentoAsync(Guid documentoId, CancellationToken cancellationToken = default)
        {
            await mientras();
            contexto.DeteccionesTrabajador.Add(DeteccionTrabajador.Nuevo(documentoId, Guid.NewGuid(), "Persona", "Nueva", "12345678Z"));
            return null;
        }
    }

    private sealed class FalloDelPrimerGuardadoDeDetecciones : SaveChangesInterceptor
    {
        private bool _fallado;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (_fallado || !eventData.Context!.ChangeTracker.Entries<DeteccionTrabajador>().Any(e => e.State == EntityState.Added))
                return ValueTask.FromResult(result);

            _fallado = true;
            throw new InvalidOperationException("Primer guardado interrumpido.");
        }
    }

    private sealed class LiderDeUnCiclo : IEleccionLiderService
    {
        public TaskCompletionSource CicloTerminado { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<bool> IntentarEjecutarComoLiderAsync(
            string clave, Func<CancellationToken, Task> trabajo, CancellationToken cancellationToken)
        {
            try
            {
                await trabajo(cancellationToken);
                return true;
            }
            finally
            {
                CicloTerminado.TrySetResult();
            }
        }
    }
}
