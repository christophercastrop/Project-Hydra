using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Application.Inbound.ContratosAcceso.Excepciones;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerAsignacionesContratoAcceso;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

public partial class LecturaInboundBajoRuntimeTests
{
    private sealed class PerderRespuestaExcepcion : DbTransactionInterceptor
    {
        public int Confirmaciones { get; private set; }

        public override Task TransactionCommittedAsync(System.Data.Common.DbTransaction transaction,
            TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            Confirmaciones++;
            throw new TimeoutException("Respuesta perdida tras confirmar.");
        }
    }

    private sealed class LecturaConRetirada(ObtenerAsignacionesContratoAccesoQueryHandler real, Func<Task>? retirar,
        int retirarTrasLectura)
        : IRequestHandler<ObtenerAsignacionesContratoAccesoQuery, IReadOnlyList<AsignacionContratoAccesoDto>?>
    {
        public int Lecturas { get; private set; }
        public async Task<IReadOnlyList<AsignacionContratoAccesoDto>?> Handle(
            ObtenerAsignacionesContratoAccesoQuery request, CancellationToken cancellationToken)
        {
            var filas = await real.Handle(request, cancellationToken);
            if (++Lecturas == retirarTrasLectura && retirar is not null) await retirar();
            return filas;
        }
    }

