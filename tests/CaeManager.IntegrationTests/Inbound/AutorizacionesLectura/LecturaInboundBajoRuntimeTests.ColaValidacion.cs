using System.Diagnostics;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerColaValidacionInbound;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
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
    public async Task La_cola_conserva_los_pares_con_otra_Participacion_sin_vinculo_y_no_anticipa_el_reingreso()
    {
        Guid[] ids = [_vigente.Id, _sinAutorizacion.Id, _sinVinculo.Id];
        var cartera = new AlcanceDatosServiceFalso(clienteIds: [_vigente.ClienteEmpresarialId]);
        var antes = await ColaDeLaMuestraAsync(ids, cartera);
        // La autorización M1 ya no decide. El consentimiento permite el mismo original de Empresa en dos contratos.
        antes.Select(d => (d.ContratoAccesoId, d.DocumentoOrigenId)).Should().BeEquivalentTo(
            [(_vigente.Id, _deEmpresa), (_vigente.Id, _deTrabajador), (_sinAutorizacion.Id, _deEmpresa)]);

        await using var db = Contexto(_lector.Id, _usuarioLector);
        var otra = Empresa.CrearComoContraparte("Otra Empresa contratista", "B10380202");
        db.Empresas.Add(otra);
        await db.SaveChangesAsync();
        var contrato = await db.ContratosAcceso.Include(c => c.Participaciones).SingleAsync(c => c.Id == _vigente.Id);
        contrato.AnadirParticipacion(otra.Id, _hoy);
        await db.SaveChangesAsync();

        var despues = await ColaDeLaMuestraAsync(ids, cartera);

        despues.Select(d => (d.ContratoAccesoId, d.DocumentoOrigenId)).Should().BeEquivalentTo(
            antes.Select(d => (d.ContratoAccesoId, d.DocumentoOrigenId)));
        despues.Should().OnlyContain(d => d.EmpresaContratista == "Empresa contratista" && d.CifEmpresaContratista == "B10380194");

        contrato.RetirarParticipacion(contrato.EmpresaContratistaId, _hoy, _usuarioLector, DateTime.UtcNow);
        await db.SaveChangesAsync();
        contrato.AnadirParticipacion(contrato.EmpresaContratistaId, _hoy.AddDays(1));
        await db.SaveChangesAsync();
        var participaciones = await db.ParticipacionesContratoAcceso.AsNoTracking()
            .Where(p => p.ContratoAccesoId == contrato.Id).ToListAsync();
        participaciones.Single(p => p.EmpresaContratistaId == otra.Id).TenantContratistaId.Should().BeNull();
        participaciones.Single(p => p.FechaAlta == _hoy.AddDays(1)).TenantContratistaId.Should().Be(_contratista.Id);

        var trasRetirada = await ColaDeLaMuestraAsync(ids, cartera);
        trasRetirada.Select(d => (d.ContratoAccesoId, d.DocumentoOrigenId)).Should().BeEquivalentTo(
            [(_sinAutorizacion.Id, _deEmpresa)], "hoy solo queda vigente en el primer contrato la Participación sin vínculo");
        await using var tec = Contexto(_contratista.Id, _usuarioContratista);
        (await tec.AccesosLecturaInbound.Select(a => a.ContratoAccesoId).ToListAsync()).Should().BeEquivalentTo(
            [_vigente.Id, _sinAutorizacion.Id, _vigente.Id, _sinAutorizacion.Id, _sinAutorizacion.Id]);
    }

    [Fact]
    public async Task La_cola_respeta_la_cartera_las_Asignaciones_confirmadas_y_la_revocacion_del_consentimiento()
    {
        await using var db = Contexto(_lector.Id, _usuarioLector);
        var otroCliente = Empresa.CrearComoCliente("Otro Cliente empresarial", "B10380210", false, null, null);
        var centro = new Centro(otroCliente.Id, otroCliente.Id, "Otro Centro de Trabajo");
        db.Empresas.Add(otroCliente);
        db.Centros.Add(centro);
        await db.SaveChangesAsync();
        var ajeno = ContratoAcceso.Crear(otroCliente.Id, centro.Id, _vigente.EmpresaContratistaId, _hoy, null, null);
        ajeno.VincularTenantContratista(_contratista.Id);
        db.ContratosAcceso.Add(ajeno);
        await db.SaveChangesAsync();
        var autorizacion = await new LectorDocumentosInboundEnBase(db).AutorizacionDelContratoAsync(ajeno.Id);
        (autorizacion?.VigenteHoy).Should().BeTrue("el contrato ajeno solo queda fuera por la cartera");

        await using var tec = Contexto(_contratista.Id, _usuarioContratista);
        tec.AsignacionesTrabajadorContratoAcceso.Add(AsignacionTrabajadorContratoAcceso.Asignar(
            _lector.Id, _sinAutorizacion.Id, _sinAutorizacion.CentroId, _ana, _usuarioContratista, DateTime.UtcNow));
        await tec.SaveChangesAsync();
        Guid[] ids = [_vigente.Id, _sinAutorizacion.Id, ajeno.Id];
        var cartera = new AlcanceDatosServiceFalso(clienteIds: [_vigente.ClienteEmpresarialId]);
        var cola = await ColaDeLaMuestraAsync(ids, cartera);
        cola.Select(d => (d.ContratoAccesoId, d.DocumentoOrigenId)).Should().BeEquivalentTo(
            [(_vigente.Id, _deEmpresa), (_vigente.Id, _deTrabajador), (_sinAutorizacion.Id, _deEmpresa)],
            "la Asignación individual de Ana en el segundo contrato sigue pendiente");

        var confirmada = await tec.AsignacionesTrabajadorContratoAcceso.SingleAsync(
            a => a.ContratoAccesoId == _vigente.Id && a.TrabajadorId == _ana);
        confirmada.Retirar(_usuarioContratista, DateTime.UtcNow);
        await tec.SaveChangesAsync();
        var trasRetirada = await ColaDeLaMuestraAsync(ids, cartera);
        trasRetirada.Select(d => (d.ContratoAccesoId, d.DocumentoOrigenId)).Should().BeEquivalentTo(
            [(_vigente.Id, _deEmpresa), (_sinAutorizacion.Id, _deEmpresa)]);

        var consentimiento = await tec.ConsentimientosLecturaDocumental.SingleAsync(c => c.Id == _consentimiento);
        consentimiento.Revocar(_usuarioContratista, DateTime.UtcNow);
        await tec.SaveChangesAsync();
        (await ColaDeLaMuestraAsync(ids, cartera)).Should().BeEmpty();
        (await tec.AccesosLecturaInbound.Select(a => a.ContratoAccesoId).ToListAsync()).Should().BeEquivalentTo(
            [_vigente.Id, _sinAutorizacion.Id, _vigente.Id, _sinAutorizacion.Id],
            "ni el contrato fuera de cartera ni la lectura tras la revocación dejan traza");
    }

    private async Task<IReadOnlyList<DocumentoPendienteInboundDto>> ColaDeLaMuestraAsync(Guid[] ids, AlcanceDatosServiceFalso cartera)
    {
        var usuario = new CurrentUserServiceFalso(_usuarioLector, Roles.GestorCae, tenantOrigenId: _lector.Id);
        await using var db = Contexto(_lector.Id, usuarioActual: usuario);
        var handler = new ObtenerColaValidacionInboundQueryHandler(
            new ContratosDeLaMuestra(db, ids), cartera, usuario, new LectorDocumentosInboundEnBase(db),
            db, db, db, db, new AutorizacionInboundQuePermite(), db);
        return await handler.Handle(new ObtenerColaValidacionInboundQuery(), CancellationToken.None);
    }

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
