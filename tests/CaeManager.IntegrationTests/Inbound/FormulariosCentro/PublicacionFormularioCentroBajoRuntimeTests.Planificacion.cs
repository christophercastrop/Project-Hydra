using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AccesoFisico.Presentes;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.CoordinacionPreventiva;
using CaeManager.Infrastructure.BandejaSalida;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.FormulariosCentro;

public partial class PublicacionFormularioCentroBajoRuntimeTests
{
    private async Task<(ContratoAcceso Contrato, ActividadContrato Actividad)> PrepararTrabajoAsync(Guid centro, DateOnly dia, int diasExtra = 0)
    {
        ContratoAcceso contrato;
        ActividadContrato actividad;
        await using (var semilla = Contexto(_tce.Id))
        {
            var empresa = new Empresa("Montajes", "B10380194");
            var clienteEmpresarial = await semilla.Empresas.SingleAsync();
            semilla.Empresas.Add(empresa);
            var catalogo = new ActividadCatalogo("revision", "Revisión");
            semilla.CatalogoActividades.Add(catalogo);
            contrato = ContratoAcceso.Crear(clienteEmpresarial.Id, centro, empresa.Id, dia, dia.AddDays(diasExtra), null);
            semilla.ContratosAcceso.Add(contrato);
            actividad = ActividadContrato.Anadir(contrato.Id, catalogo, _usuario);
            semilla.Add(actividad);
            await semilla.SaveChangesAsync();
        }
        return (contrato, actividad);
    }

    [Fact]
    public async Task Solo_la_cartera_vigente_programa_y_una_version_antigua_no_cancela_la_nueva_franja()
    {
        var centro = _requisitos.CentroId!.Value;
        var dia = DiaDeNegocio.Hoy().AddDays(3);
        var desde = DiaDeNegocio.InicioEnUtc(dia);
        var (contrato, actividad) = await PrepararTrabajoAsync(centro, dia);
        await using var db = Contexto(_tce.Id, _usuario);
        var matrices = new MatricesConcurrenciaCentro(db);
        var plan = new PlanificacionCentro(db);
        var usuario = new CurrentUserServiceFalso(_usuario, Roles.Administrador, tenantOrigenId: _tce.Id);
        var tenant = new TenantActualAmbiental { TenantId = _tce.Id };
        var visibles = new List<Guid> { centro };
        PlanificarCentroCommandHandler Editor(bool linea = true, bool revocar = false) =>
            new(new AutorizacionInboundQuePermite(), matrices, plan,
                revocar ? new AlcanceDatosServiceFalso(centroIds: visibles) : new AlcanceDatosServiceFalso(),
                revocar ? new RevocarAlReleer(visibles, 3) : new InvalidadorAlcanceInerte(), tenant, usuario,
                new Linea(linea), new TransaccionDeComando(db), TimeProvider.System);

        var crear = new PlanificarCentroCommand(centro, new CrearZona("Nave"));
        (await Editor(false).Handle(crear, default)).EsExitoso.Should().BeFalse();
        (await Editor(revocar: true).Handle(crear, default)).EsExitoso.Should().BeFalse();
        (await db.Set<ZonaTrabajoCentro>().AnyAsync()).Should().BeFalse();
        var zona = (await Editor().Handle(crear, default)).Valor;
        (await Editor().Handle(crear, default)).Error.Should().Be(PlanificarCentroCommandHandler.Cambio);
        var version = (await plan.ZonaAsync(centro, zona, default))!.Version;
        var editar = new PlanificarCentroCommand(centro, new RenombrarZona(zona, version, "Nave 2"));
        (await Editor().Handle(editar, default)).Valor.Should().Be(zona);
        version = (await plan.ZonaAsync(centro, zona, default))!.Version;
        var retirar = new PlanificarCentroCommand(centro, new RetirarZona(zona, version));
        var franja = new FranjaPrevista(zona, desde, desde.AddHours(3));
        var alta = new ProgramarTrabajo(contrato.Id, contrato.Participaciones.Single().Id, actividad.Id, franja);
        (await Editor().Handle(new(centro, alta with { ParticipacionId = Guid.NewGuid() }), default)).EsExitoso.Should().BeFalse();
        var id = (await Editor().Handle(new(centro, alta), default)).Valor;
        (await Editor().Handle(retirar, default)).Error.Should().Be(PlanificarCentroCommandHandler.Cambio);
        var previa = (await plan.TrabajoAsync(centro, id, default))!.Version;
        var mover = new ReprogramarTrabajo(id, previa, franja with { DesdeUtc = desde.AddHours(1) });
        (await Editor().Handle(new(centro, mover), default)).Valor.Should().Be(id);
        (await Editor().Handle(new(centro, new CancelarTrabajo(id, previa)), default)).EsExitoso.Should().BeFalse();
        var actual = (await plan.TrabajoAsync(centro, id, default))!;
        actual.DesdeUtc.Should().Be(desde.AddHours(1));
        (await Editor().Handle(new(centro, new CancelarTrabajo(id, actual.Version)), default)).Valor.Should().Be(id);
        (await Editor().Handle(retirar, default)).Valor.Should().Be(zona);
    }

