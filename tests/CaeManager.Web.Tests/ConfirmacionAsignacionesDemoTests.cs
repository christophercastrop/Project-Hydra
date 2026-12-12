using CaeManager.Application.Common;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Seed;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CaeManager.Web.Tests;

public class ConfirmacionAsignacionesDemoTests
{
    [Fact]
    public async Task Si_se_retira_una_de_las_dos_seleccionadas_hay_conflicto_y_la_otra_sigue_pendiente()
    {
        await using var conexion = new SqliteConnection("Data Source=:memory:");
        await conexion.OpenAsync();
        await using var datos = new Contexto(new DbContextOptionsBuilder<CaeManagerDbContext>().UseSqlite(conexion).Options);
        await datos.Database.EnsureCreatedAsync();
        var tce = new Tenant(InboundDemoSeeder.NombreTenantTce);
        var tec = new Tenant(InboundDemoSeeder.NombreTenantMoncayo);
        tce.MarcarDatosDemoCompletados();
        tec.MarcarDatosDemoCompletados();
        datos.Tenants.AddRange(tce, tec);
        var ayer = DiaDeNegocio.Hoy().AddDays(-1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        AsignacionTrabajadorContratoAcceso Asignar() => AsignacionTrabajadorContratoAcceso.Asignar(
            tce.Id, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), ayer);
        // EF ordena los UPDATE por clave. La fila que entra en conflicto va después de la que se debe revertir.
        var ordenadas = new[] { Asignar(), Asignar() }.OrderBy(a => a.Id).ToArray();
        var pendiente = ordenadas[0];
        var retirada = ordenadas[1];
        foreach (var fila in ordenadas)
            datos.AsignacionesTrabajadorContratoAcceso.Add(fila).Property(a => a.TenantId).CurrentValue = tec.Id;
        await datos.SaveChangesAsync();

        // La retirada se guarda después de la selección y antes de que EF escriba el lote.
        var intercalado = new AntesDeEscribir(async () =>
        {
            retirada.Retirar(retirada.AsignadaPorUsuarioId, DateTime.UtcNow);
            await datos.SaveChangesAsync();
        });
        await using var siembra = new Contexto(new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseSqlite(conexion).AddInterceptors(intercalado).Options);
        await FluentActions.Awaiting(() => ConfirmacionAsignacionesDemoSeeder.ConfirmarAsignacionesSembradasAsync(
                siembra, NullLogger.Instance, CancellationToken.None))
            .Should().ThrowAsync<DbUpdateConcurrencyException>()
            .WithMessage($"{ConcurrenciaOptimista.CodigoConflicto}*");

        intercalado.Ejecutado.Should().BeTrue();
        using (AmbitoTenantExplicito.Establecer(tec.Id))
        {
            var filas = await datos.AsignacionesTrabajadorContratoAcceso.AsNoTracking().ToDictionaryAsync(a => a.Id);
            filas[retirada.Id].RetiradaEnUtc.Should().NotBeNull();
            filas[retirada.Id].Estado.Should().Be(EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar);
            filas[retirada.Id].DecididaEnUtc.Should().BeNull();
            filas[pendiente.Id].Estado.Should().Be(EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar);
            filas[pendiente.Id].DecididaEnUtc.Should().BeNull();
        }
        (await ConfirmacionAsignacionesDemoSeeder.ConfirmarAsignacionesSembradasAsync(
            datos, NullLogger.Instance, CancellationToken.None)).Should().Be(1, "una selección nueva solo incluye la pendiente");
        (await ConfirmacionAsignacionesDemoSeeder.ConfirmarAsignacionesSembradasAsync(
            datos, NullLogger.Instance, CancellationToken.None)).Should().Be(0, "la confirmación es idempotente");

        using var lectura = AmbitoTenantExplicito.Establecer(tec.Id);
        var confirmada = await datos.AsignacionesTrabajadorContratoAcceso.AsNoTracking().SingleAsync(a => a.Id == pendiente.Id);
        confirmada.Estado.Should().Be(EstadoAsignacionTrabajadorContrato.Confirmada);
        confirmada.DecididaEnUtc.Should().Be(ayer);
    }

    private sealed class AntesDeEscribir(Func<Task> retirar) : SaveChangesInterceptor
    {
        public bool Ejecutado { get; private set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            eventData.Context!.ChangeTracker.Entries<AsignacionTrabajadorContratoAcceso>()
                .Count(e => e.State == EntityState.Modified).Should().Be(2);
            await retirar();
            Ejecutado = true;
            return result;
        }
    }

    private sealed class TenantDeLaSiembra : ITenantActual
    {
        public Guid? TenantId => AmbitoTenantExplicito.TenantIdActual;
    }

    private sealed class Contexto(DbContextOptions<CaeManagerDbContext> opciones)
        : CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), new TenantDeLaSiembra())
    {
        private Guid? TenantAmbito => AmbitoTenantExplicito.TenantIdActual;

        protected override void OnModelCreating(ModelBuilder builder)
        {
            foreach (var tipo in builder.Model.GetEntityTypes().Select(t => t.ClrType).ToArray())
                builder.Ignore(tipo);

            builder.Entity<Tenant>().HasKey(t => t.Id);
            var asignacion = builder.Entity<AsignacionTrabajadorContratoAcceso>();
            asignacion.ToTable("AsignacionesTrabajadorContratoAcceso");
            asignacion.HasKey(a => a.Id);
            asignacion.Property(a => a.Estado).HasConversion<string>();
            asignacion.HasQueryFilter(a => a.TenantId == TenantAmbito);
        }
    }
}
