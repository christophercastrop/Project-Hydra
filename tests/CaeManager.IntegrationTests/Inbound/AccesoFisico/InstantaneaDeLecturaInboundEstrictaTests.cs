using System.Data;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Common;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AccesoFisico;

/// <summary>
/// La instantánea de lectura de Inbound (<see cref="IContratosAccesoQueryContext.EnInstantaneaDeLecturaAsync{T}"/>), sobre la
/// que la credencial de acceso físico decide qué contratos la sostienen (R4-01), no acepta una foto más débil que REPEATABLE
/// READ (revisión Codex, ronda 2 de la #447): con una transacción ambiente de menor aislamiento o con un
/// <c>TransactionScope</c> falla cerrado sin ejecutar la lectura; con una REPEATABLE READ ya abierta la comparte; sin ninguna,
/// abre la suya en REPEATABLE READ. Lo que se mide es la comprobación del aislamiento, no la RLS, así que va como propietario
/// de la base.
/// </summary>
public class InstantaneaDeLecturaInboundEstrictaTests : IAsyncLifetime
{
    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private CaeManagerDbContext _contexto = null!;

    public async Task InitializeAsync()
    {
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .Options;
        _contexto = new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), new SinTenant());
        await _contexto.Database.MigrateAsync();
    }

    public async Task DisposeAsync()
    {
        await _contexto.DisposeAsync();
        await BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);
    }

    private IContratosAccesoQueryContext Inbound => _contexto;

    [Theory]
    [InlineData(IsolationLevel.ReadCommitted)]
    [InlineData(IsolationLevel.ReadUncommitted)]
    public async Task Con_una_transaccion_ambiente_por_debajo_de_REPEATABLE_READ_falla_cerrado_sin_leer(IsolationLevel aislamiento)
    {
        await using var ambiente = await _contexto.Database.BeginTransactionAsync(aislamiento);
        var leyo = false;

        var ejecutar = () => Inbound.EnInstantaneaDeLecturaAsync(async ct =>
        {
            leyo = true;
            return await _contexto.Tenants.AnyAsync(ct);
        });

        await ejecutar.Should().ThrowAsync<InvalidOperationException>().WithMessage("*REPEATABLE READ*");
        leyo.Should().BeFalse("no hay una sola foto que garantizar");
    }

    [Fact]
    public async Task Con_un_TransactionScope_ambiente_falla_cerrado_sin_leer()
    {
        using var ambito = new System.Transactions.TransactionScope(System.Transactions.TransactionScopeAsyncFlowOption.Enabled);
        var leyo = false;

        var ejecutar = () => Inbound.EnInstantaneaDeLecturaAsync(async ct =>
        {
            leyo = true;
            return await _contexto.Tenants.AnyAsync(ct);
        });

        await ejecutar.Should().ThrowAsync<InvalidOperationException>().WithMessage("*TransactionScope*");
        leyo.Should().BeFalse();
    }

    [Theory]
    [InlineData(IsolationLevel.RepeatableRead)]
    [InlineData(IsolationLevel.Serializable)]
    public async Task Con_una_transaccion_ambiente_REPEATABLE_READ_o_superior_lee_en_ella(IsolationLevel aislamiento)
    {
        await using var ambiente = await _contexto.Database.BeginTransactionAsync(aislamiento);

        var dentro = await Inbound.EnInstantaneaDeLecturaAsync(async ct =>
        {
            await _contexto.Tenants.AnyAsync(ct);
            return _contexto.Database.CurrentTransaction;
        });

        dentro.Should().BeSameAs(ambiente, "comparte la transacción de fuera y no abre otra");
    }

    [Fact]
    public async Task Sin_transaccion_abre_la_suya_en_REPEATABLE_READ_y_la_cierra()
    {
        var aislamiento = await Inbound.EnInstantaneaDeLecturaAsync(async ct =>
        {
            await _contexto.Tenants.AnyAsync(ct);
            return _contexto.Database.CurrentTransaction!.GetDbTransaction().IsolationLevel;
        });

        aislamiento.Should().Be(IsolationLevel.RepeatableRead);
        _contexto.Database.CurrentTransaction.Should().BeNull("la instantánea se confirma al terminar");
    }

    private sealed class SinTenant : ITenantActual
    {
        public Guid? TenantId => null;
    }
}
