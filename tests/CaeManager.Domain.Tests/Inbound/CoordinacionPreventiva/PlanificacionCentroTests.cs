using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.CoordinacionPreventiva;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Inbound.CoordinacionPreventiva;

public class PlanificacionCentroTests
{
    private static readonly DateOnly Dia = new(2026, 3, 29);
    private static readonly DateTime Ahora = DiaDeNegocio.InicioEnUtc(Dia.AddDays(-1));
    private static readonly DateTime Desde = DiaDeNegocio.InicioEnUtc(Dia);
    private static readonly DateTime Hasta = DiaDeNegocio.InicioEnUtc(Dia.AddDays(1));
    private readonly Guid _actor = Guid.NewGuid();
    private readonly ContratoAcceso _contrato = ContratoAcceso.Crear(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Dia, Dia, null);
    private readonly ActividadContrato _actividad;
    private readonly ZonaTrabajoCentro _zona;

    public PlanificacionCentroTests()
    {
        _zona = new(_contrato.CentroId, "  Muelle  de   carga ", _actor, Ahora);
        _actividad = ActividadContrato.Anadir(_contrato.Id, new ActividadCatalogo("descarga", "Descarga"), _actor);
    }

    private TrabajoProgramadoCentro Crear(DateTime inicio, DateTime fin, ZonaTrabajoCentro? zona = null) =>
        new(_contrato, _contrato.Participaciones.Single(), _actividad, zona ?? _zona, inicio, fin, _actor, Ahora);

    [Theory]
    [InlineData(TipoPermisoTrabajo.EnAltura)]
    [InlineData(TipoPermisoTrabajo.EnCaliente)]
    [InlineData(TipoPermisoTrabajo.Electrico)]
    [InlineData(TipoPermisoTrabajo.EspacioConfinado)]
    public void La_solicitud_individual_caduca_al_final_exclusivo_incluso_en_el_cambio_de_hora(TipoPermisoTrabajo tipo)
    {
        var origen = Guid.NewGuid();
        _contrato.VincularTenantContratista(origen);
        var trabajo = Crear(Desde, Hasta);
        var solicitud = new SolicitudPermisoTrabajoCentro(trabajo, trabajo.Version, _contrato, _actividad, _zona,
            Guid.NewGuid(), tipo, Desde, Hasta, _actor, Ahora);
        solicitud.TenantOrigenId.Should().Be(origen);
        solicitud.Estado(trabajo, Hasta.AddTicks(-10)).Should().Be(EstadoSolicitudPermisoTrabajo.PendienteDeRevision);
        solicitud.Estado(trabajo, Hasta).Should().Be(EstadoSolicitudPermisoTrabajo.Caducada);
        FluentActions.Invoking(() => solicitud.Retirar(_actor, Hasta)).Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void La_solicitud_no_se_traslada_a_otra_version_y_su_retirada_es_definitiva()
    {
        _contrato.VincularTenantContratista(Guid.NewGuid());
        var trabajo = Crear(Desde, Hasta);
        var version = trabajo.Version;
        var participacion = _contrato.Participaciones.Single();
        SolicitudPermisoTrabajoCentro Pedir() => new(trabajo, version, _contrato, _actividad, _zona, Guid.NewGuid(),
            TipoPermisoTrabajo.EnAltura, Desde.AddHours(2), Hasta, _actor, Ahora.AddMinutes(2));
        var solicitud = Pedir();
        trabajo.Reprogramar(_contrato, participacion, _actividad, _zona, Desde.AddHours(1), Hasta, _actor, Ahora.AddMinutes(3));
        solicitud.Estado(trabajo, Desde).Should().Be(EstadoSolicitudPermisoTrabajo.TrabajoModificado);
        FluentActions.Invoking(() => Pedir()).Should().Throw<InvalidOperationException>();
        solicitud.Retirar(_actor, Desde);
        solicitud.Estado(trabajo, Hasta).Should().Be(EstadoSolicitudPermisoTrabajo.Retirada);
        FluentActions.Invoking(() => solicitud.Retirar(_actor, Desde)).Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void No_admite_una_participacion_sin_vinculo_ni_una_franja_ajena_al_trabajo()
    {
        var trabajo = Crear(Desde, Hasta);
        SolicitudPermisoTrabajoCentro Pedir(DateTime inicio, DateTime fin) =>
            new(trabajo, trabajo.Version, _contrato, _actividad, _zona, Guid.NewGuid(),
                TipoPermisoTrabajo.EnCaliente, inicio, fin, _actor, Ahora);
        FluentActions.Invoking(() => Pedir(Desde, Hasta)).Should().Throw<InvalidOperationException>();
        _contrato.VincularTenantContratista(Guid.NewGuid());
        FluentActions.Invoking(() => Pedir(Desde.AddTicks(-10), Hasta)).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => Pedir(Desde, Hasta.AddTicks(10))).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => Pedir(Desde.AddTicks(1), Hasta)).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => Pedir(Hasta, Hasta)).Should().Throw<ArgumentException>();
        trabajo.Cancelar(_actor, Ahora);
        FluentActions.Invoking(() => Pedir(Desde, Hasta)).Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void La_medida_identifica_ambas_versiones_y_el_cruce_completo_en_cualquier_orden()
    {
        var pintura = ActividadContrato.Anadir(_contrato.Id, new ActividadCatalogo("pintura", "Pintura"), _actor);
        var matriz = MatrizConcurrenciaCentro.Configurar(_contrato.CentroId, null,
            [new(_actividad.ActividadId, pintura.ActividadId)], _actor, Ahora);
        var primero = Crear(Desde, Hasta);
        var segundo = new TrabajoProgramadoCentro(_contrato, _contrato.Participaciones.Single(), pintura,
            _zona, Desde.AddHours(1), Hasta, _actor, Ahora);
        var medida = MedidaConcurrenciaCentro.Acordar(matriz, primero, segundo, " Separar turnos ", _actor, Ahora);
        var inversa = MedidaConcurrenciaCentro.Acordar(matriz, segundo, primero, "Separar turnos", _actor, Ahora);
        medida.DesdeUtc.Should().Be(Desde.AddHours(1));
        medida.HastaUtc.Should().Be(Hasta);
        medida.Medida.Should().Be("Separar turnos");
        medida.PrimerTrabajoId.Should().Be(inversa.PrimerTrabajoId);
        medida.SegundoTrabajoId.Should().Be(inversa.SegundoTrabajoId);
        medida.PrimeraVersion.Should().Be(inversa.PrimeraVersion);
        medida.SegundaVersion.Should().Be(inversa.SegundaVersion);
        FluentActions.Invoking(() => MedidaConcurrenciaCentro.Acordar(matriz, primero, segundo, "Avisar", _actor, Hasta))
            .Should().Throw<InvalidOperationException>();
        primero.Cancelar(_actor, Ahora);
        FluentActions.Invoking(() => MedidaConcurrenciaCentro.Acordar(matriz, primero, segundo, "Avisar", _actor, Ahora))
            .Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void La_medianoche_final_se_excluye_en_un_dia_de_23_horas_en_Madrid()
    {
        (Hasta - Desde).Should().Be(TimeSpan.FromHours(23));
        Crear(Desde, Hasta).SigueVigente(_contrato, _contrato.Participaciones.Single(), _actividad, _zona).Should().BeTrue();
        FluentActions.Invoking(() => Crear(Desde, Hasta.AddMicroseconds(1))).Should().Throw<InvalidOperationException>();
        FluentActions.Invoking(() => Crear(Desde.AddMicroseconds(-1), Hasta)).Should().Throw<InvalidOperationException>();
        FluentActions.Invoking(() => Crear(Desde, Desde)).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => Crear(Desde, Hasta.AddTicks(1))).Should().Throw<ArgumentException>();
    }

