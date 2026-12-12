using System.Data.Common;
using CaeManager.Application.Common;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.MultiTenancy;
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
        var retirada = Asignar();
        var pendiente = Asignar();
        foreach (var fila in new[] { retirada, pendiente })
            datos.AsignacionesTrabajadorContratoAcceso.Add(fila).Property(a => a.TenantId).CurrentValue = tec.Id;
        await datos.SaveChangesAsync();

        // El contexto de datos confirma la retirada después de la selección y antes de abrir la transacción del lote.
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

        using (AmbitoTenantExplicito.Establecer(tec.Id))
        {
            var filas = await datos.AsignacionesTrabajadorContratoAcceso.AsNoTracking().ToDictionaryAsync(a => a.Id);
            filas[retirada.Id].RetiradaEnUtc.Should().NotBeNull();
            filas[pendiente.Id].Estado.Should().Be(EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar);
            filas[pendiente.Id].DecididaEnUtc.Should().BeNull();
        }
        (await ConfirmacionAsignacionesDemoSeeder.ConfirmarAsignacionesSembradasAsync(
            datos, NullLogger.Instance, CancellationToken.None)).Should().Be(1, "una selección nueva solo incluye la pendiente");
    }

    private sealed class AntesDeEscribir(Func<Task> retirar) : DbTransactionInterceptor
    {
        public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default)
        {
            await retirar();
            return result;
        }
    }

    private sealed class Contexto(DbContextOptions<CaeManagerDbContext> opciones)
        : CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), new TenantActualAmbiental())
    {
        private Guid? TenantAmbito => AmbitoTenantExplicito.TenantIdActual;

        protected override void OnModelCreating(ModelBuilder builder)
        {
            foreach (var tipo in builder.Model.GetEntityTypes().Select(t => t.ClrType).ToArray())
                builder.Ignore(tipo);

            builder.Entity<Tenant>().HasKey(t => t.Id);
            builder.Entity<AsignacionTrabajadorContratoAcceso>().HasKey(a => a.Id);
            builder.Entity<AsignacionTrabajadorContratoAcceso>().HasQueryFilter(a => a.TenantId == TenantAmbito);
        }
    }
}
