using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

// Tests de concurrencia del veredicto (E07). Van como miembros de la clase parcial, no como clase anidada:
// el reparto de la suite de integración en CI (scripts/repartir-clases-de-test.sh) no reconoce el '+' con el
// que xUnit lista las clases anidadas y acabaría ejecutando el espacio de nombres entero en otro bloque.
public partial class EvidenciasInboundBajoRuntimeTests
{
    private CaeManagerDbContext AbrirContexto() => Contexto(_lector.Id, _usuarioLector);

    [Fact]
    public async Task La_revalidacion_espera_al_Trabajador_y_no_acepta_el_numero_anterior()
    {
        var vista = await RegistrarRechazadaAsync();
        var orden = new ValidarEvidenciaInboundCommand(vista.Id, Vistas(_formacion), vista.Version)
        { IdentidadVista = new(vista.SujetoDocumentoIdentidad) };
        await using var tec = Contexto(_contratista.Id, _usuarioContratista);
        await using var cambio = await tec.Database.BeginTransactionAsync();
        var ana = await tec.Trabajadores.SingleAsync(t => t.Id == _ana);
        ana.CorregirDocumentoIdentidad("X1234567L");
        await tec.SaveChangesAsync();

        await using var tce = AbrirContexto();
        var pendiente = CrearRevalidacion(tce, tce).Handle(orden, default);
        var espero = await EsperaAlBloqueanteAsync(Pid(tec), pendiente);
        await cambio.CommitAsync();
        (await pendiente).Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        espero.Should().BeTrue();
        (await LeerEvidenciaAsync(vista.Id)).Should().BeEquivalentTo(vista);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task La_primera_revision_rechazada_no_valida_la_ultima_con_fechas_identicas(bool duranteLaEspera)
    {
        var vista = await RegistrarRechazadaAsync();
        var comando = new ValidarEvidenciaInboundCommand(vista.Id, Vistas(_formacion), vista.Version)
        { IdentidadVista = new("12345678Z") };
        var trazas = (await AccesosEnElTenantPropietarioAsync()).Count;
        await using var contexto = AbrirContexto();
        var unidad = new UnidadDeTrabajoDePrueba(_ => throw new InvalidOperationException("No se debe intentar guardar."));
        Task<Result> ValidarAsync() => CrearRevalidacion(contexto, unidad).Handle(comando, CancellationToken.None);

        async Task ValidarYVolverARechazarAsync()
        {
            await using var otro = AbrirContexto();
            var evidencia = await otro.EvidenciasInbound.SingleAsync(e => e.Id == vista.Id);
            evidencia.Version.Should().Be(vista.Version);
            // Repetimos incluso el instante, la causa, el motivo y el autor de cada veredicto.
            evidencia.Validar(_usuarioLector, evidencia.ValidadaEnUtc);
            await otro.SaveChangesAsync();
            evidencia.Rechazar(evidencia.CausaRechazo!.Value, evidencia.MotivoRechazo!,
                _usuarioLector, evidencia.RechazadaEnUtc!.Value);
            await otro.SaveChangesAsync();
        }

        Result resultado;
        if (duranteLaEspera)
            // Aceptar exige la procedencia con FOR SHARE sobre el original: el bloqueo de la prueba no debe impedirlo.
            resultado = await CambiarMientrasEsperaElBloqueoAsync(ValidarAsync, _ => ValidarYVolverARechazarAsync(),
                bloqueoDeLaPrueba: ModoBloqueoPrueba.KeyShare);
        else
        {
            await ValidarYVolverARechazarAsync();
            resultado = await ValidarAsync();
        }

        resultado.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        (await AccesosEnElTenantPropietarioAsync()).Should().HaveCount(trazas + (duranteLaEspera ? 1 : 0));
        var actual = await LeerEvidenciaAsync(vista.Id);
        actual.Version.Should().NotBe(vista.Version);
        actual.Should().BeEquivalentTo(vista, opciones => opciones.Excluding(e => e.Version));

        await using var nuevo = AbrirContexto();
        (await CrearRevalidacion(nuevo, nuevo).Handle(comando with { VersionVista = actual.Version },
            CancellationToken.None)).EsExitoso.Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task El_rechazo_antiguo_no_se_aplica_tras_rechazar_y_validar_en_otra_sesion(bool conSeguimientoPrevio)
    {
        var id = await RegistrarAsync(_formacion, _tipoFormacionX);
        var vista = await LeerEvidenciaAsync(id);
        await using var contexto = AbrirContexto();
        if (conSeguimientoPrevio)
        {
            var rastreada = await contexto.EvidenciasInbound.AsTracking().SingleAsync(e => e.Id == id);
            rastreada.Version.Should().Be(vista.Version);
        }
        var comando = new RechazarEvidenciaInboundCommand(id, CausaRechazoEvidenciaInbound.DatosErroneos,
            "Datos incorrectos", vista.Version);

        await using var otro = AbrirContexto();
        var vigente = await otro.EvidenciasInbound.SingleAsync(e => e.Id == id);
        vigente.Rechazar(comando.Causa, comando.Motivo, _usuarioLector, vista.ValidadaEnUtc);
        await otro.SaveChangesAsync();
        vigente.Validar(_usuarioLector, vista.ValidadaEnUtc);
        await otro.SaveChangesAsync();
        vigente.Version.Should().NotBe(vista.Version);

        var resultado = await CrearRechazo(contexto).Handle(comando, CancellationToken.None);

        resultado.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        var actual = await LeerEvidenciaAsync(id);
        actual.Estado.Should().Be(EstadoEvidenciaInbound.Aceptada);
        actual.Version.Should().Be(vigente.Version);
    }

    [Fact]
    public async Task Las_consultas_devuelven_la_version_vigente_aunque_el_contexto_ya_rastree_la_evidencia()
    {
        var id = await RegistrarAsync(_formacion, _tipoFormacionX);
        var vista = await LeerEvidenciaAsync(id);
        await using var contexto = AbrirContexto();
        var rastreada = await contexto.EvidenciasInbound.AsTracking().SingleAsync(e => e.Id == id);
        rastreada.Version.Should().Be(vista.Version);

        await using (var otro = AbrirContexto())
        {
            var vigente = await otro.EvidenciasInbound.SingleAsync(e => e.Id == id);
            vigente.Rechazar(CausaRechazoEvidenciaInbound.DatosErroneos, "Datos incorrectos", _usuarioLector, vista.ValidadaEnUtc);
            await otro.SaveChangesAsync();
        }
        var actual = await LeerEvidenciaAsync(id);
        actual.Version.Should().NotBe(vista.Version);

        var porId = await new ObtenerEvidenciaInboundPorIdQueryHandler(
                contexto, contexto, contexto, Alcance(), Usuario(), new AutorizacionInboundQuePermite())
            .Handle(new(id), CancellationToken.None);
        porId!.Version.Should().Be(actual.Version);
        porId.Estado.Should().Be(EstadoEvidenciaInbound.Rechazada);

        var porContrato = await new ObtenerEvidenciasInboundQueryHandler(
                contexto, contexto, contexto, Alcance(), Usuario(), new AutorizacionInboundQuePermite())
            .Handle(new(_contrato.Id), CancellationToken.None);
        porContrato!.Should().ContainSingle(e => e.Id == id).Which.Version.Should().Be(actual.Version);
    }

    [Fact]
    public async Task Una_version_vacia_no_omite_la_comprobacion_en_ninguno_de_los_dos_comandos()
    {
        var id = await RegistrarAsync(_formacion, _tipoFormacionX);
        var rechazo = new RechazarEvidenciaInboundCommand(id, CausaRechazoEvidenciaInbound.DatosErroneos,
            "Datos incorrectos", Guid.Empty);
        new RechazarEvidenciaInboundCommandValidator().Validate(rechazo).Errors.Should()
            .ContainSingle().Which.PropertyName.Should().Be(nameof(rechazo.VersionVista));
        await using var contexto = AbrirContexto();
        var rechazar = CrearRechazo(contexto);
        (await rechazar.Handle(rechazo, CancellationToken.None)).Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);

        var vista = await LeerEvidenciaAsync(id);
        (await rechazar.Handle(rechazo with { VersionVista = vista.Version }, CancellationToken.None)).EsExitoso.Should().BeTrue();
        var validar = new ValidarEvidenciaInboundCommand(id, Vistas(_formacion), Guid.Empty) { IdentidadVista = new("12345678Z") };
        new ValidarEvidenciaInboundCommandValidator().Validate(validar).Errors.Should()
            .ContainSingle().Which.PropertyName.Should().Be(nameof(validar.VersionVista));
        (await CrearRevalidacion(contexto, contexto).Handle(validar, CancellationToken.None))
            .Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        (await LeerEvidenciaAsync(id)).Estado.Should().Be(EstadoEvidenciaInbound.Rechazada);
    }
}
