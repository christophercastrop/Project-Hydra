using CaeManager.Application.Dashboard;
using CaeManager.Application.Dashboard.Queries;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Dashboard;
using CaeManager.Domain.Empresas;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Migraciones;

public sealed partial class TurnosInboundTests
{
    private const string AntesDeVia = "HistorialMarcaIdentidadInbound";
    private const string ConVia = "ViaDeAltaCentro";

    private CaeManagerDbContext ContextoConVia(TenantActualAmbiental actual)
    {
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(_cadena)
            .AddInterceptors(new TenantSelladoInterceptor(actual), new ConcurrenciaOptimistaInterceptor());
        return new CaeManagerDbContext(opciones.Options, new EphemeralDataProtectionProvider(), actual);
    }

    [Fact]
    public async Task ViaDeAltaCentro_admite_ida_vuelta_y_reaplicacion_con_altas_historicas()
    {
        await using var db = Contexto();
        await PrepararAsync(db, AntesDeVia);
        var anterior = await CatalogoAsync(db);
        anterior.Should().NotContain("ViaAlta");
        await MigrarAsync(db, ConVia);
        var despues = await CatalogoAsync(db);
        despues.Should().Contain("ViaAlta");
        await ComprobarHistoricosAsync();
        await VolverAsync(db, AntesDeVia, anterior);
        await MigrarAsync(db, ConVia);
        (await CatalogoAsync(db)).Should().Be(despues);
        await ComprobarHistoricosAsync();

        async Task ComprobarHistoricosAsync()
        {
            var centros = await db.Centros.IgnoreQueryFilters().Select(c => new { c.TenantId, c.ViaAlta }).ToListAsync();
            centros.Select(c => c.TenantId).Should().BeEquivalentTo(new[] { _a.Id, _b.Id });
            centros.Should().OnlyContain(c => c.ViaAlta == null);
            await AislamientoAsync();
        }
    }

    [Fact]
    public async Task ViaDeAltaCentro_rechaza_perder_la_via_y_conserva_el_importe_al_recalcular()
    {
        await using var db = Contexto();
        await MigrarAsync(db, ConVia);
        db.Tenants.Add(_a.Propietario);
        await db.SaveChangesAsync();
        var actual = new TenantActualAmbiental { TenantId = _a.Id };
        await using var altas = ContextoConVia(actual);
        var empresa = new Empresa("Empresa propia", _a.Cif);
        altas.Empresas.Add(empresa);
        var mes = new MesCuadroDireccion(2027, 1);
        var fecha = mes.InicioUtc.AddDays(2);
        var propio = new Centro(ViaAltaCentro.PropioInbound, empresa.Id, empresa.Id, "Nave propia");
        var outbound = new Centro(ViaAltaCentro.Outbound, empresa.Id, empresa.Id, "Nave Outbound");
        var anterior = new Centro(empresa.Id, empresa.Id, "Nave anterior");
        altas.Centros.AddRange(propio, outbound, anterior);
        altas.Entry(anterior).Property(c => c.ViaAlta).CurrentValue = null;
        foreach (var centro in new[] { propio, outbound, anterior })
            altas.Entry(centro).Property(c => c.CreadoEnUtc).CurrentValue = fecha;
        await altas.SaveChangesAsync();
        altas.ChangeTracker.Clear();

        await ComprobarAltasAsync();
        await ExigirRechazoDelTurnoAsync(db, AntesDeVia, "La reversión perdería la vía de alta de Centros de Trabajo.");
        await ComprobarAltasAsync();

        async Task ComprobarAltasAsync()
        {
            var vias = await altas.Centros.AsNoTracking().ToDictionaryAsync(c => c.Id, c => c.ViaAlta);
            vias[propio.Id].Should().Be(ViaAltaCentro.PropioInbound);
            vias[outbound.Id].Should().Be(ViaAltaCentro.Outbound);
            vias[anterior.Id].Should().BeNull();
            var medicion = new MedicionMensualCuadroDireccion(actual, altas, altas, altas, altas, altas, null!,
                empresasContext: altas, auditoria: altas);
            var (medida, decisiones) = await medicion.MedirConAltasAsync(mes, mes.FinUtc, default, medirDocumental: false);
            var tarifa = new TarifaOperadorCaeDto(_a.Id, ConceptoTarifaOperadorCae.CentroNuevo, 25m, "EUR", true, fecha);
            ValoracionOperadorCae.Valorar(medida, _a.Id, [tarifa], mes.FinUtc, decisiones).Single().Importe.Should().Be(50m);
        }
    }

    [Theory]
    [InlineData(ViaAltaCentro.PropioInbound)]
    [InlineData(ViaAltaCentro.Outbound)]
    public async Task ViaDeAltaCentro_protege_incluso_la_unica_via_en_una_baja_logica(ViaAltaCentro via)
    {
        await using var db = Contexto();
        await PrepararAsync(db, AntesDeVia);
        await MigrarAsync(db, ConVia);
        var empresa = _b.Contrato.ClienteEmpresarialId;
        var baja = new Centro(via, empresa, empresa, "Centro de baja");
        await using var local = ContextoConVia(new TenantActualAmbiental { TenantId = _b.Id });
        local.Centros.Add(baja);
        baja.MarcarComoEliminado(_b.Usuario);
        await local.SaveChangesAsync();
        await ExigirRechazoDelTurnoAsync(db, AntesDeVia, "La reversión perdería la vía de alta de Centros de Trabajo.");
        (await db.Centros.IgnoreQueryFilters().Where(c => c.EstaEliminado && c.Id == baja.Id)
            .Select(c => c.ViaAlta).SingleAsync()).Should().Be(via);
        await AislamientoAsync();
    }

    [Fact]
    public async Task Un_cierre_de_la_tanda_7_impide_bajar_inmediatamente_despues_del_relleno_de_8B()
    {
        await using var db = Contexto();
        await PrepararAsync(db, Apertura);
        var cierre = DiaDeNegocio.Hoy();
        await using (var local = Contexto(_a))
        {
            var contrato = await local.ContratosAcceso.SingleAsync(c => c.Id == _a.Contrato.Id);
            contrato.Finalizar(cierre, cierre);
            await local.SaveChangesAsync();
        }
        await MigrarAsync(db, "ConservaFinPorCierre");
        await ComprobarCierreAsync();
        await ExigirRechazoDelTurnoAsync(db, "RectificaEntradaInbound",
            "B095: la reversión perdería fechas de cierre de Asignaciones.");
        await ComprobarCierreAsync();
        await AislamientoAsync();

        async Task ComprobarCierreAsync()
        {
            var fechas = await db.AsignacionesTrabajadorContratoAcceso.IgnoreQueryFilters()
                .ToDictionaryAsync(a => a.ContratoAccesoId, a => a.FinPorCierre);
            fechas[_a.Contrato.Id].Should().Be(cierre);
            fechas[_b.Contrato.Id].Should().BeNull();
        }
    }

    private static async Task ExigirRechazoDelTurnoAsync(CaeManagerDbContext db, string anterior, string motivo)
    {
        var historial = (await db.Database.GetAppliedMigrationsAsync()).ToArray();
        var catalogo = await CatalogoAsync(db);
        var error = await FluentActions.Awaiting(() => MigrarAsync(db, anterior)).Should().ThrowAsync<PostgresException>();
        error.Which.SqlState.Should().Be(PostgresErrorCodes.RaiseException);
        error.Which.MessageText.Should().Be(motivo);
        (await db.Database.GetAppliedMigrationsAsync()).Should().Equal(historial);
        (await CatalogoAsync(db)).Should().Be(catalogo);
    }
}
