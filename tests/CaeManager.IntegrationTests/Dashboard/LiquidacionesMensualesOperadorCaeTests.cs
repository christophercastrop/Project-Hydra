using CaeManager.Application.Common;
using CaeManager.Domain.Common;
using CaeManager.Domain.Dashboard;
using CaeManager.Domain.Operaciones;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Dashboard;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.IntegrationTests.Arranque;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Dashboard;

/// <summary>
/// La liquidación mensual de cada Operador CAE externo que guarda el cierre del Cuadro de dirección, con la composición
/// real y el tráfico como <c>cae_app_runtime</c>: qué guarda, para quién, y que ya guardada no se cambia ni la lee otro.
/// </summary>
public class LiquidacionesMensualesOperadorCaeTests : IAsyncLifetime
{
    private const string PermisoDenegado = "42501";

    private readonly DateOnly _mes = MesAnterior();
    private ArnesPilotoOutbound _arnes = null!;
    private Guid _operadorA, _operadorB, _empresaX, _empresaY, _empresaSoloInbound, _empresaTerminada;

    public async Task InitializeAsync()
    {
        _arnes = await ArnesPilotoOutbound.CrearAsync();

        var tenantActual = new TenantPorAmbito();
        await using var propietario = ComoPropietario(tenantActual);
        var a = new Tenant("Operador A");
        var b = new Tenant("Operador B");
        var x = new Tenant("Empresa X");
        var y = new Tenant("Empresa Y");
        var z = new Tenant("Empresa solo con Inbound");
        var t = new Tenant("Empresa con la gestión terminada");
        propietario.Tenants.AddRange(a, b, x, y, z, t);
        await propietario.SaveChangesAsync();
        (_operadorA, _operadorB, _empresaX, _empresaY, _empresaSoloInbound, _empresaTerminada) = (a.Id, b.Id, x.Id, y.Id, z.Id, t.Id);

        var desde = DiaDeNegocio.InicioEnUtc(_mes.AddDays(-3));
        using (AmbitoTenantExplicito.Establecer(_operadorA))
        {
            Sembrar(_empresaX, _operadorA, ServicioCae.Outbound);
            Sembrar(_empresaSoloInbound, _operadorA, ServicioCae.Inbound);
            Sembrar(_empresaTerminada, _operadorA, ServicioCae.Outbound)
                .Cerrar(MotivoCierreAsignacion.Revocada, DiaDeNegocio.InicioEnUtc(_mes.AddDays(14)));
        }
        using (AmbitoTenantExplicito.Establecer(_operadorB))
            Sembrar(_empresaY, _operadorB, ServicioCae.Outbound);
        await propietario.SaveChangesAsync();

        AsignacionOperacion Sembrar(Guid beneficiario, Guid operador, ServicioCae servicio)
        {
            var operacion = AsignacionOperacion.Externa(beneficiario, operador, servicio, AmbitoAsignacion.Universal, desde, null, desde);
            OperacionExternaAmparada.Agregar(propietario, operacion);
            return operacion;
        }
    }

    public async Task DisposeAsync() => await _arnes.DisposeAsync();

    [Fact]
    public async Task El_cierre_guarda_una_liquidacion_por_cada_Empresa_gestionada_en_Outbound_incluida_la_que_termino_a_mitad_de_mes()
    {
        await ProcesarAsync(TimeProvider.System);
        await ProcesarAsync(TimeProvider.System);

        var delOperadorA = await LeerAsync(_operadorA);
        delOperadorA.Select(l => (l.PropietarioTenantId, l.Numero, l.MesCompleto)).Should().BeEquivalentTo(
            [(_empresaX, 1, true), (_empresaTerminada, 1, false)],
            "la gestión que terminó el día 15 se liquida por su tramo, la de solo Inbound no se liquida y otra pasada no repite ninguna");
        delOperadorA.Should().OnlyContain(l => l.TenantId == _operadorA);
        (await LeerAsync(_operadorB)).Select(l => l.PropietarioTenantId).Should().Equal(_empresaY);
    }

    [Fact]
    public async Task Un_mes_que_ya_estaba_cerrado_sin_liquidacion_la_recibe_en_la_siguiente_pasada()
    {
        await ProcesarAsync(TimeProvider.System);
        await using (var propietario = ComoPropietario(new TenantPorAmbito()))
            await propietario.Database.ExecuteSqlRawAsync("""DELETE FROM "LiquidacionesMensualesOperadorCae";""");
        (await LeerAsync(_operadorA)).Should().BeEmpty("control del borrado");

        await ProcesarAsync(TimeProvider.System);

        var liquidacion = (await LeerAsync(_operadorA)).Single(l => l.PropietarioTenantId == _empresaX);
        liquidacion.Numero.Should().Be(1);
        liquidacion.ValoradaEnUtc.Should().Be((await LeerCierreAsync(_empresaX)).CerradoEnUtc, "se valora con las tarifas del cierre, no con las de hoy");
    }

