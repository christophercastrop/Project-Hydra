using CaeManager.Application.Common;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Tenants;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Seed;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CaeManager.IntegrationTests.Arranque;

/// <summary>
/// El acotamiento de <see cref="ConfirmacionAsignacionesDemoSeeder"/>, que escribe con la identidad de bootstrap el estado que
/// solo decide el Tenant TCE. Sobre PostgreSQL real y con el contexto de bootstrap, como en Program.cs. Solo confirma las
/// asignaciones que llevan la marca de la siembra (vigentes, pendientes y fechadas a la medianoche UTC de un día anterior a
/// hoy) de un Tenant TEC de un lote activo hacia el Tenant TCE del mismo lote. Si falta el marcador de demo en algún
/// Tenant de los lotes activos, la siembra falla antes de confirmar nada.
/// </summary>
public class ConfirmacionAsignacionesDemoSeederTests : IAsyncLifetime
{
    private ArnesDeArranqueRuntime _arnes = null!;
    private IConfiguration _configuracion = null!;
    private readonly DateTime _hoyUtc = DiaDeNegocio.Hoy().ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);

    private sealed record Sembradas(
        Guid Sembrada, Guid PorCommand, Guid Retirada, Guid DeHoy, Guid AOtroTce, Guid DeTecAjeno);

    public async Task InitializeAsync()
    {
        _arnes = await ArnesDeArranqueRuntime.CrearAsync(datosDePruebaActivos: true);
        _configuracion = new ConfigurationBuilder()
            .AddConfiguration(_arnes.Servicios.GetRequiredService<IConfiguration>())
            .AddInMemoryCollection(new Dictionary<string, string?> { [InboundDemoSeeder.ClaveConfiguracion] = "true" })
            .Build();
    }

    public Task DisposeAsync() => _arnes.DisposeAsync().AsTask();

    [Fact]
    public async Task Solo_confirma_las_sembradas_vigentes_de_dias_anteriores_de_un_Tenant_TEC_de_la_demo_hacia_su_Tenant_TCE()
    {
        var ids = await SembrarAsync(riberaSinMarcador: false);

        await using (var bootstrap = Bootstrap())
            await ConfirmacionAsignacionesDemoSeeder.SeedAsync(bootstrap, _configuracion, EntornoDePrueba.Desarrollo, NullLogger.Instance);

        var estados = await EstadosAsync();
        estados[ids.Sembrada].Should().Be((EstadoAsignacionTrabajadorContrato.Confirmada, (DateTime?)_hoyUtc.AddDays(-10)),
            "la sembrada vigente de un día anterior queda Confirmada, decidida en la fecha de la asignación");
        estados[ids.PorCommand].Estado.Should().Be(EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar,
            "la de un Command lleva el instante real, no la medianoche de la siembra");
        estados[ids.Retirada].Estado.Should().Be(EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar, "una retirada no se confirma");
        estados[ids.DeHoy].Estado.Should().Be(EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar,
            "una de hoy a medianoche no se distingue de un alta del día: no se confirma");
        estados[ids.AOtroTce].Estado.Should().Be(EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar,
            "un contrato de un Tenant TCE que no es de la demostración no lo confirma la siembra");
        estados[ids.DeTecAjeno].Estado.Should().Be(EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar,
            "un Tenant TEC que no es de la demostración no se toca");
        estados.Values.Where(e => e.Estado != EstadoAsignacionTrabajadorContrato.Confirmada)
            .Should().OnlyContain(e => e.DecididaEnUtc == null);

        await using (var bootstrap = Bootstrap())
            (await ConfirmacionAsignacionesDemoSeeder.ConfirmarAsignacionesSembradasAsync(bootstrap, NullLogger.Instance, CancellationToken.None))
                .Should().Be(0, "idempotente: la segunda pasada no confirma nada");
        (await EstadosAsync()).Should().BeEquivalentTo(estados);
    }

    // Mutaciones S03: unir las dos claves, comprobar nombres inactivos o cruzar los Tenants TCE de los dos lotes.
    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    public async Task Cada_lote_confirma_solo_sus_asignaciones_y_valida_solo_sus_nombres(
        bool demo, bool volumen, bool nombreInactivoOcupado)
    {
        var ids = await SembrarAsync(riberaSinMarcador: nombreInactivoOcupado && !demo, conVolumen: true,
            volumenSinMarcador: nombreInactivoOcupado && !volumen);
        await using var bootstrap = Bootstrap();

        await ConfirmacionAsignacionesDemoSeeder.SeedAsync(
            bootstrap, ConfiguracionDeLotes(demo, volumen), EntornoDePrueba.Desarrollo, NullLogger.Instance);

        var estados = await EstadosAsync();
        estados.Should().HaveCount(6);
        var confirmadas = new List<Guid>();
        if (demo)
            confirmadas.Add(ids.Sembrada);
        if (volumen)
            confirmadas.Add(ids.DeTecAjeno);
        estados.Where(e => e.Value.Estado == EstadoAsignacionTrabajadorContrato.Confirmada)
            .Select(e => e.Key).Should().BeEquivalentTo(confirmadas);
        foreach (var id in confirmadas)
            estados[id].DecididaEnUtc.Should().Be(_hoyUtc.AddDays(-10));
        estados[ids.AOtroTce].Estado.Should().Be(EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar,
            "la asignación de Moncayo al Tenant TCE de volumen no pertenece a ninguno de los dos lotes");
        estados.Where(e => !confirmadas.Contains(e.Key)).Select(e => e.Value)
            .Should().OnlyContain(e => e.Estado == EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar && e.DecididaEnUtc == null);
    }

    // Mutación S03: confirmar la demo antes de validar los nombres del lote de volumen.
    [Fact]
    public async Task Con_ambos_lotes_activos_un_nombre_de_volumen_sin_marcador_impide_confirmar_incluso_la_demo()
    {
        await SembrarAsync(riberaSinMarcador: false, conVolumen: true, volumenSinMarcador: true);
        var antes = await EstadosAsync();
        await using var bootstrap = Bootstrap();

        await FluentActions.Awaiting(() => ConfirmacionAsignacionesDemoSeeder.SeedAsync(
                bootstrap, ConfiguracionDeLotes(demo: true, volumen: true), EntornoDePrueba.Desarrollo, NullLogger.Instance))
            .Should().ThrowAsync<InvalidOperationException>()
            .WithMessage($"*{InboundVolumenSeeder.NombreTenantTec2}*sin el marcador de datos de demo*");
        (await EstadosAsync()).Should().BeEquivalentTo(antes);
    }

    private IConfiguration ConfiguracionDeLotes(bool demo, bool volumen) =>
        new ConfigurationBuilder().AddConfiguration(_configuracion)
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [InboundDemoSeeder.ClaveConfiguracion] = demo.ToString(),
                [InboundVolumenSeeder.ClaveConfiguracion] = volumen.ToString(),
            }).Build();

    [Fact]
    public async Task Un_Tenant_con_el_nombre_de_la_demo_y_sin_marcador_hace_fallar_la_siembra_sin_confirmar_nada()
    {
        var ids = await SembrarAsync(riberaSinMarcador: true);

        await using (var bootstrap = Bootstrap())
            await FluentActions.Awaiting(() => ConfirmacionAsignacionesDemoSeeder.SeedAsync(
                    bootstrap, _configuracion, EntornoDePrueba.Desarrollo, NullLogger.Instance))
                .Should().ThrowAsync<InvalidOperationException>()
                .WithMessage($"*{InboundDemoSeeder.NombreTenantRibera}*sin el marcador de datos de demo*");

        (await EstadosAsync())[ids.Sembrada].Should().Be((EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar, (DateTime?)null),
            "falla antes de escribir en ningún Tenant");
    }

    [Fact]
    public async Task El_Tenant_TCE_de_la_demo_sin_marcador_tambien_hace_fallar_la_siembra_sin_confirmar_nada()
    {
        var ids = await SembrarAsync(riberaSinMarcador: false, tceSinMarcador: true);

        await using (var bootstrap = Bootstrap())
            await FluentActions.Awaiting(() => ConfirmacionAsignacionesDemoSeeder.SeedAsync(
                    bootstrap, _configuracion, EntornoDePrueba.Desarrollo, NullLogger.Instance))
                .Should().ThrowAsync<InvalidOperationException>()
                .WithMessage($"*{InboundDemoSeeder.NombreTenantTce}*sin el marcador de datos de demo*");

        (await EstadosAsync())[ids.Sembrada].Should().Be((EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar, (DateTime?)null),
            "falla antes de escribir en ningún Tenant: el marcador se exige también al Tenant TCE, no solo a los Tenants TEC");
    }

    [Fact]
    public async Task Fuera_de_Development_la_siembra_lanza_sin_confirmar_nada()
    {
        var ids = await SembrarAsync(riberaSinMarcador: false);

        await using (var bootstrap = Bootstrap())
            await FluentActions.Awaiting(() => ConfirmacionAsignacionesDemoSeeder.SeedAsync(
                    bootstrap, _configuracion, new EntornoDePrueba("Production"), NullLogger.Instance))
                .Should().ThrowAsync<InvalidOperationException>().WithMessage("*solo puede activarse en Development*");

        (await EstadosAsync())[ids.Sembrada].Estado.Should().Be(EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar);
    }

    private CaeManagerDbContext Bootstrap() => _arnes.Servicios.GetRequiredService<FabricaContextoDeBootstrap>().Crear();

    /// <summary>
    /// El Tenant TCE y Montajes Moncayo de la demostración con su marcador; un Tenant TCE y un Tenant TEC ajenos a la
    /// demostración, también con marcador (el nombre es lo que los deja fuera); y, si se pide, Electricidad Ribera Baja sin
    /// marcador; o, con <c>tceSinMarcador</c>, el Tenant TCE de la demostración sin su marcador. En Moncayo, cinco asignaciones pendientes: la sembrada, la de un Command, una retirada, una de hoy y una a un
    /// contrato del Tenant TCE ajeno. Con <c>conVolumen</c>, los dos Tenants ajenos a la demo son los de volumen y
    /// la asignación del Tenant TEC de volumen apunta a su propio Tenant TCE.
    /// </summary>
    private async Task<Sembradas> SembrarAsync(bool riberaSinMarcador, bool tceSinMarcador = false,
        bool conVolumen = false, bool volumenSinMarcador = false)
    {
        var tce = tceSinMarcador
            ? new Tenant(InboundDemoSeeder.NombreTenantTce)
            : Marcado(new Tenant(InboundDemoSeeder.NombreTenantTce));
        var moncayo = Marcado(new Tenant(InboundDemoSeeder.NombreTenantMoncayo));
        var tceAjeno = Marcado(new Tenant(conVolumen ? InboundVolumenSeeder.NombreTenantTce : "Tenant TCE ajeno a la demostración"));
        var tecAjeno = Marcado(new Tenant(conVolumen ? InboundVolumenSeeder.NombreTenantTec1 : "Tenant TEC ajeno a la demostración"));

        await using var bootstrap = Bootstrap();
        // Cada alta de Tenant se guarda en el ámbito de ese Tenant, como en el resto de seeders: el registro de auditoría
        // que genera el alta necesita un Tenant resuelto.
        var tenants = new List<Tenant> { tce, moncayo, tceAjeno, tecAjeno };
        if (riberaSinMarcador)
            tenants.Add(new Tenant(InboundDemoSeeder.NombreTenantRibera));
        if (volumenSinMarcador)
            tenants.Add(new Tenant(InboundVolumenSeeder.NombreTenantTec2));
        foreach (var tenant in tenants)
        {
            using (AmbitoTenantExplicito.Establecer(tenant.Id))
            {
                bootstrap.Tenants.Add(tenant);
                await bootstrap.SaveChangesAsync();
            }
        }

        var usuario = Guid.NewGuid();
        var sembradaEn = _hoyUtc.AddDays(-10);

        Guid[] trabajadores;
        Sembradas ids;
        using (AmbitoTenantExplicito.Establecer(moncayo.Id))
        {
            trabajadores = await TrabajadoresAsync(bootstrap, "B10380194", "12345678Z", "00000000T", "00000001R", "00000002W", "00000003A");
            var contrato = Guid.NewGuid();
            var centro = Guid.NewGuid();
            var sembrada = AsignacionTrabajadorContratoAcceso.Asignar(tce.Id, contrato, centro, trabajadores[0], usuario, sembradaEn);
            var porCommand = AsignacionTrabajadorContratoAcceso.Asignar(
                tce.Id, contrato, centro, trabajadores[1], usuario, sembradaEn.AddHours(10).AddMinutes(37).AddSeconds(12));
            var retirada = AsignacionTrabajadorContratoAcceso.Asignar(tce.Id, contrato, centro, trabajadores[2], usuario, sembradaEn);
            var deHoy = AsignacionTrabajadorContratoAcceso.Asignar(tce.Id, contrato, centro, trabajadores[3], usuario, _hoyUtc);
            var aOtroTce = AsignacionTrabajadorContratoAcceso.Asignar(
                tceAjeno.Id, Guid.NewGuid(), Guid.NewGuid(), trabajadores[4], usuario, sembradaEn);
            bootstrap.AsignacionesTrabajadorContratoAcceso.AddRange(sembrada, porCommand, retirada, deHoy, aOtroTce);
            await bootstrap.SaveChangesAsync();
            retirada.Retirar(usuario, sembradaEn.AddDays(5));
            await bootstrap.SaveChangesAsync();
            ids = new Sembradas(sembrada.Id, porCommand.Id, retirada.Id, deHoy.Id, aOtroTce.Id, Guid.Empty);
        }

        using (AmbitoTenantExplicito.Establecer(tecAjeno.Id))
        {
            var deTecAjeno = await TrabajadoresAsync(bootstrap, "B10380236", "00000004G");
            var asignacion = AsignacionTrabajadorContratoAcceso.Asignar(
                conVolumen ? tceAjeno.Id : tce.Id, Guid.NewGuid(), Guid.NewGuid(), deTecAjeno[0], usuario, sembradaEn);
            bootstrap.AsignacionesTrabajadorContratoAcceso.Add(asignacion);
            await bootstrap.SaveChangesAsync();
            ids = ids with { DeTecAjeno = asignacion.Id };
        }

        var estados = await EstadosAsync();
        estados.Should().HaveCount(6, "control: las seis asignaciones existen");
        estados.Values.Should().OnlyContain(e => e.Estado == EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar,
            "control: todas nacen pendientes");
        return ids;
    }

    private static Tenant Marcado(Tenant tenant)
    {
        tenant.MarcarDatosDemoCompletados();
        return tenant;
    }

    private static async Task<Guid[]> TrabajadoresAsync(CaeManagerDbContext bootstrap, string cif, params string[] dnis)
    {
        var propia = new Empresa("Empresa contratista", cif);
        bootstrap.Empresas.Add(propia);
        await bootstrap.SaveChangesAsync();
        var trabajadores = dnis.Select((dni, i) => Trabajador.DeEmpresa(propia.Id, $"Trabajador {i}", "De prueba", dni)).ToArray();
        bootstrap.Trabajadores.AddRange(trabajadores);
        await bootstrap.SaveChangesAsync();
        return trabajadores.Select(t => t.Id).ToArray();
    }

    /// <summary>El estado de todas las asignaciones, leído con la identidad de bootstrap sin filtros de Tenant.</summary>
    private async Task<Dictionary<Guid, (EstadoAsignacionTrabajadorContrato Estado, DateTime? DecididaEnUtc)>> EstadosAsync()
    {
        await using var bootstrap = Bootstrap();
        return (await bootstrap.AsignacionesTrabajadorContratoAcceso.IgnoreQueryFilters()
                .Select(a => new { a.Id, a.Estado, a.DecididaEnUtc })
                .ToListAsync())
            .ToDictionary(a => a.Id, a => (a.Estado, a.DecididaEnUtc));
    }
}