    [Fact]
    public async Task La_planificacion_solo_cruza_franjas_vigentes_del_dia_y_marca_para_revision_tras_suspender()
    {
        var centro = _requisitos.CentroId!.Value;
        // La vista previa se descarta si cambia el día de Madrid durante la consulta.
        var reloj = new RelojDePrueba.RelojFijo(DateTimeOffset.UtcNow);
        var diaDeConsulta = DiaDeNegocio.Hoy(reloj);
        var dia = diaDeConsulta.AddDays(3);
        var desde = DiaDeNegocio.InicioEnUtc(dia);
        var (contrato, actividad) = await PrepararTrabajoAsync(centro, dia, 1);
        var medianoche = DiaDeNegocio.InicioEnUtc(dia.AddDays(1));
        var pintura = new ActividadCatalogo("pintura", "Pintura");
        var segunda = ActividadContrato.Anadir(contrato.Id, pintura, _usuario);
        await using (var semilla = Contexto(_tce.Id))
        {
            semilla.Add(pintura);
            semilla.Add(segunda);
            await semilla.SaveChangesAsync();
        }

        await using var db = Contexto(_tce.Id, _usuario);
        var matrices = new MatricesConcurrenciaCentro(db);
        var plan = new PlanificacionCentro(db);
        var usuario = new CurrentUserServiceFalso(_usuario, Roles.Administrador, tenantOrigenId: _tce.Id);
        var tenant = new TenantActualAmbiental { TenantId = _tce.Id };
        var puerta = new AutorizacionInboundQuePermite();
        var invalidar = new InvalidadorAlcanceInerte();
        var alcance = new AlcanceDatosServiceFalso();
        var editar = new PlanificarCentroCommandHandler(puerta, matrices, plan, alcance, invalidar, tenant, usuario,
            new Linea(true), new TransaccionDeComando(db), reloj);
        var lector = new ObtenerPlanificacionCentroQueryHandler(plan, db, alcance, puerta,
            new Linea(true), invalidar, tenant, usuario, reloj, matrices,
            new SucesosPreventivosCentro(db, new BandejaSalidaEventos(db, reloj)));
        var zona = (await editar.Handle(new(centro, new CrearZona("Nave")), default)).Valor;
        var matriz = new ConfigurarMatrizConcurrenciaCentroCommandHandler(puerta, matrices, alcance, invalidar, tenant,
            usuario, new Linea(true), new TransaccionDeComando(db), reloj);
        var revision = (await matriz.Handle(new(centro, null, [new(actividad.ActividadId, pintura.Id)]), default)).Valor;
        foreach (var tarea in new[] { actividad, segunda })
        {
            var inicio = tarea == actividad ? desde : desde.AddHours(1);
            var alta = new ProgramarTrabajo(contrato.Id, contrato.Participaciones.Single().Id, tarea.Id,
                new(zona, inicio, medianoche.AddHours(2)));
            (await editar.Handle(new(centro, alta), default)).EsExitoso.Should().BeTrue();
        }
        var hoy = new ObtenerPlanificacionCentroQuery(centro, dia);
        var prevista = (await lector.Handle(hoy, default))!;
        prevista.RevisionRecorrido.Should().BeNull();
        var observacion = new TramoRecorridoCentro(zona, prevista.Zonas.Single().Version, desde, desde.AddHours(1),
            MotivoTramoCentro.Presupuesto, RecorridoDeclaradoCentro.ItinerarioProtegido, false);
        var acercamiento = observacion with
        {
            DesdeUtc = observacion.HastaUtc,
            HastaUtc = medianoche,
            Recorrido = RecorridoDeclaradoCentro.ZonaOperativa
        };
        var simular = hoy with { Recorrido = new([observacion, acercamiento]) };
        var tramos = (await lector.Handle(simular, default))!.RevisionRecorrido!;
        tramos[0].TrabajosCoincidentes.Should().Be(1);
        tramos[0].HayIncompatibilidadEntreTrabajos.Should().BeFalse();
        tramos[1].TrabajosCoincidentes.Should().Be(2);
        tramos[1].CambiaRecorrido.Should().BeTrue();
        tramos[1].HayIncompatibilidadEntreTrabajos.Should().BeTrue();
        tramos[1].Revision.Should().Be(RevisionTramoCentro.RevisarConResponsableDeZona);
        (await lector.Handle(hoy with { Recorrido = new([observacion with { VersionZona = Guid.NewGuid() }]) }, default))
            .Should().BeNull();
        prevista.Zonas.Should().ContainSingle().Which.Id.Should().Be(zona);
        prevista.RevisionMatrizId.Should().Be(revision);
        prevista.Coincidencias.Should().ContainSingle().Which.DesdeUtc.Should().Be(desde.AddHours(1));
        prevista.Coincidencias.Single().HastaUtc.Should().Be(medianoche);
        prevista.Coincidencias.Single().FinCompletoUtc.Should().Be(medianoche.AddHours(2));
        (await lector.Handle(new(centro, dia.AddDays(-1)), default))!.Trabajos.Should().BeEmpty();
        var vigente = (await matrices.ActualAsync(centro, default))!;
        var trabajos = await plan.TrabajosAsync(centro, desde, desde.AddHours(3), default);
        const string texto = "Escalonar turnos de pintura";
        MedidaConcurrenciaCentro Acordar() => MedidaConcurrenciaCentro.Acordar(vigente, trabajos[0], trabajos[1],
            texto, _usuario, DateTime.UtcNow);
        prevista.Coincidencias.Single().MedidaAcordada.Should().BeNull();
        var acuerdo = new AcordarMedida(revision, trabajos[0].Id, trabajos[0].Version, trabajos[1].Id, trabajos[1].Version, texto);
        (await editar.Handle(new(centro, acuerdo with { MatrizId = Guid.NewGuid() }), default)).EsExitoso.Should().BeFalse();
        var medida = (await editar.Handle(new(centro, acuerdo), default)).Valor;
        var acordada = (await lector.Handle(hoy, default))!.Coincidencias.Single().MedidaAcordada!;
        acordada.Id.Should().Be(medida);
        acordada.Medida.Should().Be(texto);
        var siguienteDia = (await lector.Handle(new(centro, dia.AddDays(1)), default))!.Coincidencias.Single();
        siguienteDia.DesdeUtc.Should().Be(medianoche);
        siguienteDia.InicioCompletoUtc.Should().Be(desde.AddHours(1));
        siguienteDia.MedidaAcordada.Should().Be(acordada);
        var sucesos = new SucesosPreventivosCentro(db, new BandejaSalidaEventos(db, reloj));
        var previa = new ObtenerPreviaPermisoTrabajoQueryHandler(plan, db, alcance, puerta, new Linea(true),
            invalidar, tenant, usuario, reloj, matrices, sucesos, db, db, db);
        var primero = trabajos.Single(t => t.ActividadId == actividad.ActividadId);
        var segundo = trabajos.Single(t => t.ActividadId == pintura.Id);
        var solicitud = new ObtenerPreviaPermisoTrabajoQuery(centro, primero.Id, primero.Version, desde, desde.AddHours(1));
        var sinCruces = (await previa.Handle(solicitud, default))!;
        sinCruces.TrabajosIncompatibles.Should().BeEmpty();
        sinCruces.RevisionMatrizId.Should().Be(revision);
        sinCruces.ZonaParalizada.Should().BeFalse();
        sinCruces.Aptitud.Should().BeNull();
        var conSeleccion = solicitud with
        {
            Simulacion = new(primero.ActividadId, TipoPermisoTrabajo.EnAltura, [Guid.NewGuid()], [])
        };
        (await previa.Handle(conSeleccion, default)).Should().BeNull();
        var sinVinculo = conSeleccion with { TrabajadorId = Guid.NewGuid() };
        (await previa.Handle(sinVinculo, default))!.ResultadoDocumental.Should().BeNull();
        (await previa.Handle(sinVinculo with
        {
            Simulacion = sinVinculo.Simulacion! with { ActividadId = segundo.ActividadId }
        }, default)).Should().BeNull();
        (await previa.Handle(solicitud with { TrabajadorId = Guid.Empty }, default)).Should().BeNull();
        var individual = await previa.Handle(solicitud with { TrabajadorId = Guid.NewGuid() }, default);
        individual!.Aptitud.Should().Be(new AptitudPreviaPermisoDto(diaDeConsulta, false));
        (await previa.Handle(solicitud with { DesdeUtc = desde.AddTicks(-10) }, default)).Should().BeNull();
        (await previa.Handle(solicitud with { HastaUtc = desde.AddTicks(1) }, default)).Should().BeNull();
        (await previa.Handle(solicitud with { CentroId = Guid.NewGuid() }, default)).Should().BeNull();
        var noche = solicitud with { DesdeUtc = medianoche.AddMinutes(-1), HastaUtc = medianoche.AddMinutes(1) };
        (await previa.Handle(noche, default))!.TrabajosIncompatibles.Should().Equal(segundo.Id);
        (await db.RegistrosAuditoria.SingleAsync(r => r.EntidadId == medida)).DatosDespues.Should().NotContain(texto);
        await using (var ajeno = Contexto(_otro.Id, _ajeno))
            (await ajeno.Set<MedidaConcurrenciaCentro>().IgnoreQueryFilters().AnyAsync()).Should().BeFalse();
        await using (var repetida = Contexto(_tce.Id, _usuario))
        {
            repetida.Add(Acordar());
            var error = await FluentActions.Awaiting(() => repetida.SaveChangesAsync()).Should().ThrowAsync<DbUpdateException>();
            error.Which.InnerException.Should().BeOfType<PostgresException>().Which.ConstraintName.Should()
                .Be("UX_MedidaConcurrenciaCentro_Cruce");
        }
        var mover = new ReprogramarTrabajo(trabajos[0].Id, trabajos[0].Version, new(zona, desde.AddMinutes(15), desde.AddHours(2)));
        (await editar.Handle(new(centro, mover), default)).EsExitoso.Should().BeTrue();
        (await editar.Handle(new(centro, acuerdo), default)).EsExitoso.Should().BeFalse();
        (await lector.Handle(hoy, default))!.Coincidencias.Single().MedidaAcordada.Should().BeNull();
        (await db.Set<MedidaConcurrenciaCentro>().CountAsync()).Should().Be(1);
        var fisica = (await plan.ZonaAsync(centro, zona, default))!;
        (await previa.Handle(solicitud, default)).Should().BeNull();
        var horaParalizacion = reloj.GetUtcNow().UtcDateTime.AddMinutes(-1);
        horaParalizacion = horaParalizacion.AddTicks(-(horaParalizacion.Ticks % 10));
        db.Add(new SucesoPreventivoCentro(fisica, TipoSucesoPreventivo.Paralizacion, horaParalizacion,
            "Derrame", [], _usuario, DateTime.UtcNow));
        for (var i = 1; i <= 200; i++)
            db.Add(new TrabajoProgramadoCentro(contrato, contrato.Participaciones.Single(), actividad, fisica,
                desde.AddHours(1).AddSeconds(i), desde.AddHours(2), _usuario, DateTime.UtcNow));
        await db.SaveChangesAsync();
        var pagina = (await lector.Handle(hoy, default))!;
        pagina.Coincidencias.Should().HaveCount(200);
        pagina.Siguiente.Should().NotBeNull();
        var ultima = (await lector.Handle(hoy with { DespuesDe = pagina.Siguiente }, default))!;
        ultima.Coincidencias.Should().ContainSingle();
        pagina.Coincidencias.Should().NotContain(ultima.Coincidencias.Single());
        ultima.Siguiente.Should().BeNull();
        var solicitudPintura = new ObtenerPreviaPermisoTrabajoQuery(centro, segundo.Id, segundo.Version,
            desde.AddHours(1), desde.AddHours(2));
        var completa = (await previa.Handle(solicitudPintura, default))!;
        completa.TrabajosIncompatibles.Should().HaveCount(201).And.OnlyHaveUniqueItems();
        completa.ZonaParalizada.Should().BeTrue();
        (await lector.Handle(hoy with { DespuesDe = pagina.Siguiente! with { PrimeraVersion = Guid.NewGuid() } }, default))
            .Should().BeNull();
        // Un trabajo nuevo cambia el orden de los avisos: el cursor de antes dejaría alguno sin enseñar en ninguna página.
        var intercalado = new TrabajoProgramadoCentro(contrato, contrato.Participaciones.Single(), actividad, fisica,
            desde.AddHours(1).AddMilliseconds(500), desde.AddHours(2), _usuario, DateTime.UtcNow);
        db.Add(intercalado);
        await db.SaveChangesAsync();
        (await lector.Handle(hoy with { DespuesDe = pagina.Siguiente }, default)).Should().BeNull();
        await using (var cambio = Contexto(_tce.Id))
        {
            (await cambio.ContratosAcceso.SingleAsync()).Suspender();
            await cambio.SaveChangesAsync();
        }
        var suspendida = (await lector.Handle(hoy, default))!;
        (await previa.Handle(solicitudPintura, default))!.Trabajo.RequiereRevision.Should().BeTrue();
        suspendida.Coincidencias.Should().BeEmpty();
        suspendida.Trabajos.Should().HaveCount(203).And.OnlyContain(t => t.RequiereRevision);
    }

