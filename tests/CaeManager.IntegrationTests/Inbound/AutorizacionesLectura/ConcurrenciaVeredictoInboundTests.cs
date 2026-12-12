using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

public partial class EvidenciasInboundBajoRuntimeTests
{
    public class ConcurrenciaVeredictoInboundTests : IAsyncLifetime
    {
        private readonly EvidenciasInboundBajoRuntimeTests _caso = new();

        public Task InitializeAsync() => _caso.InitializeAsync();
        public Task DisposeAsync() => _caso.DisposeAsync();

        private CaeManagerDbContext AbrirContexto() => _caso.Contexto(_caso._lector.Id, _caso._usuarioLector);

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task La_primera_revision_rechazada_no_valida_la_ultima_con_fechas_identicas(bool duranteLaEspera)
        {
            var vista = await _caso.RegistrarRechazadaAsync();
            var comando = new ValidarEvidenciaInboundCommand(vista.Id, _caso.Vistas(_caso._formacion), vista.Version);
            var trazas = (await _caso.AccesosEnElTenantPropietarioAsync()).Count;
            await using var contexto = AbrirContexto();
            var unidad = new UnidadDeTrabajoDePrueba(_ => throw new InvalidOperationException("No se debe intentar guardar."));
            Task<Result> ValidarAsync() => _caso.CrearRevalidacion(contexto, unidad).Handle(comando, CancellationToken.None);

            async Task ValidarYVolverARechazarAsync()
            {
                await using var otro = AbrirContexto();
                var evidencia = await otro.EvidenciasInbound.SingleAsync(e => e.Id == vista.Id);
                evidencia.Version.Should().Be(vista.Version);
                // Repetimos incluso el instante, la causa, el motivo y el autor de cada veredicto.
                evidencia.Validar(_caso._usuarioLector, evidencia.ValidadaEnUtc);
                await otro.SaveChangesAsync();
                evidencia.Rechazar(evidencia.CausaRechazo!.Value, evidencia.MotivoRechazo!,
                    _caso._usuarioLector, evidencia.RechazadaEnUtc!.Value);
                await otro.SaveChangesAsync();
            }

            Result resultado;
            if (duranteLaEspera)
                resultado = await _caso.CambiarMientrasEsperaElBloqueoAsync(ValidarAsync, _ => ValidarYVolverARechazarAsync());
            else
            {
                await ValidarYVolverARechazarAsync();
                resultado = await ValidarAsync();
            }

            resultado.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
            (await _caso.AccesosEnElTenantPropietarioAsync()).Should().HaveCount(trazas + (duranteLaEspera ? 1 : 0));
            var actual = await _caso.LeerEvidenciaAsync(vista.Id);
            actual.Version.Should().NotBe(vista.Version);
            actual.Should().BeEquivalentTo(vista, opciones => opciones.Excluding(e => e.Version));

            await using var nuevo = AbrirContexto();
            (await _caso.CrearRevalidacion(nuevo, nuevo).Handle(comando with { VersionVista = actual.Version },
                CancellationToken.None)).EsExitoso.Should().BeTrue();
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task El_rechazo_antiguo_no_se_aplica_tras_rechazar_y_validar_en_otra_sesion(bool conSeguimientoPrevio)
        {
            var id = await _caso.RegistrarAsync(_caso._formacion, _caso._tipoFormacionX);
            var vista = await _caso.LeerEvidenciaAsync(id);
            await using var contexto = AbrirContexto();
            if (conSeguimientoPrevio)
            {
                var rastreada = await contexto.EvidenciasInbound.AsTracking().SingleAsync(e => e.Id == id);
                rastreada.Version.Should().Be(vista.Version);
            }
            var comando = new RechazarEvidenciaInboundCommand(id, CausaRechazoAcreditacion.DatosErroneos,
                "Datos incorrectos", vista.Version);

            await using var otro = AbrirContexto();
            var vigente = await otro.EvidenciasInbound.SingleAsync(e => e.Id == id);
            vigente.Rechazar(comando.Causa, comando.Motivo, _caso._usuarioLector, vista.ValidadaEnUtc);
            await otro.SaveChangesAsync();
            vigente.Validar(_caso._usuarioLector, vista.ValidadaEnUtc);
            await otro.SaveChangesAsync();
            vigente.Version.Should().NotBe(vista.Version);

            var resultado = await _caso.CrearRechazo(contexto).Handle(comando, CancellationToken.None);

            resultado.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
            var actual = await _caso.LeerEvidenciaAsync(id);
            actual.Estado.Should().Be(EstadoAcreditacion.Aceptada);
            actual.Version.Should().Be(vigente.Version);
        }

        [Fact]
        public async Task Una_version_vacia_no_omite_la_comprobacion_en_ninguno_de_los_dos_comandos()
        {
            var id = await _caso.RegistrarAsync(_caso._formacion, _caso._tipoFormacionX);
            var rechazo = new RechazarEvidenciaInboundCommand(id, CausaRechazoAcreditacion.DatosErroneos,
                "Datos incorrectos", Guid.Empty);
            new RechazarEvidenciaInboundCommandValidator().Validate(rechazo).Errors.Should()
                .ContainSingle().Which.PropertyName.Should().Be(nameof(rechazo.VersionVista));
            await using var contexto = AbrirContexto();
            var rechazar = _caso.CrearRechazo(contexto);
            (await rechazar.Handle(rechazo, CancellationToken.None)).Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);

            var vista = await _caso.LeerEvidenciaAsync(id);
            (await rechazar.Handle(rechazo with { VersionVista = vista.Version }, CancellationToken.None)).EsExitoso.Should().BeTrue();
            var validar = new ValidarEvidenciaInboundCommand(id, _caso.Vistas(_caso._formacion), Guid.Empty);
            new ValidarEvidenciaInboundCommandValidator().Validate(validar).Errors.Should()
                .ContainSingle().Which.PropertyName.Should().Be(nameof(validar.VersionVista));
            (await _caso.CrearRevalidacion(contexto, contexto).Handle(validar, CancellationToken.None))
                .Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
            (await _caso.LeerEvidenciaAsync(id)).Estado.Should().Be(EstadoAcreditacion.Rechazada);
        }
    }
}
