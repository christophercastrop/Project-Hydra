using CaeManager.Application.Common;
using CaeManager.Application.Configuracion;
using CaeManager.Application.Retencion;
using CaeManager.Domain.Common;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Retencion;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Configuracion;
using CaeManager.Infrastructure.Coordinacion;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using CaeManager.Infrastructure.Retencion;
using CaeManager.IntegrationTests.Arranque;
using CaeManager.IntegrationTests.Operaciones;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace CaeManager.IntegrationTests.Retencion;

public class BarridoRetencionBajoRuntimeTests
{
    [Fact]
    public async Task El_segundo_cambio_de_plazo_espera_y_lee_el_general_ya_confirmado()
    {
        await using var arnes = await ArnesDeArranqueRuntime.CrearAsync(false);
        var lote = await SembrarAsync(arnes.Servicios, 4);
        using var ambito = AmbitoTenantExplicito.Establecer(lote.TenantId);
        await using var primerAmbito = arnes.Servicios.CreateAsyncScope();
        await using var segundoAmbito = arnes.Servicios.CreateAsyncScope();
        var primero = primerAmbito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var segundo = segundoAmbito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        using var tope = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        Task<Result>? espera = null;
        int? observado = null;

        var cambio = await new TransaccionDeComando(primero).EjecutarConcesionAsync(async ct =>
        {
            (await new BloqueoPlazosConservacion(primero).BloquearYLeerGeneralAsync(lote.TenantId, ct))
                .Should().Be(4);
            var parametros = await primero.ParametrosSistema.SingleAsync(ct);
            parametros.FijarPlazoRetencionDocumentos(2);
            await primero.SaveChangesAsync(ct);
            var pid = ((NpgsqlConnection)primero.Database.GetDbConnection()).ProcessID;
            espera = new TransaccionDeComando(segundo).EjecutarConcesionAsync(async token =>
            {
                observado = await new BloqueoPlazosConservacion(segundo).BloquearYLeerGeneralAsync(lote.TenantId, token);
                return Result.Exito();
            }, tope.Token);
            await EsperaDeBloqueoEnPostgres.BloqueadaPorAsync(arnes.CadenaPropietario, pid, espera,
                "el cambio de herencia debe esperar al del plazo general del Tenant propietario");
            return Result.Exito();
        }, tope.Token);

        cambio.EsExitoso.Should().BeTrue();
        (await espera!).EsExitoso.Should().BeTrue();
        observado.Should().Be(2);
    }

    [Fact]
    public async Task El_barrido_aplica_el_plazo_de_cada_Tenant_propietario_y_conserva_los_documentos_propuestos()
    {
        await using var arnes = await ArnesDeArranqueRuntime.CrearAsync(false, serviciosAdicionales: servicios =>
        {
            servicios.AddSingleton(Options.Create(new RetencionDatosOptions { Activa = true, AniosRetencionTrabajadores = null }));
            servicios.AddScoped<IRegistroAutomatizacionesService>(sp =>
            {
                var db = sp.GetRequiredService<CaeManagerDbContext>();
                return new RegistroAutomatizacionesService(new EstadoAutomatizacionRepository(db), db);
            });
            servicios.AddScoped(sp =>
            {
                var db = sp.GetRequiredService<CaeManagerDbContext>();
                return new DeteccionPurgaService(db, db, db, db, db, db, new SolicitudPurgaRepository(db),
                    sp.GetRequiredService<IOptions<RetencionDatosOptions>>(), sp.GetRequiredService<ITenantActual>(), db);
            });
        });
        var a = await SembrarAsync(arnes.Servicios, 2);
        var b = await SembrarAsync(arnes.Servicios, 4);

        var lider = new LiderDeUnCiclo();
        using var barrido = new RetencionHostedService(arnes.Servicios.GetRequiredService<IServiceScopeFactory>(),
            lider, NullLogger<RetencionHostedService>.Instance);
        await barrido.StartAsync(CancellationToken.None);
        try
        {
            await lider.CicloTerminado.Task.WaitAsync(TimeSpan.FromMinutes(1));
        }
        finally
        {
            await barrido.StopAsync(CancellationToken.None);
        }

        await ComprobarAsync(arnes.Servicios, a, [a.Reciente, a.Antiguo]);
        await ComprobarAsync(arnes.Servicios, b, [b.Antiguo]);
    }

