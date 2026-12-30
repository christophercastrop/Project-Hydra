using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.PerfilesTrabajador;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Inbound.PerfilesTrabajador;

public class CorreccionPerfilTrabajadorTests
{
    private static readonly DateOnly Hoy = new(2026, 12, 31);
    private readonly Guid _contrato = Guid.NewGuid();
    private readonly Guid _tec = Guid.NewGuid();
    private readonly Guid _trabajador = Guid.NewGuid();
    private readonly PuestoCatalogo _puesto = PuestoCatalogo.Nuevo("montaje", "Montaje");

    [Fact]
    public void La_retirada_es_una_revision_nueva_que_empieza_manana()
    {
        var inicial = CorreccionPerfilTrabajador.Corregir(_contrato, _tec, _trabajador, _puesto, [], [], Hoy);
        var baja = inicial.Retirar(Hoy);
        baja.Retirada.Should().BeTrue();
        baja.Revision.Should().Be(inicial.Revision + 1);
        baja.VigenteDesde.Should().Be(Hoy.AddDays(1));
        inicial.Retirada.Should().BeFalse();
    }

    [Fact]
    public void La_primera_correccion_rige_hoy_y_las_sustituciones_completas_de_manana_conservan_cada_revision()
    {
        Guid[] actividades = [Guid.NewGuid()];
        var actividad = actividades[0];
        var riesgo = Guid.NewGuid();
        var inicial = CorreccionPerfilTrabajador.Corregir(_contrato, _tec, _trabajador, _puesto, actividades, [riesgo, riesgo], Hoy);
        actividades[0] = Guid.Empty;
        inicial.RiesgoIds[0] = Guid.Empty;
        var otro = PuestoCatalogo.Nuevo("soldadura", "Soldadura");
        var cambio = inicial.Cambiar(otro, [], [], Hoy);
        var sustitucion = cambio.Cambiar(_puesto, [], [riesgo], Hoy);

        inicial.Id.Version.Should().Be(7);
        (inicial.Revision, inicial.VigenteDesde, inicial.PuestoId).Should().Be((1, Hoy, _puesto.Id));
        inicial.ActividadIds.Should().Equal(actividad);
        inicial.RiesgoIds.Should().Equal(riesgo);
        (cambio.Revision, cambio.VigenteDesde, cambio.PuestoId).Should().Be((2, Hoy.AddDays(1), otro.Id));
        cambio.ActividadIds.Should().BeEmpty();
        cambio.RiesgoIds.Should().BeEmpty();
        (sustitucion.Revision, sustitucion.VigenteDesde, sustitucion.PuestoId).Should().Be((3, Hoy.AddDays(1), _puesto.Id));
        (sustitucion.ContratoAccesoId, sustitucion.TenantOrigenId, sustitucion.TrabajadorOrigenId)
            .Should().Be((_contrato, _tec, _trabajador));
        new[] { inicial.Id, cambio.Id, sustitucion.Id }.Should().OnlyHaveUniqueItems();
        FluentActions.Invoking(() => sustitucion.Cambiar(_puesto, [], [], Hoy.AddDays(-1))).Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void No_admite_referencias_vacias_ni_un_puesto_retirado()
    {
        void Corregir(Guid contrato, Guid tec, Guid trabajador, Guid[] actividades, Guid[] riesgos) =>
            CorreccionPerfilTrabajador.Corregir(contrato, tec, trabajador, _puesto, actividades, riesgos, Hoy);

        FluentActions.Invoking(() => Corregir(Guid.Empty, _tec, _trabajador, [], [])).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => Corregir(_contrato, Guid.Empty, _trabajador, [], [])).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => Corregir(_contrato, _tec, Guid.Empty, [], [])).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => Corregir(_contrato, _tec, _trabajador, [Guid.Empty], [])).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => Corregir(_contrato, _tec, _trabajador, [], [Guid.Empty])).Should().Throw<ArgumentException>();
        _puesto.Retirar();
        FluentActions.Invoking(() => Corregir(_contrato, _tec, _trabajador, [], [])).Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void No_admite_convenio_y_declara_sensibles_el_Trabajador_y_el_contenido_de_la_correccion()
    {
        var correccion = CorreccionPerfilTrabajador.Corregir(_contrato, _tec, _trabajador, _puesto, [], [], Hoy);
        typeof(CorreccionPerfilTrabajador).GetProperties().Should().NotContain(p => p.Name.Contains("Convenio"));
        ((IPropiedadesSensiblesAuditoria)correccion).PropiedadesSensiblesAuditoria.Should().BeEquivalentTo(
            ["TrabajadorOrigenId", "PuestoId", "ActividadIds", "RiesgoIds"]);
    }
}
