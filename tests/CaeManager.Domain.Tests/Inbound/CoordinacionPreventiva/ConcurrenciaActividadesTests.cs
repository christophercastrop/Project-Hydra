using CaeManager.Domain.Inbound.CoordinacionPreventiva;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Inbound.CoordinacionPreventiva;

public class ConcurrenciaActividadesTests
{
    private static readonly DateTime Ocho = new(2026, 12, 17, 8, 0, 0, DateTimeKind.Utc);
    private readonly FranjaActividad _a = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
        Guid.NewGuid(), Guid.NewGuid(), Ocho, Ocho.AddHours(2));

    private FranjaActividad Otra() => _a with
    {
        ContratoAccesoId = Guid.NewGuid(),
        EmpresaContratistaId = Guid.NewGuid(),
        ActividadId = Guid.NewGuid(),
        DesdeUtc = Ocho.AddHours(1),
        HastaUtc = null
    };

    [Fact]
    public void La_matriz_es_simetrica_y_solo_se_muestra_la_interseccion_de_las_franjas()
    {
        var b = Otra();
        ParActividades[] reglas = [new(_a.ActividadId, b.ActividadId), new(b.ActividadId, _a.ActividadId)];
        var coincidencia = ConcurrenciaActividades.Detectar([b, _a, b], reglas).Should().ContainSingle().Subject;
        coincidencia.DesdeUtc.Should().Be(b.DesdeUtc);
        coincidencia.HastaUtc.Should().Be(_a.HastaUtc);
        coincidencia.ZonaPorConfirmar.Should().BeFalse();
        ConcurrenciaActividades.Detectar([_a, b], []).Should().BeEmpty();
        ConcurrenciaActividades.Detectar([_a, b with { ZonaId = null }], reglas).Single().ZonaPorConfirmar.Should().BeTrue();
        ConcurrenciaActividades.Detectar([_a, b with { ZonaId = Guid.NewGuid() }], reglas).Should().BeEmpty();
        ConcurrenciaActividades.Detectar([_a, b with { CentroId = Guid.NewGuid() }], reglas).Should().BeEmpty();
        ConcurrenciaActividades.Detectar([_a, b with { DesdeUtc = _a.HastaUtc!.Value }], reglas).Should().BeEmpty();
    }

    [Fact]
    public void La_misma_actividad_puede_ser_incompatible_entre_dos_equipos_y_no_consigo_misma()
    {
        var b = Otra() with { ActividadId = _a.ActividadId };
        ParActividades[] reglas = [new(_a.ActividadId, _a.ActividadId)];
        ConcurrenciaActividades.Detectar([_a, _a with { DesdeUtc = b.DesdeUtc }], reglas).Should().BeEmpty();
        var cruce = ConcurrenciaActividades.Detectar([_a with { HastaUtc = null }, b], reglas).Single();
        cruce.HastaUtc.Should().BeNull();
    }

    [Fact]
    public void Rechaza_intervalos_sin_duracion_y_fechas_sin_zona()
    {
        FluentActions.Invoking(() => ConcurrenciaActividades.Detectar([_a with { HastaUtc = Ocho }], []).ToArray())
            .Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => ConcurrenciaActividades.Detectar(
            [_a with { DesdeUtc = DateTime.SpecifyKind(Ocho, DateTimeKind.Unspecified) }], []).ToArray())
            .Should().Throw<ArgumentException>();
    }
}
