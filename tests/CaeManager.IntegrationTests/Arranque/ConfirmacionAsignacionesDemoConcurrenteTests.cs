using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.DecidirAsignacionTrabajador;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Infrastructure.Persistence.Seed;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CaeManager.IntegrationTests.Arranque;

public class ConfirmacionAsignacionesDemoConcurrenteTests
{
    [Fact]
    public async Task La_retirada_y_el_rechazo_despues_de_la_seleccion_dan_conflicto_y_se_conservan()
    {
        await using var arnes = await ArnesDeArranqueRuntime.CrearAsync(datosDePruebaActivos: true);
        using var ambito = arnes.Servicios.CreateScope();
        var servicios = ambito.ServiceProvider;
        var configuracion = new ConfigurationBuilder().AddConfiguration(servicios.GetRequiredService<IConfiguration>())
            .AddInMemoryCollection(new Dictionary<string, string?> { [InboundDemoSeeder.ClaveConfiguracion] = "true" })
            .Build();
        var db = servicios.GetRequiredService<CaeManagerDbContext>();
        await InboundDemoSeeder.SeedAsync(db, servicios.GetRequiredService<UserManager<ApplicationUser>>(),
            servicios.GetRequiredService<IUserStore<ApplicationUser>>(), new AlmacenDeSiembraInboundEnMemoria(),
            configuracion, EntornoDePrueba.Desarrollo, NullLogger.Instance);
        await using (var inicial = servicios.GetRequiredService<FabricaContextoDeBootstrap>().Crear())
            await LineaInboundDemoSeeder.SeedAsync(inicial, configuracion, EntornoDePrueba.Desarrollo, NullLogger.Instance);

        var tecId = await db.Tenants.Where(t => t.Nombre == InboundDemoSeeder.NombreTenantMoncayo).Select(t => t.Id).SingleAsync();
        var hoy = DiaDeNegocio.Hoy().ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        List<AsignacionTrabajadorContratoAcceso> pendientes;
        using (AmbitoTenantExplicito.Establecer(tecId))
            pendientes = await db.AsignacionesTrabajadorContratoAcceso.AsNoTracking()
                .Where(a => a.RetiradaEnUtc == null && a.Estado == EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar)
                .ToListAsync();
        pendientes.Should().HaveCount(2).And.OnlyContain(a => a.AsignadaEnUtc < hoy && a.AsignadaEnUtc.TimeOfDay == TimeSpan.Zero);
        var retirada = pendientes[0];
        var rechazada = pendientes[1];

        // El lote de bootstrap ya está seleccionado. Las dos escrituras de tráfico se confirman en otras conexiones.
        var intercalado = new AntesDeConfirmar(tecId, async () =>
        {
            using var otroAmbito = arnes.Servicios.CreateScope();
            var runtime = otroAmbito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
            using (AmbitoTenantExplicito.Establecer(tecId))
            {
                var asignacion = await runtime.AsignacionesTrabajadorContratoAcceso.SingleAsync(a => a.Id == retirada.Id);
                asignacion.Retirar(asignacion.AsignadaPorUsuarioId, DateTime.UtcNow);
                await runtime.SaveChangesAsync();
            }

            using var tce = AmbitoTenantExplicito.Establecer(rechazada.TenantTceId);
            var gestora = await runtime.Users.Where(u => u.Email == InboundDemoSeeder.EmailGestoraTce).Select(u => u.Id).SingleAsync();
            var tenant = otroAmbito.ServiceProvider.GetRequiredService<ITenantActual>();
            var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
                .UseNpgsql(BaseDatosPostgresDePruebas.CadenaComoRuntime(arnes.CadenaPropietario))
                .AddInterceptors(new TenantRlsConnectionInterceptor(tenant,
                    otroAmbito.ServiceProvider.GetRequiredService<IClienteActivoSeleccionado>(),
                    new CurrentUserServiceFalso(gestora, Roles.GestorCae, tenantOrigenId: rechazada.TenantTceId),
                    BaseDatosPostgresDePruebas.FirmanteContextoRls));
            await using var decision = new CaeManagerDbContext(opciones.Options, servicios.GetRequiredService<IDataProtectionProvider>(), tenant);
            (await new DecisorAsignacionTrabajadorTceEnBase(decision).DecidirAsync(
                rechazada.ContratoAccesoId, rechazada.Id, confirmar: false, superarCupo: false))
                .Should().Be(RespuestaDecisionAsignacion.Rechazada);
        });

        using var ambitoBootstrap = arnes.Servicios.CreateScope();
        var sp = ambitoBootstrap.ServiceProvider;
        var opcionesBootstrap = new DbContextOptionsBuilder<CaeManagerDbContext>();
        ConfiguracionDeContexto.Aplicar(opcionesBootstrap, sp, arnes.CadenaPropietario);
        opcionesBootstrap.AddInterceptors(intercalado);
        await using var bootstrap = new CaeManagerDbContext(opcionesBootstrap.Options,
            sp.GetRequiredService<IDataProtectionProvider>(), sp.GetRequiredService<ITenantActual>());
        await FluentActions.Awaiting(() => ConfirmacionAsignacionesDemoSeeder.ConfirmarAsignacionesSembradasAsync(
                bootstrap, NullLogger.Instance, CancellationToken.None))
            .Should().ThrowAsync<DbUpdateConcurrencyException>()
            .WithMessage($"{ConcurrenciaOptimista.CodigoConflicto}*");

        intercalado.Ejecutado.Should().BeTrue("las dos filas llegaron a la actualización administrativa");
        using var lectura = AmbitoTenantExplicito.Establecer(tecId);
        var filas = await db.AsignacionesTrabajadorContratoAcceso.AsNoTracking().ToDictionaryAsync(a => a.Id);
        filas[retirada.Id].RetiradaEnUtc.Should().NotBeNull();
        filas[retirada.Id].Estado.Should().Be(EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar);
        filas[retirada.Id].DecididaEnUtc.Should().BeNull();
        filas[rechazada.Id].Estado.Should().Be(EstadoAsignacionTrabajadorContrato.Rechazada);
        filas[rechazada.Id].DecididaEnUtc.Should().NotBeNull();
    }

    private sealed class AntesDeConfirmar(Guid tecId, Func<Task> intercalar) : SaveChangesInterceptor
    {
        public bool Ejecutado { get; private set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!Ejecutado && eventData.Context!.ChangeTracker.Entries<AsignacionTrabajadorContratoAcceso>()
                    .Count(e => e.Entity.TenantId == tecId && e.State == EntityState.Modified) == 2)
            {
                await intercalar();
                Ejecutado = true;
            }
            return result;
        }
    }
}