    private sealed record Lote(Guid TenantId, Guid Reciente, Guid Antiguo);

    private static async Task<Lote> SembrarAsync(IServiceProvider servicios, int plazo)
    {
        var tenant = new Tenant($"Tenant propietario con plazo de {plazo} años");
        using var ambito = AmbitoTenantExplicito.Establecer(tenant.Id);
        await using var scope = servicios.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var parametros = new ParametroSistema(30, 15);
        parametros.FijarPlazoRetencionDocumentos(plazo);
        var empresa = new Empresa("Empresa de prueba");
        var tipo = new TipoDocumento("Certificado", 12, true, 1, AmbitoAplicacion.Empresa, RequisitoDocumental.Si);
        db.AddRange(tenant, parametros, empresa, tipo);
        await db.SaveChangesAsync();

        var hoy = DiaDeNegocio.Hoy();
        // Ambos plazos se distinguen del predeterminado de cinco años.
        Documento Vencido(int meses) => Documento.DeEmpresa(empresa.Id, tipo.Id, hoy.AddYears(-8),
            VigenciaDocumento.VenceEl(hoy.AddMonths(-meses)), $"{tenant.Id:N}/{meses}.pdf");
        var reciente = Vencido(36);
        var antiguo = Vencido(54);
        db.Documentos.AddRange(reciente, antiguo);
        await db.SaveChangesAsync();
        return new(tenant.Id, reciente.Id, antiguo.Id);
    }

    private static async Task ComprobarAsync(IServiceProvider servicios, Lote lote, Guid[] esperados)
    {
        using var ambito = AmbitoTenantExplicito.Establecer(lote.TenantId);
        await using var scope = servicios.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var solicitud = await db.SolicitudesPurga.SingleAsync();
        solicitud.TenantId.Should().Be(lote.TenantId);
        solicitud.Estado.Should().Be(EstadoSolicitudPurga.PendienteDeRevision);
        solicitud.TipoDato.Should().Be(TipoDatoPurgable.Documentos);
        solicitud.RegistrosAfectados.Should().Be(esperados.Length);
        var propuestas = await db.DocumentosPropuestosPurga.ToListAsync();
        propuestas.Select(p => p.DocumentoId).Should().BeEquivalentTo(esperados);
        propuestas.Should().OnlyContain(p => p.TenantId == lote.TenantId && p.SolicitudPurgaId == solicitud.Id);

        var ejecucion = await db.EstadosAutomatizacion.SingleAsync(e => e.TrabajoId == CatalogoAutomatizaciones.BarridoRetencionDatos);
        ejecucion.TenantId.Should().Be(lote.TenantId);
        ejecucion.UltimaEjecucionUtc.Should().NotBeNull();
        ejecucion.UltimoResultadoExitoso.Should().BeTrue();
        ejecucion.UltimosElementosAfectados.Should().Be(1, "el barrido registra el número de solicitudes creadas");

        var documentos = await db.Documentos.ToListAsync();
        documentos.Select(d => d.Id).Should().BeEquivalentTo(new[] { lote.Reciente, lote.Antiguo });
        documentos.Should().OnlyContain(d => d.TenantId == lote.TenantId && d.AnonimizadoEnUtc == null);
        documentos.Single(d => d.Id == lote.Reciente).ArchivoUrl.Should().Be($"{lote.TenantId:N}/36.pdf");
        documentos.Single(d => d.Id == lote.Antiguo).ArchivoUrl.Should().Be($"{lote.TenantId:N}/54.pdf");
    }

    private sealed class LiderDeUnCiclo : IEleccionLiderService
    {
        public TaskCompletionSource CicloTerminado { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<bool> IntentarEjecutarComoLiderAsync(
            string clave, Func<CancellationToken, Task> trabajo, CancellationToken cancellationToken)
        {
            try
            {
                await trabajo(cancellationToken);
                CicloTerminado.TrySetResult();
                return true;
            }
            catch (Exception error)
            {
                CicloTerminado.TrySetException(error);
                throw;
            }
        }
    }
}
