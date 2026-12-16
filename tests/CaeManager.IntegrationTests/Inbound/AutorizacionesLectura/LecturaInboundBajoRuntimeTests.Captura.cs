using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.ContratosAcceso.LecturaInbound;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerLecturaInbound;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

public partial class LecturaInboundBajoRuntimeTests
{
    private sealed class ActorSombra(Guid id) : IActorAuditoria
    {
        public Task<ActorAuditoria> ObtenerAsync() => Task.FromResult(ActorAuditoria.Normal(id));
        public ActorAuditoria? ObtenerSiYaEstaResuelto() => ActorAuditoria.Normal(id);
    }

    private sealed class OriginalSombra(byte[] bytes) : IAlmacenOriginalesInbound
    {
        public Task<Stream> AbrirOriginalAsync(ArchivoInboundDto archivo, CancellationToken cancellationToken = default) =>
            Task.FromResult<Stream>(new MemoryStream(bytes, writable: false));
    }

    private sealed class RegistroAveriado : IRegistroSombraInbound
    {
        public int Intentos { get; private set; }

        public Task GuardarAsync(ObservacionSombraInbound propuesta, string referenciaAutorizada, CancellationToken ct)
        {
            Intentos++;
            throw new InvalidOperationException("Fallo de prueba de la medición.");
        }
    }

    [Theory]
    [InlineData("ciega")]
    [InlineData("deshecho")]
    [InlineData("otro Tenant")]
    [InlineData("otro actor")]
    [InlineData("lote")]
    [InlineData("avería")]
    public async Task Captura_ciega_solo_en_primera_revision_individual_del_Tenant_habilitado(string caso)
    {
        byte[] bytes = [1, 2, 3];
        var referencia = $"{_contratista.Id:N}/empresa.pdf";
        var fecha = _hoy.AddMonths(-1);
        await using (var tec = Contexto(_contratista.Id))
        {
            var tipoTec = await tec.TiposDocumento.SingleAsync(t => t.Id == _tipoDeEmpresa);
            tipoTec.EstablecerPerfilDocumentoOficial(PerfilDocumentoOficial.Ita);
            var original = await tec.Documentos.SingleAsync(d => d.Id == _deEmpresa);
            tec.Entry(original).Property(d => d.ArchivoUrl).CurrentValue = referencia;
            tec.VerificacionesDocumentoOficial.Add(new VerificacionDocumentoOficial(_deEmpresa, PerfilDocumentoOficial.Ita,
                NivelConfianzaDocumental.FirmaValida, null, null, null, fecha, null,
                ResultadoCotejoDocumentoOficial.Coincide, DecisionValidacionOficial.RevisionRequerida, "Revisar", bytes));
            await tec.SaveChangesAsync();
        }

        await using var propietario = Contexto(_lector.Id);
        var tipo = new TipoDocumento("Seguro de responsabilidad civil", null, false, 1, AmbitoAplicacion.Empresa,
            sensibilidad: SensibilidadDocumental.SinDatosPersonales);
        tipo.EstablecerPerfilDocumentoOficial(PerfilDocumentoOficial.Ita);
        propietario.TiposDocumento.Add(tipo);
        var plantilla = PlantillaRequisitos.ParaCentro(_vigente.CentroId);
        plantilla.AnadirRequisito(tipo, null, new(OrigenRequisito.PropioTenant, ModoVigenciaRequisito.Fija, 3, null,
            true, null, DestinatarioRequisito.Todos, TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec));
        propietario.PlantillasRequisitos.Add(plantilla);
        await propietario.SaveChangesAsync();
        if (caso == "deshecho")
        {
            await using var revisor = Contexto(_lector.Id, _usuarioLector);
            var instante = DateTime.UtcNow;
            var decision = VeredictoInbound.Validar(new(_vigente.Id, _contratista.Id, _deEmpresa,
                Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)), tipo.Id, fecha, null),
                ViaVeredictoInbound.Manual, _usuarioLector, instante);
            revisor.VeredictosInbound.Add(decision);
            await revisor.SaveChangesAsync();
            decision.Deshacer(_usuarioLector, instante.AddSeconds(1));
            await revisor.SaveChangesAsync();
        }

        var usuario = new CurrentUserServiceFalso(_usuarioLector, Roles.GestorCae, tenantOrigenId: _lector.Id);
        await using var db = Contexto(_lector.Id, usuarioActual: usuario);
        var lector = new LectorDocumentosInboundEnBase(db);
        var permisos = new AutorizacionInboundQuePermite();
        var cartera = new AlcanceDatosServiceFalso();
        var averiado = new RegistroAveriado();
        var captura = new CapturaSombraInbound(
            new TenantsSombraInbound(new HashSet<Guid> { caso == "otro Tenant" ? _otroLector.Id : _lector.Id }),
            new ActorSombra(caso == "otro actor" ? _usuarioOtroLector : _usuarioLector), usuario, permisos, cartera,
            db, db, db, db, db, new SerializacionFechasDocumentoOriginal(db, new TransaccionDeComando(db),
                new InvalidadorAlcanceInerte(), lector), caso == "avería" ? averiado : new RegistroSombraInbound(db), TimeProvider.System);
        var handler = new ObtenerArchivoParaValidarInboundQueryHandler(db, cartera, usuario, lector, new OriginalSombra(bytes),
            permisos, sombra: captura);
        var consulta = new ObtenerArchivoParaValidarInboundQuery(_vigente.Id, _deEmpresa) { ParaLote = caso == "lote" };
        for (var i = 0; i < 2; i++)
        {
            var respuesta = await handler.Handle(consulta, CancellationToken.None);
            respuesta!.Contenido.Should().Equal(bytes);
            respuesta.AperturaLote.Should().BeNull();
        }

        (await db.ObservacionesSombraInbound.ToListAsync()).Should().BeEmpty();
        averiado.Intentos.Should().Be(caso == "avería" ? 2 : 0);
        (await AccesosEnElTenantPropietarioAsync()).Count(a => a.DocumentoId == _deEmpresa)
            .Should().Be(caso == "avería" ? 4 : 2);
        var observaciones = await propietario.ObservacionesSombraInbound.AsNoTracking().ToListAsync();
        if (caso == "ciega")
        {
            var fila = observaciones.Should().ContainSingle().Which;
            fila.OcultaAlGestorCae.Should().BeTrue();
            fila.Propuesta.Should().Be(PropuestaValidacionInbound.Validar);
            fila.TipoDocumentoId.Should().Be(tipo.Id);
            fila.TenantOrigenId.Should().Be(_contratista.Id);
        }
        else
            observaciones.Should().BeEmpty();
        (await propietario.VeredictosInbound.CountAsync()).Should().Be(caso == "deshecho" ? 1 : 0);
        (await propietario.EvidenciasInbound.CountAsync()).Should().Be(0);
    }
}
