using System.Text.Json;
using CaeManager.Application.Asignaciones;
using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Dashboard;
using CaeManager.Application.Dashboard.Queries;
using CaeManager.Application.Empresas;
using CaeManager.Application.Incidencias.Commands.CrearIncidencia;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Dashboard;
using CaeManager.Domain.Incidencias;
using CaeManager.Infrastructure.Dashboard;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Seed;
using CaeManager.IntegrationTests.Arranque;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.IntegrationTests.Dashboard;

public class CierresMensualesAislamientoTests
{
    [Fact]
    public async Task Rls_solo_permite_leer_y_reabrir_el_cierre_del_Tenant_propietario()
    {
        await using var arnes = await ArnesDeArranqueRuntime.CrearAsync(datosDePruebaActivos: false);
        var tenantA = new Tenant("Operación A");
        var tenantB = new Tenant("Operación B");
        var tenantActual = new TenantPorAmbito();
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(arnes.CadenaPropietario, p => p.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(tenantActual)).Options;
        await using (var propietario = new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), tenantActual))
        {
            propietario.Tenants.AddRange(tenantA, tenantB);
            await propietario.SaveChangesAsync();
            foreach (var tenant in new[] { tenantA, tenantB })
            {
                using var ambito = AmbitoTenantExplicito.Establecer(tenant.Id);
                propietario.CierresMensualesTenantBeneficiario.Add(CierreMensualTenantBeneficiario.Crear(2026, 9, "{}", false, DateTime.UtcNow));
                await propietario.SaveChangesAsync();
            }
        }
        using (AmbitoTenantExplicito.Establecer(tenantA.Id))
        using (var scope = arnes.Servicios.CreateScope())
        {
            var runtime = scope.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
            var visibles = await runtime.CierresMensualesTenantBeneficiario.IgnoreQueryFilters().ToListAsync();
            visibles.Should().ContainSingle().Which.TenantId.Should().Be(tenantA.Id);
            (await runtime.CierresMensualesTenantBeneficiario.AnyAsync(c => c.TenantId == tenantB.Id)).Should().BeFalse();
            visibles[0].Reabrir("Corrección del mes", DateTime.UtcNow);
            await runtime.SaveChangesAsync();
        }
        using (AmbitoTenantExplicito.Establecer(tenantB.Id))
        using (var scope = arnes.Servicios.CreateScope())
        {
            var runtime = scope.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
            var cierre = await runtime.CierresMensualesTenantBeneficiario.SingleAsync();
            cierre.TenantId.Should().Be(tenantB.Id);
            cierre.ReabiertoEnUtc.Should().BeNull();
        }
    }

    [Fact]
    public async Task El_servicio_cierra_el_mes_anterior_una_vez()
    {
        // Composición real (AddApplication + AddInfrastructure): el cierre resuelve la medición de Application.
        await using var arnes = await ArnesPilotoOutbound.CrearAsync();
        var tenant = await PrimerTenantAsync(arnes);
        var instante = DateTime.UtcNow;
        var servicio = CrearServicio(arnes, new RelojFijo(instante));
        await servicio.ProcesarAsync(CancellationToken.None);
        await servicio.ProcesarAsync(CancellationToken.None);

        var ahora = DiaDeNegocio.De(instante);
        var mesAnterior = new DateOnly(ahora.Year, ahora.Month, 1).AddMonths(-1);
        var cierre = await LeerCierreAsync(arnes, tenant, mesAnterior);
        cierre.TenantId.Should().Be(tenant.Id);
        cierre.Estimado.Should().Be(new MesCuadroDireccion(mesAnterior.Year, mesAnterior.Month).CierreEsEstimado);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task El_cierre_espera_la_confirmacion_del_alta_o_la_baja_antes_de_medir(bool baja)
    {
        await using var arnes = await ArnesPilotoOutbound.CrearAsync();
        await arnes.SembrarAsync(ArnesPilotoOutbound.Configurar(ArnesPilotoOutbound.FechaDemostracion()));
        var id = await arnes.TenantIdAsync(CatalogoPilotoOutbound.NombreTenantA);
        using var lectura = arnes.Servicios.CreateScope();
        var tenant = await lectura.ServiceProvider.GetRequiredService<CaeManager.Application.Tenants.ITenantsQueryContext>()
            .Tenants.SingleAsync(t => t.Id == id);
        var mes = MesDelTenant().AddMonths(1);
        if (mes < new DateOnly(2027, 1, 1)) mes = new DateOnly(2027, 1, 1);
        var fin = DiaDeNegocio.InicioEnUtc(mes.AddMonths(1));
        // El único cierre pendiente cuando llegue el escritor debe ser el del mes de la prueba.
        await CrearServicio(arnes, new RelojFijo(DiaDeNegocio.InicioEnUtc(mes))).ProcesarAsync(CancellationToken.None);
        var servicio = CrearServicio(arnes, new RelojFijo(fin.AddSeconds(1)));
        const string nombre = "Planta pendiente al cierre";
        var pendiente = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var limite = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        async Task EscribirAsync()
        {
            using var actor = AmbitoActorAuditoria.EstablecerSistema();
            using var ambito = AmbitoTenantExplicito.Establecer(id);
            using var scope = arnes.Servicios.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
            var modelo = await db.Centros.FirstAsync(limite.Token);
            var centro = new Centro(modelo.ClienteId, modelo.EmpresaId, nombre);
            var alta = fin.AddMinutes(-5);
            db.Entry(centro).Property(c => c.CreadoEnUtc).CurrentValue = alta;

            void Auditar(DateTime fecha, object datos, string? antes = null)
            {
                var registro = new RegistroAuditoria("Centro", centro.Id, antes is null ? "Creado" : "Modificado",
                    antes, JsonSerializer.Serialize(datos), null, TipoActorAuditoria.Sistema);
                db.Entry(registro).Property(r => r.FechaUtc).CurrentValue = fecha;
                db.RegistrosAuditoria.Add(registro);
            }

            if (baja)
            {
                db.Centros.Add(centro);
                Auditar(alta, new { CreadoEnUtc = alta });
                await db.SaveChangesAsync(limite.Token);
            }

            async Task<Result> GuardarAsync(CancellationToken ct)
            {
                if (baja)
                {
                    centro.MarcarComoEliminado(Guid.NewGuid());
                    db.Entry(centro).Property(c => c.EliminadoEnUtc).CurrentValue = fin.AddSeconds(-2);
                    Auditar(fin.AddSeconds(2), new { centro.EliminadoEnUtc }, "{}");
                }
                else
                {
                    db.Centros.Add(centro);
                }
                await db.SaveChangesAsync(ct);
                pendiente.TrySetResult();
                // Solo confirmar cuando PostgreSQL vea al cierre esperando a esta conexión.
                while (!await db.Database.SqlQuery<bool>($"""
                    SELECT EXISTS (SELECT 1 FROM pg_locks l
                        WHERE l.locktype = 'advisory' AND NOT l.granted
                        AND pg_backend_pid() = ANY(pg_blocking_pids(l.pid))) AS "Value"
                    """).SingleAsync(ct))
                    await Task.Delay(20, ct);
                return Result.Exito();
            }

            var resultado = baja
                ? await scope.ServiceProvider.GetRequiredService<ISerializacionAsignaciones>().EjecutarConRecuperacionAsync(GuardarAsync, limite.Token)
                : await scope.ServiceProvider.GetRequiredService<ILimiteEmpresaPropia>().SerializarConRecuperacionAsync(GuardarAsync, limite.Token);
            resultado.EsExitoso.Should().BeTrue();
        }

        var escritura = EscribirAsync();
        if (await Task.WhenAny(pendiente.Task, escritura) == escritura)
            await escritura;
        await Task.WhenAll(escritura, servicio.ProcesarAsync(limite.Token));
        var cierre = await LeerCierreAsync(arnes, tenant, mes);
        FotoCierreMensual.Leer(cierre.FotoJson).AltasParaCobro!.Single(a => a.Nombre == nombre)
            .Motivo.Should().Be(baja ? MotivoAltaCentro.SinActividad : MotivoAltaCentro.Ordinaria);
        await servicio.ProcesarAsync(limite.Token);
        (await LeerCierreAsync(arnes, tenant, mes)).FotoJson.Should().Be(cierre.FotoJson);
    }

    [Fact]
    public async Task El_alta_de_Incidencia_espera_el_candado_del_cierre_y_relee_la_baja_antes_de_escribir()
    {
        await using var arnes = await ArnesPilotoOutbound.CrearAsync();
        await arnes.SembrarAsync(ArnesPilotoOutbound.Configurar(ArnesPilotoOutbound.FechaDemostracion()));
        var id = await arnes.TenantIdAsync(CatalogoPilotoOutbound.NombreTenantA);
        using var actor = AmbitoActorAuditoria.EstablecerSistema();
        using var ambito = AmbitoTenantExplicito.Establecer(id);
        using var baja = arnes.Servicios.CreateScope();
        using var alta = arnes.Servicios.CreateScope();
        using var limite = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var db = baja.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var modelo = await db.Centros.FirstAsync(limite.Token);
        var centro = new Centro(modelo.ClienteId, modelo.EmpresaId, "Baja mientras se registra una Incidencia");
        db.Centros.Add(centro);
        await db.SaveChangesAsync(limite.Token);
        var otro = alta.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var handler = new CrearIncidenciaCommandHandler(alta.ServiceProvider.GetRequiredService<IIncidenciaRepository>(),
            otro, otro, new AlcanceDatosServiceFalso(centroIds: [centro.Id]), otro,
            alta.ServiceProvider.GetRequiredService<ITransaccionDeComando>(), new InvalidadorAlcanceInerte());

        Task<Result<Guid>>? intento = null;
        var resultado = await baja.ServiceProvider.GetRequiredService<ISerializacionAsignaciones>()
            .EjecutarConRecuperacionAsync(async ct =>
            {
                intento = handler.Handle(new(centro.Id, null, TipoIncidencia.Accidente, GravedadIncidencia.Leve,
                    DiaDeNegocio.Hoy(), "Caída"), ct);
                while (!intento.IsCompleted && !await db.Database.SqlQuery<bool>($"""
                    SELECT EXISTS (SELECT 1 FROM pg_locks l
                        WHERE l.locktype = 'advisory' AND NOT l.granted
                        AND pg_backend_pid() = ANY(pg_blocking_pids(l.pid))) AS "Value"
                    """).SingleAsync(ct))
                    await Task.Delay(20, ct);
                centro.MarcarComoEliminado(Guid.NewGuid());
                await db.SaveChangesAsync(ct);
                return Result.Exito();
            }, limite.Token);

        resultado.EsExitoso.Should().BeTrue();
        (await intento!).Error.Codigo.Should().Be("Incidencia.CentroNoEncontrado");
        (await db.Incidencias.AnyAsync(i => i.CentroId == centro.Id, limite.Token)).Should().BeFalse();
    }

    [Fact]
    public async Task Un_mes_reabierto_este_mes_sigue_abierto_tras_otra_vuelta_aunque_en_UTC_caiga_en_el_mes_anterior()
    {
        // El mes M se cierra en la primera pasada con el reloj dentro del mes M+1; la reapertura ocurre 10 minutos
        // después de las 00:00 de Madrid del día 1 de M+1 (en UTC puede ser aún el último día de M).
        await using var arnes = await ArnesPilotoOutbound.CrearAsync();
        var tenant = await PrimerTenantAsync(arnes);
        var mes = MesDelTenant();
        var inicioSiguiente = DiaDeNegocio.InicioEnUtc(mes.AddMonths(1));
        var reabierto = await CerrarYReabrirAsync(arnes, tenant, mes, inicioSiguiente.AddMinutes(5), inicioSiguiente.AddMinutes(10));

        await CrearServicio(arnes, new RelojFijo(inicioSiguiente.AddHours(1))).ProcesarAsync(CancellationToken.None);

        var cierre = await LeerCierreAsync(arnes, tenant, mes);
        cierre.ReabiertoEnUtc.Should().Be(reabierto, "la reapertura sigue vigente hasta el próximo día 1 de Madrid");
    }

    [Fact]
    public async Task Un_mes_reabierto_el_mes_pasado_se_recierra_con_reapertura_a_las_23_30_del_ultimo_dia_de_Madrid()
    {
        await using var arnes = await ArnesPilotoOutbound.CrearAsync();
        var tenant = await PrimerTenantAsync(arnes);
        var mes = MesDelTenant();
        var inicioSiguiente = DiaDeNegocio.InicioEnUtc(mes.AddMonths(1));
        var inicioSubsiguiente = DiaDeNegocio.InicioEnUtc(mes.AddMonths(2));
        await CerrarYReabrirAsync(arnes, tenant, mes, inicioSiguiente.AddMinutes(5), inicioSubsiguiente.AddMinutes(-30));

        await CrearServicio(arnes, new RelojFijo(inicioSubsiguiente.AddHours(1))).ProcesarAsync(CancellationToken.None);

        var cierre = await LeerCierreAsync(arnes, tenant, mes);
        cierre.ReabiertoEnUtc.Should().BeNull("la reapertura es de un día de negocio anterior al día 1 del mes actual");
    }

    [Theory]
    [InlineData("2026-11-05T12:00:00Z", "2026-11-15", false)] // reabierto este mes, vuelta a mitad de mes
    [InlineData("2026-11-05T12:00:00Z", "2026-11-30", false)]
    [InlineData("2026-10-31T23:30:00Z", "2026-11-20", false)] // 00:30 del 1 de noviembre en Madrid: ya es este mes
    [InlineData("2026-10-31T22:30:00Z", "2026-11-01", true)]  // 23:30 del 31 de octubre en Madrid: mes pasado
    [InlineData("2026-09-10T12:00:00Z", "2026-11-02", true)]  // varios meses atrás
    public void ReaperturaVencida_solo_si_el_dia_de_negocio_es_anterior_al_dia_1_del_mes_actual(string reabierto, string hoy, bool esperado) =>
        CierreMensualCuadroDireccionHostedService.ReaperturaVencida(
            DateTime.Parse(reabierto, null, System.Globalization.DateTimeStyles.AdjustToUniversal), DateOnly.Parse(hoy)).Should().Be(esperado);

    [Fact]
    public void ReaperturaVencida_es_falsa_sin_reapertura() =>
        CierreMensualCuadroDireccionHostedService.ReaperturaVencida(null, new DateOnly(2026, 11, 15)).Should().BeFalse();

    // El Tenant del arnés nace ahora: el mes de su alta es el primero que la recuperación mira.
    private static DateOnly MesDelTenant()
    {
        var hoy = DiaDeNegocio.De(DateTime.UtcNow);
        return new DateOnly(hoy.Year, hoy.Month, 1);
    }

    private static CierreMensualCuadroDireccionHostedService CrearServicio(ArnesPilotoOutbound arnes, TimeProvider reloj) =>
        new(arnes.FabricaDeAmbitos, new LiderSiempre(), reloj,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<CierreMensualCuadroDireccionHostedService>.Instance);

    private static async Task<Tenant> PrimerTenantAsync(ArnesPilotoOutbound arnes)
    {
        using var scope = arnes.Servicios.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<CaeManager.Application.Tenants.ITenantsQueryContext>()
            .Tenants.OrderBy(t => t.Id).FirstAsync();
    }

    private static async Task<CierreMensualTenantBeneficiario> LeerCierreAsync(ArnesPilotoOutbound arnes, Tenant tenant, DateOnly mes)
    {
        using var ambito = AmbitoTenantExplicito.Establecer(tenant.Id);
        using var scope = arnes.Servicios.CreateScope();
        var runtime = scope.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        return await runtime.CierresMensualesTenantBeneficiario.AsNoTracking().SingleAsync(c => c.Anyo == mes.Year && c.Mes == mes.Month);
    }

    private static async Task<DateTime> CerrarYReabrirAsync(ArnesPilotoOutbound arnes, Tenant tenant, DateOnly mes, DateTime cierraEn, DateTime reabreEn)
    {
        await CrearServicio(arnes, new RelojFijo(cierraEn)).ProcesarAsync(CancellationToken.None);
        reabreEn = DateTime.SpecifyKind(reabreEn, DateTimeKind.Utc);
        using var ambito = AmbitoTenantExplicito.Establecer(tenant.Id);
        using var scope = arnes.Servicios.CreateScope();
        var runtime = scope.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var cierre = await runtime.CierresMensualesTenantBeneficiario.SingleAsync(c => c.Anyo == mes.Year && c.Mes == mes.Month);
        cierre.Reabrir("Corrección del mes", reabreEn);
        await runtime.SaveChangesAsync();
        return reabreEn;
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
