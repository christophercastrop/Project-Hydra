using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerColaValidacionInbound;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerLecturaInbound;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Tenants;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

public partial class EvidenciasInboundBajoRuntimeTests
{
    private EvidenciasInboundBajoRuntimeTests(Tenant lector, Tenant otro)
        : this(BaseDatosPostgresDePruebas.CadenaConexionUnica())
    {
        _lector = lector;
        _otro = otro;
    }

    internal static async Task<HashSet<Type>> ComprobarI3Async(Tenant lector, Tenant otro)
    {
        var escenario = new EvidenciasInboundBajoRuntimeTests(lector, otro);
        try
        {
            await escenario.InitializeAsync();
            return await escenario.ConsultarI3Async();
        }
        finally
        {
            await escenario.DisposeAsync();
        }
    }

    private async Task<HashSet<Type>> ConsultarI3Async()
    {
        var archivo = new ObtenerArchivoParaValidarInboundQuery(_contrato.Id, _formacion);
        var ajeno = new CurrentUserServiceFalso(_usuarioOtro, Roles.GestorCae, tenantOrigenId: _otro.Id);
        await using (var db = Contexto(_otro.Id, _usuarioOtro))
            (await ArchivoParaValidar(db, Alcance(), ajeno).Handle(archivo, default)).Should().BeNull();
        (await AccesosEnElTenantPropietarioAsync()).Should().BeEmpty();
        await using (var db = Contexto(_lector.Id, _usuarioLector))
        {
            var resultado = await ArchivoParaValidar(db, Alcance(), Usuario()).Handle(archivo, default);
            resultado!.Contenido.Should().Equal(ContenidoOriginal);
        }
        (await AccesosEnElTenantPropietarioAsync()).Should().ContainSingle();

        var id = await RegistrarAsync(_formacion, _tipoFormacionX);
        var evidencia = new ObtenerEvidenciaInboundPorIdQuery(id);
        await using (var db = Contexto(_otro.Id, _usuarioOtro))
        {
            var consulta = new ObtenerEvidenciaInboundPorIdQueryHandler(
                db, db, db, Alcance(), ajeno, new AutorizacionInboundQuePermite());
            (await consulta.Handle(evidencia, default)).Should().BeNull();
        }
        (await LeerEvidenciaAsync(id)).Id.Should().Be(id);

        var decisionId = await SembrarDecisionI3Async(id);
        var decisiones = new ObtenerDecisionesRevalidacionQuery(_contrato.CentroId);
        async Task<IReadOnlyList<DecisionRevalidacionPendienteDto>> ConsultarAsync(Guid tenant, Guid usuario)
        {
            await using var db = Contexto(tenant, usuario);
            var consulta = new ObtenerDecisionesRevalidacionQueryHandler(new AutorizacionInboundQuePermite(), db, Alcance(),
                new CurrentUserServiceFalso(usuario, Roles.GestorCae, tenantOrigenId: tenant),
                new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(usuario)), db, db, db,
                new LectorDocumentosInboundEnBase(db), TimeProvider.System, new InvalidadorAlcanceInerte());
            return await consulta.Handle(decisiones, default);
        }
        (await ConsultarAsync(_otro.Id, _usuarioOtro)).Should().BeEmpty();
        (await ConsultarAsync(_lector.Id, _relevoLector)).Should().ContainSingle().Which.DecisionId.Should().Be(decisionId);
        return [archivo.GetType(), evidencia.GetType(), decisiones.GetType()];
    }

    // La edición general exige una sesión de la aplicación con su contexto firmado y permiso para abrir revalidaciones;
    // el permiso se concede solo en esta base aislada, como en las demás pruebas de revalidación.
    private async Task<Guid> SembrarDecisionI3Async(Guid evidenciaId)
    {
        await HabilitarRevalidacionAisladaAsync();
        await using var contexto = Contexto(_lector.Id, _usuarioLector);
        await PedidosDelCentroDePrueba.RetirarAsync(contexto, _contrato.CentroId);
        var tipo = await contexto.TiposDocumento.SingleAsync(t => t.Id == _tipoFormacionX);
        var plantilla = PlantillaRequisitos.ParaCentro(_contrato.CentroId);
        var atributos = new AtributosRequisito(
            OrigenRequisito.PropioTenant, ModoVigenciaRequisito.Fija, 12, null, false, null, DestinatarioRequisito.Todos,
            TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec);
        var requisito = plantilla.AnadirRequisito(tipo, null, atributos);
        contexto.Add(plantilla);
        await contexto.SaveChangesAsync();
        await using var tx = await contexto.Database.BeginTransactionAsync();
        plantilla.EditarRequisitoTambienParaExistentes(requisito.Id, tipo, null, atributos with { VigenciaMeses = 10 });
        await contexto.SaveChangesAsync();
        var evidencia = await contexto.EvidenciasInbound.SingleAsync(e => e.Id == evidenciaId);
        var participacion = await contexto.Set<ParticipacionContratoAcceso>().SingleAsync(p => p.ContratoAccesoId == _contrato.Id);
        var s = RevalidacionRequisitoInbound.Solicitar(requisito.Id, plantilla.Version,
            participacion, evidencia, tipo, _usuarioLector, DateTime.UtcNow);
        contexto.Add(s);
        await contexto.SaveChangesAsync();
        await tx.CommitAsync();

        var nivel = (await EnColaAsync(s))!.Revalidaciones.Single();
        var original = new VeredictoInbound.Objeto(s.ContratoAccesoId, s.TenantOrigenId, s.DocumentoOrigenId,
            s.HuellaSha256, s.TipoDocumentoId, s.FechaEmision, s.FechaVencimiento);
        var lectura = new RevalidacionRequisitoInbound.Lectura(s.Id, s.RevisionId, s.VersionEvidencia,
            original, _usuarioLector, false, nivel.HuellaNivel());
        var decision = s.Decidir(lectura, _usuarioLector, DateTime.UtcNow, TipoVeredictoInbound.Validado);
        contexto.Add(decision);
        await contexto.SaveChangesAsync();
        return decision.Id;
    }
}
