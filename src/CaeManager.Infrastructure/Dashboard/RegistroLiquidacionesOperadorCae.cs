using CaeManager.Application.Common;
using CaeManager.Application.Dashboard;
using CaeManager.Application.Dashboard.TarifasOperadorCae;
using CaeManager.Application.Operaciones;
using CaeManager.Application.Tenants;
using CaeManager.Domain.Common;
using CaeManager.Domain.Dashboard;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CaeManager.Infrastructure.Dashboard;

/// <summary>
/// Guarda la <see cref="LiquidacionMensualOperadorCae"/> de cada Operador CAE externo que gestionó un Tenant beneficiario en un
/// mes ya cerrado. La única autoridad para entregarle esas cifras es su Asignación de Operación externa de Outbound
/// (<see cref="AutorizacionTarifasOperadorCae.VigenciasLiquidablesPorOperadorAsync"/>).
///
/// <para>
/// Un ámbito y un DbContext por paso: las vigencias y la medición se leen en el Tenant beneficiario, y las tarifas y lo ya
/// guardado, en el del Operador, donde se escribe. Ninguna consulta mezcla los dos. Busca lo que falta comparando cierres con
/// liquidaciones guardadas, no lo recién cerrado: si una pasada se corta, la siguiente lo completa.
/// </para>
/// </summary>
internal sealed class RegistroLiquidacionesOperadorCae(IServiceScopeFactory scopes, TimeProvider reloj, ILogger logger)
{
    private sealed record DelOperador(
        IReadOnlyList<TarifaOperadorCaeDto> Tarifas, ILookup<(int Anyo, int Mes), (int Numero, DateTime ValoradaEnUtc)> Guardadas);

    public async Task<IReadOnlyList<Exception>> ProcesarAsync(CancellationToken ct)
    {
        List<(Guid Id, string Nombre)> tenants;
        using (var scope = scopes.CreateScope())
            tenants = (await scope.ServiceProvider.GetRequiredService<ITenantsQueryContext>().Tenants
                .Select(t => new { t.Id, t.Nombre }).ToListAsync(ct)).Select(t => (t.Id, t.Nombre)).ToList();

        List<Exception> errores = [];
        foreach (var (beneficiario, nombre) in tenants)
        {
            await IntentarAsync(beneficiario, null, async () =>
            {
                foreach (var gestion in await LeerVigenciasAsync(beneficiario, ct))
                    await IntentarAsync(beneficiario, gestion.Key, async () =>
                    {
                        var delOperador = await LeerOperadorAsync(gestion.Key, beneficiario, ct);
                        var liquidaciones = await MedirAsync(beneficiario, nombre, gestion.ToList(), delOperador, ct);
                        await GuardarAsync(gestion.Key, liquidaciones, ct);
                    });
            });
        }

        return errores;

        async Task IntentarAsync(Guid beneficiario, Guid? operador, Func<Task> paso)
        {
            try
            {
                await paso();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                errores.Add(ex);
                logger.LogError("No se pudo guardar la liquidación del Tenant beneficiario {TenantId} para el Operador CAE {OperadorTenantId}. {Diagnostico}",
                    beneficiario, operador, DiagnosticoExcepcion.Describir(ex));
            }
        }
    }

    private async Task<ILookup<Guid, VigenciaAsignacionOperacion>> LeerVigenciasAsync(Guid beneficiario, CancellationToken ct)
    {
        using var ambito = AmbitoTenantExplicito.Establecer(beneficiario);
        using var scope = scopes.CreateScope();
        return await AutorizacionTarifasOperadorCae.VigenciasLiquidablesPorOperadorAsync(
            scope.ServiceProvider.GetRequiredService<IOperacionesQueryContext>(), beneficiario, reloj.GetUtcNow().UtcDateTime, ct);
    }

    private async Task<DelOperador> LeerOperadorAsync(Guid operador, Guid beneficiario, CancellationToken ct)
    {
        using var ambito = AmbitoTenantExplicito.Establecer(operador);
        using var scope = scopes.CreateScope();
        var tarifas = await ObtenerTarifasOperadorCaeQueryHandler.LeerAsync(
            scope.ServiceProvider.GetRequiredService<ITarifasOperadorCaeContext>(), operador, ct);
        var guardadas = await scope.ServiceProvider.GetRequiredService<CaeManagerDbContext>().LiquidacionesMensualesOperadorCae
            .Where(l => l.PropietarioTenantId == beneficiario)
            .Select(l => new { l.Anyo, l.Mes, l.Numero, l.ValoradaEnUtc }).ToListAsync(ct);
        return new DelOperador(tarifas, guardadas.ToLookup(l => (l.Anyo, l.Mes), l => (l.Numero, l.ValoradaEnUtc)));
    }