    [Fact]
    public async Task Gestion_de_excepcion_recupera_commit_y_revalida_la_asignacion_antes_de_presentar_la_decision()
    {
        await using var tec = Contexto(_contratista.Id);
        var asignacion = await tec.AsignacionesTrabajadorContratoAcceso.SingleAsync(a =>
            a.ContratoAccesoId == _vigente.Id && a.TrabajadorId == _ana);
        var usuario = new CurrentUserServiceFalso(_usuarioLector, Roles.GestorCae, tenantOrigenId: _lector.Id);
        var actor = new ActorSombra(_usuarioLector);
        var tenant = new TenantActualAmbiental { TenantId = _lector.Id };
        var inicio = DiaDeNegocio.InicioEnUtc(_hoy.AddDays(1)).AddHours(9);
        var cartera = new AlcanceDatosServiceFalso();
        var invalidador = new InvalidadorAlcanceInerte();
        var permiso = new AutorizacionInboundQuePermite();

        ServiceProvider Servicios(CaeManagerDbContext db, Func<Task>? retirar = null, int retirarTrasLectura = 1) =>
            new ServiceCollection()
                .AddSingleton<IRequestHandler<LineaInboundVigenteQuery, bool>>(new LineaPermisos())
                .AddSingleton<IRequestHandler<ObtenerAsignacionesContratoAccesoQuery, IReadOnlyList<AsignacionContratoAccesoDto>?>>(
                    new LecturaConRetirada(new(db, cartera, permiso, new LectorAsignacionesContratoTceEnBase(db)),
                        retirar, retirarTrasLectura))
                .BuildServiceProvider();

        async Task<Result<Guid>> Ejecutar(CambioExcepcionAcceso cambio, IAutorizacionInbound? puerta = null,
            PerderRespuestaExcepcion? perdida = null, bool retirarCartera = false)
        {
            await using var db = Contexto(_lector.Id, usuarioActual: usuario, actorAuditoria: actor,
                interceptor: perdida, conReintentos: perdida is not null);
            using var servicios = Servicios(db);
            var visibles = new List<Guid> { _vigente.CentroId };
            var alcance = new AlcanceDatosServiceFalso(centroIdsParaGestion: visibles);
            if (retirarCartera) db.SavedChanges += (_, _) => visibles.Clear();
            var comando = new GestionarExcepcionAccesoCommandHandler(new ContratoAccesoRepository(db),
                new SolicitudesExcepcionAcceso(db), db, tenant, usuario, actor, alcance, invalidador,
                puerta ?? permiso, new TransaccionDeComando(db), db, TimeProvider.System, new Mediator(servicios));
            return await comando.Handle(new(_vigente.Id, _vigente.Version, cambio), default);
        }

        async Task<ExcepcionAccesoDto> Consultar(Func<Task>? retirar = null)
        {
            await using var db = Contexto(_lector.Id, usuarioActual: usuario, actorAuditoria: actor);
            using var servicios = Servicios(db, retirar);
            var consulta = new ObtenerExcepcionesAccesoQueryHandler(new SolicitudesExcepcionAcceso(db), db,
                tenant, usuario, actor, cartera, invalidador, permiso, new RelojPermisos(inicio), new Mediator(servicios));
            var resultado = await consulta.Handle(new(_vigente.Id), default);
            var lector = (LecturaConRetirada)servicios.GetRequiredService<IRequestHandler<ObtenerAsignacionesContratoAccesoQuery,
                IReadOnlyList<AsignacionContratoAccesoDto>?>>();
            var fila = resultado!.Solicitudes.Single(s => s.DesdeUtc == inicio);
            lector.Lecturas.Should().Be(fila.RetiradaEnUtc.HasValue ? 0 : 2);
            return fila;
        }

        var pedir = new CambioExcepcionAcceso.Solicitar(_vigente.Participaciones.Single().Id, asignacion.Id,
            inicio, inicio.AddHours(1), "Cambio de turno");
        (await Ejecutar(pedir with { AsignacionId = Guid.NewGuid() })).EsFallido.Should().BeTrue();
        (await Ejecutar(pedir, retirarCartera: true)).EsFallido.Should().BeTrue();
        var perdida = new PerderRespuestaExcepcion();
        var alta = await Ejecutar(pedir, perdida: perdida);
        alta.EsExitoso.Should().BeTrue();
        perdida.Confirmaciones.Should().Be(1);
        var pendiente = await Consultar();
        pendiente.SolicitudId.Should().Be(alta.Valor);
        pendiente.Estado.Should().Be(EstadoSolicitudExcepcion.Pendiente);
        var decidir = new CambioExcepcionAcceso.Decidir(alta.Valor, true, "Revisión realizada");
        (await Ejecutar(decidir, new ValidacionLimitada(0))).EsFallido.Should().BeTrue();
        (await Ejecutar(decidir)).EsExitoso.Should().BeTrue();
        (await Ejecutar(decidir)).EsFallido.Should().BeTrue();
        var baja = new CambioExcepcionAcceso.Retirar(alta.Valor, null, "Cambio de turno");
        (await Ejecutar(baja)).EsFallido.Should().BeTrue();
        (await Consultar()).Estado.Should().Be(EstadoSolicitudExcepcion.AutorizadaEnFranja);
        var otra = await Ejecutar(pedir with { DesdeUtc = inicio.AddHours(2), HastaUtc = inicio.AddHours(3) });
        (await Ejecutar(decidir with { SolicitudId = otra.Valor })).EsExitoso.Should().BeTrue();
        await using (var lectura = Contexto(_lector.Id, usuarioActual: usuario, actorAuditoria: actor))
        {
            using var servicios = Servicios(lectura, async () =>
            {
                await using var paralelo = Contexto(_lector.Id, usuarioActual: usuario, actorAuditoria: actor);
                var fila = await paralelo.Set<SolicitudExcepcionAcceso>().SingleAsync(s => s.Id == otra.Valor);
                fila.Retirar("Cambio de franja", _usuarioLector, DateTime.UtcNow);
                await paralelo.SaveChangesAsync();
            }, retirarTrasLectura: 2);
            var consulta = new ObtenerExcepcionesAccesoQueryHandler(new SolicitudesExcepcionAcceso(lectura), lectura,
                tenant, usuario, actor, cartera, invalidador, permiso, new RelojPermisos(inicio.AddHours(2)), new Mediator(servicios));
            (await consulta.Handle(new(_vigente.Id), default)).Should().BeNull();
        }
        var modificada = await Consultar(async () =>
        {
            asignacion.Retirar(_usuarioContratista, DateTime.UtcNow);
            await tec.SaveChangesAsync();
        });
        modificada.Estado.Should().Be(EstadoSolicitudExcepcion.VinculoModificado);
        (await Ejecutar(baja with { DecisionVistaEnUtc = modificada.DecididaEnUtc })).EsExitoso.Should().BeTrue();
        (await Consultar()).Estado.Should().Be(EstadoSolicitudExcepcion.Retirada);
    }
}