    [Fact]
    public async Task Volver_a_cerrar_el_mes_da_otra_liquidacion_con_la_gestion_en_vigor_y_no_cambia_la_de_una_terminada()
    {
        await ProcesarAsync(TimeProvider.System);
        var primera = (await LeerAsync(_operadorA)).Single(l => l.PropietarioTenantId == _empresaX);
        foreach (var empresa in new[] { _empresaX, _empresaTerminada })
            await _arnes.EnTenantAsync(empresa, async (db, _) =>
            {
                (await db.CierresMensualesTenantBeneficiario.SingleAsync(c => c.Anyo == _mes.Year && c.Mes == _mes.Month))
                    .Reabrir("Corrección del mes", DateTime.UtcNow);
                return await db.SaveChangesAsync();
            });

        await ProcesarAsync(new RelojFijo(DiaDeNegocio.InicioEnUtc(_mes.AddMonths(2)).AddHours(1)));

        var delMes = (await LeerAsync(_operadorA)).Where(l => l.Anyo == _mes.Year && l.Mes == _mes.Month).ToList();
        delMes.Select(l => (l.PropietarioTenantId, l.Numero)).Should().BeEquivalentTo(
            [(_empresaX, 1), (_empresaX, 2), (_empresaTerminada, 1)]);
        delMes.Single(l => l.Id == primera.Id).ValoradaEnUtc.Should().Be(primera.ValoradaEnUtc, "la primera se conserva como se entregó");
    }

    [Fact]
    public async Task Solo_la_lee_el_Tenant_de_su_Operador_y_nadie_la_cambia_ni_la_borra()
    {
        await ProcesarAsync(TimeProvider.System);

        await using (var propia = await AbrirComoRuntimeAsync(_operadorA))
        {
            (await ContarAsync(propia)).Should().Be(2, "control positivo de la RLS");
            (await EjecutarAsync(propia, """UPDATE "LiquidacionesMensualesOperadorCae" SET "Gestiones" = 99;""")).Should().Be(PermisoDenegado);
            (await EjecutarAsync(propia, """DELETE FROM "LiquidacionesMensualesOperadorCae";""")).Should().Be(PermisoDenegado);
        }

        foreach (var (tenant, visibles) in new[] { (_operadorB, 1L), (_empresaX, 0L), (_empresaTerminada, 0L) })
        {
            await using var ajena = await AbrirComoRuntimeAsync(tenant);
            (await ContarAsync(ajena)).Should().Be(visibles, "cada Tenant ve solo las liquidaciones que son suyas como Operador CAE");
        }

        await using var soporte = new NpgsqlConnection(_arnes.CadenaPropietario);
        await soporte.OpenAsync();
        (await EjecutarAsync(soporte, "SET ROLE cae_app_soporte;")).Should().BeNull();
        await ContextoRlsDePruebas.FijarAsync(soporte, tenantId: _operadorA, usuarioId: Guid.NewGuid());
        (await EjecutarAsync(soporte, """SELECT count(*) FROM "LiquidacionesMensualesOperadorCae";""")).Should().Be(PermisoDenegado);
    }

    private Task ProcesarAsync(TimeProvider reloj) =>
        new CierreMensualCuadroDireccionHostedService(
            _arnes.FabricaDeAmbitos, new LiderSiempre(), reloj, NullLogger<CierreMensualCuadroDireccionHostedService>.Instance)
            .ProcesarAsync(CancellationToken.None);

    private Task<List<LiquidacionMensualOperadorCae>> LeerAsync(Guid operador) =>
        _arnes.EnTenantAsync(operador, (db, _) => db.LiquidacionesMensualesOperadorCae.AsNoTracking().ToListAsync());

    private Task<CierreMensualTenantBeneficiario> LeerCierreAsync(Guid empresa) =>
        _arnes.EnTenantAsync(empresa, (db, _) => db.CierresMensualesTenantBeneficiario.AsNoTracking()
            .SingleAsync(c => c.Anyo == _mes.Year && c.Mes == _mes.Month));

    private CaeManagerDbContext ComoPropietario(ITenantActual tenantActual) =>
        new(new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_arnes.CadenaPropietario, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(tenantActual))
            .Options, new EphemeralDataProtectionProvider(), tenantActual);

    private async Task<NpgsqlConnection> AbrirComoRuntimeAsync(Guid tenant)
    {
        var conexion = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(_arnes.CadenaPropietario));
        await conexion.OpenAsync();
        await ContextoRlsDePruebas.FijarAsync(conexion, tenantId: tenant, usuarioId: Guid.NewGuid());
        return conexion;
    }

    private static async Task<long> ContarAsync(NpgsqlConnection conexion)
    {
        await using var consulta = conexion.CreateCommand();
        consulta.CommandText = """SELECT count(*) FROM "LiquidacionesMensualesOperadorCae";""";
        return (long)(await consulta.ExecuteScalarAsync())!;
    }

    /// <summary>Ejecuta una sentencia; devuelve el SqlState del error o null si entra.</summary>
    private static async Task<string?> EjecutarAsync(NpgsqlConnection conexion, string sql)
    {
        await using var comando = conexion.CreateCommand();
        comando.CommandText = sql;
        return await Record.ExceptionAsync(() => comando.ExecuteNonQueryAsync()) switch
        {
            null => null,
            PostgresException e => e.SqlState,
            var otra => throw otra,
        };
    }

    private static DateOnly MesAnterior()
    {
        var hoy = DiaDeNegocio.De(DateTime.UtcNow);
        return new DateOnly(hoy.Year, hoy.Month, 1).AddMonths(-1);
    }

    private sealed class RelojFijo(DateTime instanteUtc) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(DateTime.SpecifyKind(instanteUtc, DateTimeKind.Utc));
    }

    private sealed class LiderSiempre : CaeManager.Infrastructure.Coordinacion.IEleccionLiderService
    {
        public async Task<bool> IntentarEjecutarComoLiderAsync(string clave, Func<CancellationToken, Task> trabajo, CancellationToken cancellationToken)
        {
            await trabajo(cancellationToken);
            return true;
        }
    }

    private sealed class TenantPorAmbito : ITenantActual
    {
        public Guid? TenantId => AmbitoTenantExplicito.TenantIdActual;
    }
}
