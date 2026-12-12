using System.Diagnostics;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerColaValidacionInbound;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;
using Xunit.Abstractions;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

public partial class LecturaInboundBajoRuntimeTests(ITestOutputHelper salida)
{
    [Fact]
    public async Task H5_las_consultas_de_la_cola_no_superan_la_linea_base_del_N_mas_uno()
    {
        var ids = new[] { _vigente.Id, _sinAutorizacion.Id, _caducada.Id, _sinEmpresa.Id, _revocada.Id };
        var usuario = new CurrentUserServiceFalso(_usuarioLector, Roles.GestorCae, tenantOrigenId: _lector.Id);
        var tenant = new TenantActualAmbiental { TenantId = _lector.Id };
        var consultas = new List<string>();
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena))
            .AddInterceptors(new TenantSelladoInterceptor(tenant),
                new TenantRlsConnectionInterceptor(tenant, new SinTenantSeleccionado(), usuario, BaseDatosPostgresDePruebas.FirmanteContextoRls),
                new ConcurrenciaOptimistaInterceptor())
            .LogTo((evento, _) => evento == RelationalEventId.CommandExecuted,
                datos => consultas.Add(((CommandExecutedEventData)datos).Command.CommandText));
        await using var db = new CaeManagerDbContext(opciones.Options, new EphemeralDataProtectionProvider(), tenant);

        // En los cuatro contratos sin Trabajadores asignados solo se lee el Documento de Empresa. Ya tiene veredicto.
        var tipo = new TipoDocumento("Seguro de responsabilidad civil", null, false, 1, AmbitoAplicacion.Empresa,
            sensibilidad: SensibilidadDocumental.SinDatosPersonales);
        db.TiposDocumento.Add(tipo);
        await db.SaveChangesAsync();
        foreach (var id in ids.Skip(1))
            db.EvidenciasInbound.Add(EvidenciaInbound.Registrar(
                new(id, _contratista.Id, _deEmpresa, id), tipo.Id, new(null, "Empresa contratista", "B10380194"),
                _hoy.AddMonths(-1), null, false, null,
                new($"{_lector.Id:N}/{id:N}.pdf", new string('a', 64)), _usuarioLector, DateTime.UtcNow));
        await db.SaveChangesAsync();

        IReadOnlyList<DocumentoPendienteInboundDto>? referencia = null;
        foreach (var cantidad in new[] { 1, 3, 5 })
        {
            var muestra = new ContratosDeLaMuestra(db, ids.Take(cantidad).ToArray());
            var handler = new ObtenerColaValidacionInboundQueryHandler(
                muestra, new AlcanceDatosServiceFalso(), usuario, new LectorDocumentosInboundEnBase(db),
                db, db, db, db, new AutorizacionInboundQuePermite(), db);
            var consulta = new ObtenerColaValidacionInboundQuery();
            await handler.Handle(consulta, CancellationToken.None); // Calentamiento fuera de la medida.
            var tiempos = new double[5];
            for (var i = 0; i < tiempos.Length; i++)
            {
                consultas.Clear();
                var inicio = Stopwatch.GetTimestamp();
                var cola = await handler.Handle(consulta, CancellationToken.None);
                tiempos[i] = Stopwatch.GetElapsedTime(inicio).TotalMilliseconds;

                cola.Select(d => (d.ContratoAccesoId, d.DocumentoOrigenId)).Should().BeEquivalentTo(
                    [(_vigente.Id, _deEmpresa), (_vigente.Id, _deTrabajador)]);
                referencia ??= cola;
                cola.Should().BeEquivalentTo(referencia);
                // shortcut: la cota es la linea base actual del N+1 de H-5 (cinco consultas fijas y dos lecturas por contrato);
                // se baja al cerrar H-5. Falla si el recuento sube, pero no si baja: una mejora legitima no rompe el test.
                consultas.Count(sql => sql.Contains("app_inbound_autorizacion_del_contrato")).Should().BeLessThanOrEqualTo(cantidad);
                consultas.Count(sql => sql.Contains("app_inbound_documentos_autorizados")).Should().BeLessThanOrEqualTo(cantidad);
                // Cordura: sin esta cota inferior el test pasaria en vacio si el LogTo dejara de capturar consultas.
                consultas.Count(sql => sql.Contains("app_inbound_documentos_autorizados")).Should().BeGreaterThan(0);
                consultas.Count.Should().BeLessThanOrEqualTo(5 + 2 * cantidad);
            }
            salida.WriteLine($"H-5 con {cantidad} contratos y dos pendientes, {consultas.Count} consultas EF.");
            salida.WriteLine($"Mediana de cinco ejecuciones con {cantidad} contratos, {tiempos.Order().ElementAt(2):F2} ms.");
        }
    }

    // Solo acota los datos de entrada. La consulta conserva los filtros de EF y el lector entre Tenants.
    private sealed class ContratosDeLaMuestra(IContratosAccesoQueryContext contexto, Guid[] ids) : IContratosAccesoQueryContext
    {
        public IQueryable<ContratoAcceso> ContratosAcceso => contexto.ContratosAcceso.Where(c => ids.Contains(c.Id));
        public IQueryable<Guid> CentrosVigentes => contexto.CentrosVigentes;
        public IQueryable<ActividadContrato> ActividadesContrato => contexto.ActividadesContrato;
        public IQueryable<RiesgoContrato> RiesgosContrato => contexto.RiesgosContrato;
        public Task<IReadOnlyList<AsignacionIndividualConfirmada>> ListarAsignacionesConfirmadasAsync(
            Guid tenantTecId, Guid? centroId, Guid? trabajadorId, CancellationToken cancellationToken) =>
            contexto.ListarAsignacionesConfirmadasAsync(tenantTecId, centroId, trabajadorId, cancellationToken);
        public Task<T> EnInstantaneaDeLecturaAsync<T>(Func<CancellationToken, Task<T>> lectura, CancellationToken cancellationToken = default) =>
            contexto.EnInstantaneaDeLecturaAsync(lectura, cancellationToken);
    }
}
