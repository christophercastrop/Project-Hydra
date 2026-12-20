using CaeManager.Application.Common;
using CaeManager.Application.Documentos.Verificacion;
using CaeManager.Domain.DocumentosIa;
using CaeManager.Domain.Notificaciones;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Coordinacion;
using CaeManager.Infrastructure.DocumentosIa;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using CaeManager.IntegrationTests.Arranque;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CaeManager.IntegrationTests.DocumentosIa;

/// <summary>
/// Dos intentos del mismo trabajo, con dos contextos independientes conectados como <c>cae_app_runtime</c>, la recuperación
/// y el reclamo reales. El antiguo despierta cuando el nuevo ya lo reclamó o ya lo terminó: no puede cambiar su desenlace.
/// </summary>
public class IntentoAntiguoDeAnalisisIaBajoRuntimeTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_intento_antiguo_no_descarta_el_trabajo_que_otro_recupero(bool elOtroTermina)
    {
        await using var arnes = await ArnesDeArranqueRuntime.CrearAsync(datosDePruebaActivos: false, serviciosAdicionales: s =>
        {
            s.AddScoped<IUnitOfWork>(sp => sp.GetRequiredService<CaeManagerDbContext>());
            s.AddScoped<ITrabajoAnalisisDocumentoRepository, TrabajoAnalisisDocumentoRepository>();
            s.AddScoped<INotificacionUsuarioRepository, NotificacionUsuarioRepository>();
            s.AddScoped<IVerificacionIaDocumentoService>(sp =>
                new VerificacionSuspendida(sp.GetRequiredService<IServiceScopeFactory>(), elOtroTermina));
        });

        var propietario = new Tenant("Tenant propietario de prueba");
        await using (var siembra = CrearContextoPropietario(arnes.CadenaPropietario))
        {
            siembra.Tenants.Add(propietario);
            await siembra.SaveChangesAsync();
            using var _ = AmbitoTenantExplicito.Establecer(propietario.Id);
            siembra.TrabajosAnalisisDocumento.Add(
                new TrabajoAnalisisDocumento(Guid.NewGuid(), Guid.NewGuid(), TipoAnalisisDocumento.VerificacionIa));
            await siembra.SaveChangesAsync();
        }

        var lider = new LiderDeUnCiclo();
        using (var procesador = new ProcesadorAnalisisDocumentoHostedService(
            arnes.Servicios.GetRequiredService<IServiceScopeFactory>(), lider, new AlertaOperativaMuda(),
            TimeProvider.System, NullLogger<ProcesadorAnalisisDocumentoHostedService>.Instance))
        {
            await procesador.StartAsync(CancellationToken.None);
            await lider.CicloTerminado.Task.WaitAsync(TimeSpan.FromMinutes(1));
            await procesador.StopAsync(CancellationToken.None);
        }

        await using var lectura = CrearContextoPropietario(arnes.CadenaPropietario);
        var trabajo = await lectura.TrabajosAnalisisDocumento.IgnoreQueryFilters().AsNoTracking()
            .SingleAsync(t => t.TenantId == propietario.Id);
        var campanas = await lectura.NotificacionesUsuario.IgnoreQueryFilters().AsNoTracking()
            .CountAsync(n => n.TenantId == propietario.Id);

        trabajo.Intentos.Should().Be(1, "control: el otro intento lo recuperó de verdad");
        trabajo.Estado.Should().Be(elOtroTermina ? EstadoTrabajoAnalisisDocumento.Completado : EstadoTrabajoAnalisisDocumento.Procesando);
        trabajo.MotivoDescarte.Should().BeNull();
        campanas.Should().Be(elOtroTermina ? 1 : 0);
    }

    /// <summary>Mientras el intento antiguo está suspendido, otro recupera el trabajo desde su propio ámbito.</summary>
    private sealed class VerificacionSuspendida(IServiceScopeFactory ambitos, bool elOtroTermina) : IVerificacionIaDocumentoService
    {
        public async Task<string?> ProcesarDocumentoAsync(EncargoVerificacionIa encargo, CancellationToken cancellationToken = default)
        {
            using var ambito = ambitos.CreateScope();
            var contexto = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
            var repositorio = ambito.ServiceProvider.GetRequiredService<ITrabajoAnalisisDocumentoRepository>();

            // Pasan los 15 minutos de umbral.
            await contexto.TrabajosAnalisisDocumento.ExecuteUpdateAsync(
                s => s.SetProperty(t => t.IniciadoEnUtc, DateTime.UtcNow.AddMinutes(-20)), cancellationToken);
            var umbral = TimeSpan.FromMinutes(15);
            foreach (var estancado in await repositorio.ObtenerEstancadosAsync(umbral, cancellationToken))
                estancado.RecuperarSiEstancado(umbral, DateTime.UtcNow);
            await contexto.SaveChangesAsync(cancellationToken);

            // Y la espera entre intentos. La fila cambia por debajo del contexto, así que se suelta la copia que tenía.
            await contexto.TrabajosAnalisisDocumento.ExecuteUpdateAsync(
                s => s.SetProperty(t => t.SiguienteIntentoEnUtc, (DateTime?)null), cancellationToken);
            contexto.ChangeTracker.Clear();
            var trabajo = await repositorio.ReclamarSiguientePendienteAsync(cancellationToken);
            trabajo.Should().NotBeNull("el trabajo recuperado vuelve a ser reclamable");

            if (elOtroTermina)
            {
                trabajo!.MarcarCompletado();
                contexto.NotificacionesUsuario.Add(new NotificacionUsuario(
                    trabajo.UsuarioSolicitanteId!.Value, "Verificación automática terminada", "Revisado.", "/documentos", "Ver"));
                await contexto.SaveChangesAsync(cancellationToken);
            }

            return "Ya tenía una revisión por resolver.";
        }
    }

    private static CaeManagerDbContext CrearContextoPropietario(string cadena)
    {
        var tenant = new TenantPorAmbito();
        return new CaeManagerDbContext(
            new DbContextOptionsBuilder<CaeManagerDbContext>()
                .UseNpgsql(cadena, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
                .AddInterceptors(new TenantSelladoInterceptor(tenant))
                .Options,
            new EphemeralDataProtectionProvider(), tenant);
    }

    private sealed class TenantPorAmbito : ITenantActual
    {
        public Guid? TenantId => AmbitoTenantExplicito.TenantIdActual;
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

    private sealed class AlertaOperativaMuda : IAlertaOperativa
    {
        public void Emitir(string mensaje, NivelAlertaOperativa nivel) { }

        public void CapturarExcepcion(Exception excepcion) { }

        public void DejarMigaDePan(string mensaje) { }

        public IDisposable IniciarAmbitoDeCaptura() => new MemoryStream();
    }
}
