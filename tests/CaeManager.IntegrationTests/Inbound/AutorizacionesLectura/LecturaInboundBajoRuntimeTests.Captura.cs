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

    private sealed class RegistroConDosMotivos(IRegistroSombraInbound registro) : IRegistroSombraInbound
    {
        public async Task GuardarAsync(ObservacionSombraInbound p, string referenciaAutorizada, CancellationToken ct)
        {
            var original = new VeredictoInbound.Objeto(p.ContratoAccesoId, p.TenantOrigenId, p.DocumentoOrigenId,
                p.HuellaOriginalSha256, p.TipoDocumentoId, p.FechaEmision, p.FechaVencimiento);
            foreach (var motivo in new[] { MotivoCotejoSombra.SinLectura, MotivoCotejoSombra.FirmaInsuficiente })
            {
                var fila = ObservacionSombraInbound.Crear(original, new MetodoValidacionInbound(p.VersionReglas),
                    PropuestaValidacionInbound.Abstenerse, motivo, true);
                await registro.GuardarAsync(fila, referenciaAutorizada, ct);
            }
        }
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
    [InlineData("dos motivos")]
    [InlineData("RNT")]
    [InlineData("RLC")]
    [InlineData("RLC otro periodo")]
    [InlineData("RNT sin configurar")]
    [InlineData("deshecho")]
    [InlineData("otro Tenant")]
    [InlineData("otro actor")]
    [InlineData("lote")]
    [InlineData("avería")]
    [InlineData("sin proyección")]
    public async Task Captura_ciega_solo_en_primera_revision_individual_del_Tenant_habilitado(string caso)
    {
        byte[] bytes = [1, 2, 3];
        var referencia = $"{_contratista.Id:N}/empresa.pdf";
        var fecha = _hoy.AddMonths(-1);
        var perfil = caso switch
        {
            "RNT" or "RNT sin configurar" => PerfilDocumentoOficial.Rnt,
            "RLC" or "RLC otro periodo" => PerfilDocumentoOficial.Rlc,
            _ => PerfilDocumentoOficial.Ita
        };
        var liquidacion = perfil is PerfilDocumentoOficial.Rnt or PerfilDocumentoOficial.Rlc;
        if (liquidacion)
            fecha = new DateOnly(fecha.Year, fecha.Month, 1);
        var periodo = liquidacion ? fecha.ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture) : null;
        await using (var tec = Contexto(_contratista.Id))
        {
            var tipoTec = await tec.TiposDocumento.SingleAsync(t => t.Id == _tipoDeEmpresa);
            tipoTec.EstablecerPerfilDocumentoOficial(perfil);
            var original = await tec.Documentos.SingleAsync(d => d.Id == _deEmpresa);
            tec.Entry(original).Property(d => d.ArchivoUrl).CurrentValue = referencia;
            tec.Entry(original).Property(d => d.FechaEmision).CurrentValue = fecha;
            tec.VerificacionesDocumentoOficial.Add(new VerificacionDocumentoOficial(_deEmpresa, perfil,
                NivelConfianzaDocumental.FirmaValida, null, null, null, fecha, periodo,
                ResultadoCotejoDocumentoOficial.Coincide, DecisionValidacionOficial.RevisionRequerida, "Revisar", bytes));
            await tec.SaveChangesAsync();
        }

        await using var propietario = Contexto(_lector.Id);
        if (caso == "sin proyección")
            await propietario.Database.ExecuteSqlRawAsync(
                "ALTER FUNCTION public.app_inbound_apertura_sombra(uuid,uuid) RENAME TO proyeccion_fuera_de_servicio");
        var tipo = new TipoDocumento("Seguro de responsabilidad civil", null, false, 1, AmbitoAplicacion.Empresa,
            sensibilidad: SensibilidadDocumental.SinDatosPersonales);
        tipo.EstablecerPerfilDocumentoOficial(perfil);
        propietario.TiposDocumento.Add(tipo);
        var plantilla = PlantillaRequisitos.ParaCentro(_vigente.CentroId);
        plantilla.AnadirRequisito(tipo, null, new(OrigenRequisito.PropioTenant, ModoVigenciaRequisito.Fija, 3, null,
            true, null, DestinatarioRequisito.Todos, TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec)
        {
            PeriodoLiquidacionSombra = liquidacion && caso != "RNT sin configurar"
                ? new(perfil, caso == "RLC otro periodo" ? 2 : 1) : null
        });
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
                new InvalidadorAlcanceInerte(), lector), caso switch
                {
                    "avería" => averiado,
                    "dos motivos" => new RegistroConDosMotivos(new RegistroSombraInbound(db)),
                    _ => new RegistroSombraInbound(db)
                }, TimeProvider.System);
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
        if (caso == "dos motivos")
        {
            observaciones.Select(o => o.Motivo).Should().BeEquivalentTo(
                new[] { MotivoCotejoSombra.SinLectura, MotivoCotejoSombra.FirmaInsuficiente });
            var serie = MedicionSombraInbound.Calcular(_lector.Id,
                observaciones.Select(ObservacionValidacionInbound.Desde), []).Single();
            serie.Observaciones.Should().Be(1);
            serie.AbstencionesAlCotejar.Should().Be(1);
            serie.AbstencionesSinMotivoUnico.Should().Be(1);
            serie.AbstencionesPorMotivo.Should().BeEmpty();
        }
        else if (caso == "ciega" || liquidacion)
        {
            var fila = observaciones.Should().ContainSingle().Which;
            fila.OcultaAlGestorCae.Should().BeTrue();
            if (caso is "RLC otro periodo" or "RNT sin configurar")
            {
                fila.Propuesta.Should().Be(PropuestaValidacionInbound.Abstenerse);
                fila.Motivo.Should().Be(MotivoCotejoSombra.PeriodoNoCoincidente);
            }
            else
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