    [Fact]
    public void La_zona_no_se_puede_trasladar_a_otro_Centro_ni_reutilizar_tras_su_retirada()
    {
        _zona.Nombre.Should().Be("Muelle de carga");
        var otra = new ZonaTrabajoCentro(Guid.NewGuid(), "Muelle de carga", _actor, Ahora);
        FluentActions.Invoking(() => Crear(Desde, Hasta, otra)).Should().Throw<InvalidOperationException>();
        var trabajo = Crear(Desde, Hasta);
        _zona.Retirar(_actor, Ahora);
        trabajo.SigueVigente(_contrato, _contrato.Participaciones.Single(), _actividad, _zona).Should().BeFalse();
        FluentActions.Invoking(() => _zona.Renombrar("Otra", _actor, Ahora)).Should().Throw<InvalidOperationException>();
        FluentActions.Invoking(() => Crear(Desde, Hasta)).Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void Solo_se_reprograma_o_cancela_antes_del_inicio_y_se_conserva_la_version_anterior_si_falla()
    {
        var trabajo = Crear(Desde, Hasta);
        var original = trabajo.Version;
        FluentActions.Invoking(() => trabajo.Reprogramar(_contrato, _contrato.Participaciones.Single(),
            _actividad, _zona, Desde.AddHours(-1), Hasta, _actor, Desde.AddHours(-1))).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => trabajo.Cancelar(_actor, Desde)).Should().Throw<InvalidOperationException>();
        trabajo.Version.Should().Be(original);
        trabajo.Reprogramar(_contrato, _contrato.Participaciones.Single(), _actividad, _zona, Desde.AddHours(1), Hasta, _actor, Ahora);
        trabajo.Version.Should().NotBe(original);
        trabajo.Cancelar(_actor, Ahora);
        trabajo.SigueVigente(_contrato, _contrato.Participaciones.Single(), _actividad, _zona).Should().BeFalse();
        FluentActions.Invoking(() => trabajo.Cancelar(_actor, Ahora)).Should().Throw<InvalidOperationException>();
    }
}
