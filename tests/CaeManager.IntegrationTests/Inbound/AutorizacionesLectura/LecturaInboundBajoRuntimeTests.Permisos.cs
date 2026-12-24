using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AccesoFisico.Presentes;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.CoordinacionPreventiva;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.BandejaSalida;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

public partial class LecturaInboundBajoRuntimeTests
{
    private sealed class RelojPermisos(DateTime instante) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(instante);
    }

    private sealed class LineaPermisos : IRequestHandler<LineaInboundVigenteQuery, bool>
    {
        public Task<bool> Handle(LineaInboundVigenteQuery request, CancellationToken cancellationToken) => Task.FromResult(true);
    }

    private sealed class ValidacionLimitada(int lecturas) : IAutorizacionInbound
    {
        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken) =>
            Task.FromResult(capacidad != CapacidadInbound.ValidarInbound || lecturas-- > 0);
    }

    [Fact]
    public async Task Solicitud_de_permiso_exige_asignacion_confirmada_y_solo_se_retira_una_vez_en_el_Tenant_TCE()
    {
        var inicio = DiaDeNegocio.InicioEnUtc(_hoy.AddDays(2)).AddHours(9);
        var fin = inicio.AddHours(3);
        var zona = new ZonaTrabajoCentro(_vigente.CentroId, "Taller", _usuarioLector, DateTime.UtcNow);
        var catalogo = new ActividadCatalogo("soldadura-permiso", "Soldadura");
        var actividad = ActividadContrato.Anadir(_vigente.Id, catalogo, _usuarioLector);
        var tipoCurso = new TipoDocumento("Formación para el permiso", null, false, 1, AmbitoAplicacion.Trabajador,
            sensibilidad: SensibilidadDocumental.DatosPersonales);
        tipoCurso.EstablecerGrupo(GrupoTipoDocumento.FormacionPrl);
        var plantilla = PlantillaRequisitos.ParaActividad(catalogo);
        var curso = plantilla.AnadirRequisito(tipoCurso, null, new AtributosRequisito(OrigenRequisito.PropioTenant,
            ModoVigenciaRequisito.LaPoneElDocumento, null, null, true, null, DestinatarioRequisito.Todos,
            TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec));
        await using (var semilla = Contexto(_lector.Id))
        {
            semilla.AddRange(catalogo, actividad, tipoCurso);
            await semilla.SaveChangesAsync();
            semilla.Add(plantilla);
            semilla.EvidenciasInbound.Add(EvidenciaInbound.Registrar(
                new(_vigente.Id, _contratista.Id, Guid.NewGuid(), Guid.NewGuid()), tipoCurso.Id,
                new(_ana, "Ana", "12345678Z"), _hoy.AddMonths(-1), _hoy.AddMonths(1), false, null,
                new($"{_lector.Id:N}/{Guid.NewGuid():N}.pdf", new string('a', 64)), _usuarioLector, DateTime.UtcNow));
            await semilla.SaveChangesAsync();
        }
        var trabajo = new TrabajoProgramadoCentro(_vigente, _vigente.Participaciones.Single(), actividad,
            zona, inicio, fin, _usuarioLector, DateTime.UtcNow);
        await using (var plan = Contexto(_lector.Id, _usuarioLector))
        {
            plan.AddRange(zona, trabajo);
            await plan.SaveChangesAsync();
        }

        SolicitudPermisoTrabajoCentro Pedir(Guid trabajador, Guid actor) =>
            new(trabajo, trabajo.Version, _vigente, actividad, zona, trabajador,
                TipoPermisoTrabajo.EnCaliente, inicio, fin, actor, DateTime.UtcNow);
        async Task Rechaza(SolicitudPermisoTrabajoCentro solicitud, string restriccion, Guid? tenant = null, Guid? actor = null)
        {
            await using var contexto = Contexto(tenant ?? _lector.Id, actor ?? _usuarioLector);
            contexto.Add(solicitud);
            var error = await FluentActions.Awaiting(() => contexto.SaveChangesAsync()).Should().ThrowAsync<DbUpdateException>();
            error.Which.InnerException.Should().BeOfType<PostgresException>().Which.ConstraintName.Should().Be(restriccion);
        }

        await Rechaza(Pedir(_ana, _usuarioOtroLector), "CK_SolicitudPermisoTrabajo_Autor");
        await Rechaza(Pedir(Guid.NewGuid(), _usuarioLector), "CK_SolicitudPermisoTrabajo_Asignacion");
        await Rechaza(Pedir(_ana, _usuarioOtroLector), "CK_SolicitudPermisoTrabajo_Vigencia", _otroLector.Id, _usuarioOtroLector);
        // El trabajo es de pasado mañana. Si el contrato empieza mañana, cubre el trabajo, pero hoy todavía no se lee: esta misma
        // solicitud se admite más abajo, con la fecha de antes.
        const string cambiarInicio = """UPDATE public."ContratosAcceso" SET "FechaInicio" = @fecha WHERE "Id" = @id""";
        await CambiarFechaAsync(cambiarInicio, _vigente.Id, _hoy.AddDays(1));
        await Rechaza(Pedir(_ana, _usuarioLector), "CK_SolicitudPermisoTrabajo_Asignacion");
        await CambiarFechaAsync(cambiarInicio, _vigente.Id, _vigente.FechaInicio);
        using var servicios = new ServiceCollection()
            .AddSingleton<IRequestHandler<LineaInboundVigenteQuery, bool>>(new LineaPermisos()).BuildServiceProvider();
        var usuario = new CurrentUserServiceFalso(_usuarioLector, Roles.GestorCae, tenantOrigenId: _lector.Id);
        async Task<Result<Guid>> Ejecutar(OperacionPlanificacion operacion, bool visible = true, IAutorizacionInbound? puerta = null)
        {
            await using var contexto = Contexto(_lector.Id, usuarioActual: usuario, actorAuditoria: new ActorSombra(_usuarioLector));
            var cartera = new AlcanceDatosServiceFalso(clienteIds: [visible ? _vigente.ClienteEmpresarialId : Guid.NewGuid()]);
            var comando = new PlanificarCentroCommandHandler(puerta ?? new AutorizacionInboundQuePermite(),
                new MatricesConcurrenciaCentro(contexto), new PlanificacionCentro(contexto), cartera,
                new InvalidadorAlcanceInerte(), new TenantActualAmbiental { TenantId = _lector.Id }, usuario,
                new Mediator(servicios), new TransaccionDeComando(contexto), TimeProvider.System);
            return await comando.Handle(new(_vigente.CentroId, operacion), default);
        }
        var dia = DiaDeNegocio.De(inicio);
        async Task<SolicitudesPermisoTrabajoDto?> Consultar(DateOnly fecha, bool visible = true, TimeProvider? reloj = null,
            IAutorizacionInbound? puerta = null)
        {
            await using var contexto = Contexto(_lector.Id, usuarioActual: usuario);
            var cartera = new AlcanceDatosServiceFalso(clienteIds: [visible ? _vigente.ClienteEmpresarialId : Guid.NewGuid()]);
            var sucesos = new SucesosPreventivosCentro(contexto, new BandejaSalidaEventos(contexto, TimeProvider.System));
            var consulta = new ObtenerSolicitudesPermisoTrabajoQueryHandler(new PlanificacionCentro(contexto), contexto,
                cartera, puerta ?? new AutorizacionInboundQuePermite(), new Mediator(servicios), new InvalidadorAlcanceInerte(),
                new TenantActualAmbiental { TenantId = _lector.Id }, usuario, reloj ?? TimeProvider.System,
                new MatricesConcurrenciaCentro(contexto), sucesos, contexto, contexto, contexto);
            return await consulta.Handle(new(_vigente.CentroId, fecha), default);
        }
        var pedir = new SolicitarPermisoTrabajo(trabajo.Id, trabajo.Version, _ana, TipoPermisoTrabajo.EnAltura, inicio, fin);
        (await Ejecutar(pedir, visible: false)).EsExitoso.Should().BeFalse();
        (await Ejecutar(pedir with { VersionTrabajo = Guid.NewGuid() })).EsExitoso.Should().BeFalse();
        var alta = await Ejecutar(pedir);
        alta.EsExitoso.Should().BeTrue();
        (await Consultar(dia, visible: false)).Should().BeNull();
        (await Consultar(dia.AddDays(-1)))!.Solicitudes.Should().BeEmpty();
        var abierta = (await Consultar(dia))!.Solicitudes.Single();
        abierta.Estado.Should().Be(EstadoSolicitudPermisoTrabajo.PendienteDeRevision);
        abierta.RevisionActual!.AsignacionConfirmadaHoy.Should().BeTrue();
        abierta.RevisionActual.RevisionMatrizId.Should().BeNull();
        abierta.RevisionActual.ResultadoDocumental!.Formacion.Should().Be(EstadoDocumentalPermiso.SinConfigurar);
        var seleccion = new SimulacionDocumentalPermiso(catalogo.Id, pedir.Tipo, [curso.Id], []);
        var configurar = new ConfigurarDocumentosPermiso(null, seleccion);
        (await Ejecutar(configurar, puerta: new ValidacionLimitada(0))).EsExitoso.Should().BeFalse();
        (await Ejecutar(configurar, puerta: new ValidacionLimitada(2))).EsExitoso.Should().BeFalse();
        (await Ejecutar(configurar, visible: false)).EsExitoso.Should().BeFalse();
        (await Ejecutar(new ConfigurarDocumentosPermiso(null, seleccion with
        {
            Formacion = [],
            EntregaEpi = [curso.Id]
        }))).EsExitoso.Should().BeFalse();
        var guardada = await Ejecutar(configurar);
        guardada.EsExitoso.Should().BeTrue();
        (await Ejecutar(configurar)).EsExitoso.Should().BeFalse();
        var actual = (await Consultar(dia))!.Solicitudes.Single().RevisionActual!;
        actual.RevisionDocumentalId.Should().Be(guardada.Valor);
        actual.ResultadoDocumental!.Formacion.Should().Be(EstadoDocumentalPermiso.VigenteHoy);
        actual.ResultadoDocumental.EntregaEpi.Should().Be(EstadoDocumentalPermiso.SinConfigurar);
        var limitada = (await Consultar(dia, puerta: new ValidacionLimitada(0)))!.Solicitudes.Single().RevisionActual!;
        limitada.AsignacionConfirmadaHoy.Should().BeTrue();
        limitada.RevisionDocumentalId.Should().BeNull();
        limitada.ResultadoDocumental.Should().BeNull();
        (await Consultar(dia, puerta: new ValidacionLimitada(1))).Should().BeNull();
        await using (var otroTenant = Contexto(_otroLector.Id, _usuarioOtroLector))
            (await otroTenant.Set<ReglaDocumentalPermisoCentro>().IgnoreQueryFilters().AnyAsync()).Should().BeFalse();
        var limpiar = new ConfigurarDocumentosPermiso(guardada.Valor, seleccion with { Formacion = [] });
        var limpieza = await Ejecutar(limpiar);
        limpieza.EsExitoso.Should().BeTrue();
        (await Ejecutar(limpiar)).EsExitoso.Should().BeFalse();
        var sinRegla = (await Consultar(dia))!.Solicitudes.Single().RevisionActual!;
        sinRegla.RevisionDocumentalId.Should().Be(limpieza.Valor);
        sinRegla.ResultadoDocumental!.Formacion.Should().Be(EstadoDocumentalPermiso.SinConfigurar);
        var caducada = (await Consultar(dia, reloj: new RelojPermisos(fin)))!.Solicitudes.Single();
        caducada.Estado.Should().Be(EstadoSolicitudPermisoTrabajo.Caducada);
        caducada.RevisionActual.Should().BeNull();
        (await Ejecutar(pedir)).EsExitoso.Should().BeFalse();
        var retirar = new RetirarSolicitudPermisoTrabajo(alta.Valor);
        (await Ejecutar(retirar, visible: false)).EsExitoso.Should().BeFalse();
        (await Ejecutar(retirar)).EsExitoso.Should().BeTrue();
        (await Ejecutar(retirar)).EsExitoso.Should().BeFalse();
        await using var tce = Contexto(_lector.Id, _usuarioLector);
        var auditoria = await tce.RegistrosAuditoria.Where(r => r.EntidadId == alta.Valor).ToListAsync();
        auditoria.Should().HaveCount(2);
        foreach (var registro in auditoria)
            (registro.DatosAntes + registro.DatosDespues).Should().NotContain(_ana.ToString()).And.NotContain(_contratista.Id.ToString());
        var primera = Pedir(_ana, _usuarioLector);
        tce.Add(primera);
        await tce.SaveChangesAsync();
        await Rechaza(Pedir(_ana, _usuarioLector), "UX_SolicitudPermisoTrabajo_Activa");
        await using (var ajeno = Contexto(_otroLector.Id, _usuarioOtroLector))
            (await ajeno.Set<SolicitudPermisoTrabajoCentro>().IgnoreQueryFilters().AnyAsync()).Should().BeFalse();
        await using var concurrente = Contexto(_lector.Id, _usuarioLector);
        var antigua = await concurrente.Set<SolicitudPermisoTrabajoCentro>().SingleAsync(s => s.Id == primera.Id);
        var otra = await Ejecutar(pedir with { Tipo = TipoPermisoTrabajo.Electrico });
        otra.EsExitoso.Should().BeTrue();
        await using (var tec = Contexto(_contratista.Id, _usuarioContratista))
        {
            var asignacion = await tec.AsignacionesTrabajadorContratoAcceso.SingleAsync(a =>
                a.ContratoAccesoId == _vigente.Id && a.TrabajadorId == _ana);
            asignacion.Retirar(_usuarioContratista, DateTime.UtcNow);
            await tec.SaveChangesAsync();
            tec.Add(AsignacionTrabajadorContratoAcceso.Asignar(
                _lector.Id, _vigente.Id, _vigente.CentroId, _ana, _usuarioContratista, DateTime.UtcNow));
            await tec.SaveChangesAsync();
        }
        var historial = (await Consultar(dia))!.Solicitudes;
        var retirada = historial.Single(s => s.Id == alta.Valor);
        retirada.Estado.Should().Be(EstadoSolicitudPermisoTrabajo.Retirada);
        retirada.RevisionActual.Should().BeNull();
        var sinVinculo = historial.Single(s => s.Id == primera.Id).RevisionActual!;
        sinVinculo.AsignacionConfirmadaHoy.Should().BeFalse();
        sinVinculo.Aptitud.AcreditadaHoy.Should().BeFalse();
        primera.Retirar(_usuarioLector, DateTime.UtcNow);
        await tce.SaveChangesAsync();
        antigua.Retirar(_usuarioLector, DateTime.UtcNow);
        await FluentActions.Awaiting(() => concurrente.SaveChangesAsync()).Should().ThrowAsync<DbUpdateConcurrencyException>();
        await Rechaza(Pedir(_ana, _usuarioLector), "CK_SolicitudPermisoTrabajo_Asignacion");
        (await Ejecutar(pedir)).EsExitoso.Should().BeFalse();
        var mover = new ReprogramarTrabajo(trabajo.Id, trabajo.Version, new(zona.Id, inicio.AddDays(1), fin.AddDays(1)));
        (await Ejecutar(mover)).EsExitoso.Should().BeTrue();
        var anterior = (await Consultar(dia))!.Solicitudes.Single(s => s.Id == otra.Valor);
        anterior.Estado.Should().Be(EstadoSolicitudPermisoTrabajo.TrabajoModificado);
        anterior.DesdeUtc.Should().Be(inicio);
        anterior.RevisionActual.Should().BeNull();
        (await Consultar(dia.AddDays(1)))!.Solicitudes.Should().BeEmpty();
        var nuevaVersion = (await tce.Set<TrabajoProgramadoCentro>().AsNoTracking().SingleAsync()).Version;
        (await Ejecutar(new CancelarTrabajo(trabajo.Id, nuevaVersion))).EsExitoso.Should().BeTrue();
        (await Consultar(dia))!.Solicitudes.Single(s => s.Id == otra.Valor).Should().Be(anterior);
    }
}
