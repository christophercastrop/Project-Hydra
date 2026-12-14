using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

public partial class EvidenciasInboundBajoRuntimeTests
{
    internal async Task PrepararReversionAsync(TratamientoRequisitosReingreso? tratamiento)
    {
        if (tratamiento is null)
            await RegistrarAsync(_formacion, _tipoFormacionX);
        else
        {
            await using var db = Contexto(_lector.Id, _usuarioLector);
            var contrato = await db.ContratosAcceso.Include(c => c.Participaciones).SingleAsync(c => c.Id == _contrato.Id);
            var otra = Empresa.CrearComoContraparte("Segunda Empresa contratista", "B10380228");
            db.Empresas.Add(otra);
            contrato.AnadirParticipacion(otra.Id, _hoy.AddDays(-6));
            await db.SaveChangesAsync();
            contrato.RetirarParticipacion(otra.Id, _hoy.AddDays(-2), _usuarioLector, DateTime.UtcNow.AddDays(-2));
            await db.SaveChangesAsync();
            contrato.AnadirParticipacion(otra.Id, _hoy, tratamiento.Value, _usuarioLector, DateTime.UtcNow);
            await db.SaveChangesAsync();
        }
    }

    internal static EvidenciasInboundBajoRuntimeTests DesdeBaseVacia() =>
        new(BaseDatosPostgresDePruebas.CadenaConexionDeBaseVacia());

    internal CaeManagerDbContext ContextoDeMigracion() => Contexto(_contratista.Id);
}

// Solo los casos de reversión migran desde cero. El resto de las pruebas de evidencias usa la plantilla.
public sealed class ReversionReingresoTests : IAsyncLifetime
{
    private readonly EvidenciasInboundBajoRuntimeTests _escenario = EvidenciasInboundBajoRuntimeTests.DesdeBaseVacia();

    public async Task InitializeAsync()
    {
        await using var propietario = _escenario.ContextoDeMigracion();
        await propietario.Database.MigrateAsync();
        await _escenario.InitializeAsync();
    }

    public Task DisposeAsync() => _escenario.DisposeAsync();

    [Theory]
    [InlineData(null, "CK_Reversion_SinFechaNiRevalidacion")]
    [InlineData(TratamientoRequisitosReingreso.Conservar, "CK_Reversion_SinReingreso")]
    [InlineData(TratamientoRequisitosReingreso.Rechazar, "CK_Reversion_SinReingreso")]
    public async Task El_Down_de_reingreso_no_pierde_datos_de_otro_Tenant_aunque_no_haya_duplicados(
        TratamientoRequisitosReingreso? tratamiento, string restriccion)
    {
        await _escenario.PrepararReversionAsync(tratamiento);

        await using var propietario = _escenario.ContextoDeMigracion();
        var migrador = propietario.GetService<IMigrator>();
        const string reingreso = "20261213220000_AnadeTratamientoRequisitosReingresoInbound";
        await migrador.MigrateAsync(reingreso);
        var revertir = () => migrador.MigrateAsync("20261213210000_AnadeRecuentoAsignacionesPendientesInbound");
        var error = (await revertir.Should().ThrowAsync<PostgresException>()).Which;
        (error.SqlState, error.ConstraintName).Should().Be((PostgresErrorCodes.CheckViolation, restriccion));
        (await propietario.Database.GetAppliedMigrationsAsync()).Last().Should().Be(reingreso);
    }

    [Fact]
    public async Task El_Down_de_reingreso_permite_revertir_y_reaplicar_sin_datos_nuevos()
    {
        await using var propietario = _escenario.ContextoDeMigracion();
        var migrador = propietario.GetService<IMigrator>();
        const string anterior = "20261213210000_AnadeRecuentoAsignacionesPendientesInbound";
        await migrador.MigrateAsync(anterior);
        (await propietario.Database.GetAppliedMigrationsAsync()).Last().Should().Be(anterior);
        await migrador.MigrateAsync();
        (await propietario.Database.GetPendingMigrationsAsync()).Should().BeEmpty();
    }
}
