using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.CotejarCifEmpresaContratista;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.ContratosAcceso;

/// <summary>
/// El adaptador de la aplicación (B-07b, <see cref="CotejoCifInboundEnBase"/>) sobre la misma siembra: con el DbContext de
/// runtime y el contexto firmado por su interceptor, como en producción. Rechaza la llamada dentro de una transacción (la
/// de EF o una ambiental) antes de llegar a la base, y traduce las respuestas de la función sin añadir nada.
/// </summary>
public partial class EmpresaPorCifBajoRuntimeTests
{
    [Fact]
    public async Task El_adaptador_rechaza_el_cotejo_dentro_de_una_transaccion_antes_de_llamar_a_la_base()
    {
        await using (var contexto = ContextoRuntime(_tce.Id, _gestora))
        {
            var cotejo = new CotejoCifInboundEnBase(contexto);
            await using (var transaccion = await contexto.Database.BeginTransactionAsync())
            {
                await FluentActions.Awaiting(() => cotejo.CotejarAsync(CifTec))
                    .Should().ThrowAsync<InvalidOperationException>().WithMessage("*transacción*");
                await transaccion.RollbackAsync();
            }

            using (new System.Transactions.TransactionScope(System.Transactions.TransactionScopeAsyncFlowOption.Enabled))
            {
                await FluentActions.Awaiting(() => cotejo.CotejarAsync(CifTec))
                    .Should().ThrowAsync<InvalidOperationException>("también una transacción ambiental, en la que Npgsql se alista");
            }

            (await ContarTrazaAsync("true")).Should().Be(0, "ninguno de los dos llegó a la función");
            (await cotejo.CotejarAsync(CifTec)).Should().Be(RespuestaCotejoCif.Coincidencia("Montajes Moncayo S.L.", CifTec),
                "control: fuera de la transacción se coteja");
        }

        (await ContarTrazaAsync("\"Papel\" = 'Consultante'")).Should().Be(1,
            "la traza del cotejo admitido queda confirmada: nadie la puede deshacer con un ROLLBACK");
    }

    [Fact]
    public async Task El_adaptador_traduce_sin_coincidencia_TIE_y_autonomo_a_una_sola_forma()
    {
        await using var contexto = ContextoRuntime(_tce.Id, _gestora);
        var cotejo = new CotejoCifInboundEnBase(contexto);

        (await cotejo.CotejarAsync(CifSinTenant)).Should().Be(RespuestaCotejoCif.SinCoincidencia);
        (await cotejo.CotejarAsync(DniAutonomo)).Should().Be(RespuestaCotejoCif.SinCoincidencia, "un autónomo no se revela");
        (await cotejo.CotejarAsync("ABC123456")).Should().Be(RespuestaCotejoCif.SinCoincidencia,
            "la TIE recibe 22023 de la función, antes de trazar y contar, y no revela nada");
        (await ContarTrazaAsync("\"Papel\" = 'Consultante'")).Should().Be(2, "la TIE no llegó a trazar ni a contar");
    }

    [Fact]
    public async Task El_adaptador_traduce_el_limite_y_la_denegacion_de_la_funcion()
    {
        await SembrarCotejosAsync(_tce.Id, _gestora, AnadeCotejoCifInbound.LimiteCotejosPorUsuarioHora, "now() - interval '50 minutes'");

        await using (var contexto = ContextoRuntime(_tce.Id, _gestora))
            (await new CotejoCifInboundEnBase(contexto).CotejarAsync(CifTec)).Should().Be(RespuestaCotejoCif.LimiteSuperado);

        await using (var sinLinea = ContextoRuntime(_tceSinLinea.Id, _gestora))
            (await new CotejoCifInboundEnBase(sinLinea).CotejarAsync(CifTec)).Should().Be(RespuestaCotejoCif.Denegado);

        (await ContarTrazaAsync("\"Papel\" = 'Consultado'")).Should().Be(0, "ni el límite ni la denegación llegan a buscar el CIF");
    }

    private CaeManagerDbContext ContextoRuntime(Guid tenantId, Guid usuario)
    {
        var usuarioActual = new CurrentUserServiceFalso(usuario, Roles.Administrador, tenantOrigenId: tenantId);
        var tenant = new TenantActualAmbiental { TenantId = tenantId };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena), n => n.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(
                new TenantSelladoInterceptor(tenant),
                new TenantRlsConnectionInterceptor(tenant, new SinTenantSeleccionado(), usuarioActual, BaseDatosPostgresDePruebas.FirmanteContextoRls),
                new ConcurrenciaOptimistaInterceptor())
            .Options;
        return new(opciones, new EphemeralDataProtectionProvider(), tenant);
    }

    private sealed class SinTenantSeleccionado : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => null;
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada => null;
    }
}