    private async Task<IReadOnlyList<LiquidacionMensualOperadorCae>> MedirAsync(
        Guid beneficiario, string nombre, IReadOnlyList<VigenciaAsignacionOperacion> vigencias, DelOperador delOperador, CancellationToken ct)
    {
        using var ambito = AmbitoTenantExplicito.Establecer(beneficiario);
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var recuento = scope.ServiceProvider.GetRequiredService<IRecuentoLiquidableOperadorCae>();
        var cierres = await db.CierresMensualesTenantBeneficiario.AsNoTracking()
            .Where(c => c.ReabiertoEnUtc == null)
            .Select(c => new { c.Id, c.Anyo, c.Mes, c.CerradoEnUtc }).ToListAsync(ct);

        List<LiquidacionMensualOperadorCae> liquidaciones = [];
        foreach (var cierre in cierres.OrderBy(c => (c.Anyo, c.Mes)))
        {
            var primerDia = new DateOnly(cierre.Anyo, cierre.Mes, 1);
            var (inicioUtc, finUtc) = (DiaDeNegocio.InicioEnUtc(primerDia), DiaDeNegocio.InicioEnUtc(primerDia.AddMonths(1)));
            var tramos = ValoracionOperadorCae.TramosEnElMes(vigencias, inicioUtc, finUtc);
            if (tramos.Count == 0
                || ValoracionOperadorCae.NumeroDeLiquidacionPendiente(
                    [.. delOperador.Guardadas[(cierre.Anyo, cierre.Mes)]], cierre.CerradoEnUtc, vigencias) is not { } numero)
                continue;
            var cerrado = await db.CierresMensualesTenantBeneficiario.AsNoTracking().SingleAsync(c => c.Id == cierre.Id, ct);
            var foto = FotoCierreMensual.Leer(cerrado.FotoJson);
            // Como la serie del Cuadro de dirección: con el mes entero vale la foto; si la gestión empezó o terminó dentro, se recuenta.
            var mesCompleto = ValoracionOperadorCae.CubreElMes(tramos, inicioUtc, finUtc);
            if (!mesCompleto)
            {
                var unidades = await recuento.ContarEnTramosAsync([.. tramos.Select(t => (t.DesdeUtc, t.HastaUtc))], finUtc, ct);
                foto = foto.AcotadaA(new UnidadesOperadorCae(unidades.AltasCentros, unidades.ObrasNuevas, unidades.VisitasTrabajadorExtranjero));
            }

            ConceptoLiquidadoOperadorCae Concepto(ConceptoTarifaOperadorCae concepto)
            {
                var unidades = foto.UnidadesDe(concepto);
                return ValoracionOperadorCae.VigenteEn(delOperador.Tarifas, beneficiario, concepto, cerrado.CerradoEnUtc) is { } tarifa
                    ? ConceptoLiquidadoOperadorCae.ConTarifa(unidades, tarifa.PrecioUnitario, tarifa.MonedaIso, tarifa.Activa)
                    : ConceptoLiquidadoOperadorCae.SinTarifa(unidades);
            }

            liquidaciones.Add(LiquidacionMensualOperadorCae.Registrar(
                beneficiario, nombre, cierre.Anyo, cierre.Mes, numero,
                Concepto(ConceptoTarifaOperadorCae.VisitaTrabajadorExtranjero), Concepto(ConceptoTarifaOperadorCae.CentroNuevo),
                Concepto(ConceptoTarifaOperadorCae.ObraNueva), foto.GestionesCompletadas(),
                mesCompleto, cerrado.Estimado, cerrado.CerradoEnUtc,
                reloj.GetUtcNow().UtcDateTime));
        }

        return liquidaciones;
    }

    private async Task GuardarAsync(Guid operador, IReadOnlyList<LiquidacionMensualOperadorCae> liquidaciones, CancellationToken ct)
    {
        if (liquidaciones.Count == 0)
            return;
        using var ambito = AmbitoTenantExplicito.Establecer(operador);
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        db.LiquidacionesMensualesOperadorCae.AddRange(liquidaciones);
        await db.SaveChangesAsync(ct);
    }
}