    [Fact]
    public async Task La_zona_no_se_retira_con_trabajos_pendientes_y_la_franja_no_sobrevive_a_un_cambio_de_vigencia()
    {
        var centro = _requisitos.CentroId!.Value;
        var dia = DiaDeNegocio.Hoy().AddDays(3);
        var desde = DiaDeNegocio.InicioEnUtc(dia);
        var hasta = DiaDeNegocio.InicioEnUtc(dia.AddDays(1));
        var ahora = DateTime.UtcNow;
        var (contrato, actividad) = await PrepararTrabajoAsync(centro, dia);

        await using var db = Contexto(_tce.Id, _usuario);
        var zona = new ZonaTrabajoCentro(centro, "Muelle", _usuario, ahora);
        db.Add(zona);
        await db.SaveChangesAsync();
        var trabajo = new TrabajoProgramadoCentro(contrato, contrato.Participaciones.Single(), actividad,
            zona, desde, hasta, _usuario, ahora);
        db.Add(trabajo);
        await db.SaveChangesAsync();
        await using var ajeno = Contexto(_otro.Id, _ajeno);
        (await ajeno.Set<ZonaTrabajoCentro>().IgnoreQueryFilters().AnyAsync()).Should().BeFalse();
        (await ajeno.Set<TrabajoProgramadoCentro>().IgnoreQueryFilters().AnyAsync()).Should().BeFalse();

        async Task Rechaza(string codigo)
        {
            var error = await FluentActions.Awaiting(() => db.SaveChangesAsync()).Should().ThrowAsync<DbUpdateException>();
            error.Which.InnerException.Should().BeOfType<PostgresException>().Which.SqlState.Should().Be(codigo);
            db.ChangeTracker.Clear();
        }
        zona.Retirar(_usuario, DateTime.UtcNow);
        await Rechaza("23514");
        db.Add(new ZonaTrabajoCentro(centro, "muelle", _usuario, ahora));
        await Rechaza("23505");
        db.Add(new ZonaTrabajoCentro(centro, "Cubierta", _ajeno, ahora));
        await Rechaza("42501");

        var pendiente = await db.Set<TrabajoProgramadoCentro>().AsTracking().SingleAsync();
        db.Entry(pendiente).Property(p => p.HastaUtc).CurrentValue = hasta.AddMicroseconds(1);
        await Rechaza("23514");
        pendiente = await db.Set<TrabajoProgramadoCentro>().AsTracking().SingleAsync();
        pendiente.Cancelar(_usuario, DateTime.UtcNow);
        await db.SaveChangesAsync();
        var actual = await db.Set<ZonaTrabajoCentro>().AsTracking().SingleAsync();
        actual.Retirar(_usuario, DateTime.UtcNow);
        await db.SaveChangesAsync();
        (await db.Set<ZonaTrabajoCentro>().AsNoTracking().SingleAsync()).RetiradaEnUtc.Should().NotBeNull();
        var plan = new PlanificacionCentro(db);
        (await plan.ZonasAsync(centro, [], default)).Should().BeEmpty();
        (await plan.ZonasAsync(centro, [zona.Id], default)).Should().ContainSingle().Which.RetiradaEnUtc.Should().NotBeNull();
        (await db.RegistrosAuditoria.CountAsync(r => r.EntidadId == zona.Id || r.EntidadId == trabajo.Id)).Should().Be(4);
    }
}
