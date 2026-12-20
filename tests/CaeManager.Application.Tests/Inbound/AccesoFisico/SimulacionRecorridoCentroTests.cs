using CaeManager.Application.Inbound.AccesoFisico.Presentes;
using CaeManager.Domain.Inbound.CoordinacionPreventiva;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.AccesoFisico;

public sealed class SimulacionRecorridoCentroTests
{
    private static readonly DateTime Inicio = new(2026, 12, 17, 8, 0, 0, DateTimeKind.Utc);
    private readonly ZonaTrabajoCentro _zona = new(Guid.NewGuid(), "Nave", Guid.NewGuid(), Inicio);

    private TramoRecorridoCentro Tramo() => new(_zona.Id, _zona.Version, Inicio, Inicio.AddHours(1),
        MotivoTramoCentro.Reunion, RecorridoDeclaradoCentro.Oficina, false);

    private IReadOnlyList<RevisionDeTramoDto>? Revisar(params TramoRecorridoCentro[] tramos) =>
        RevisarRecorridoCentro.Simular(new(tramos), Inicio, Inicio.AddHours(8), [_zona], [], [], null, new HashSet<Guid>(), default);

    [Theory]
    [InlineData(MotivoTramoCentro.Reunion, RecorridoDeclaradoCentro.Oficina, false, RevisionTramoCentro.RevisarVisitaConAnfitrion, false)]
    [InlineData(MotivoTramoCentro.Presupuesto, RecorridoDeclaradoCentro.ZonaOperativa, false, RevisionTramoCentro.RevisarConResponsableDeZona, false)]
    [InlineData(MotivoTramoCentro.Auditoria, RecorridoDeclaradoCentro.Oficina, false, RevisionTramoCentro.RevisarTrabajo, true)]
    [InlineData(MotivoTramoCentro.Presupuesto, RecorridoDeclaradoCentro.ZonaPeligrosaDeMaquina, false, RevisionTramoCentro.FueraDelPaseDeVisita, true)]
    [InlineData(MotivoTramoCentro.Reunion, RecorridoDeclaradoCentro.Oficina, true, RevisionTramoCentro.FueraDelPaseDeVisita, true)]
    public void La_revision_depende_de_la_tarea_y_el_recorrido(MotivoTramoCentro motivo, RecorridoDeclaradoCentro ruta,
        bool manipula, RevisionTramoCentro revision, bool trabajo)
    {
        var t = Tramo() with { Motivo = motivo, Recorrido = ruta, ManipulaEquipos = manipula };
        var fila = Revisar(t)!.Single();
        fila.Revision.Should().Be(revision);
        fila.MatrizDisponible.Should().BeFalse();
        fila.RevisarDocumentacionDeTrabajo.Should().Be(trabajo);
    }

    [Fact]
    public void La_paralizacion_prevalece_y_no_borra_la_necesidad_de_revisar_la_documentacion()
    {
        var t = Tramo() with { ManipulaEquipos = true };
        var fila = RevisarRecorridoCentro.Simular(new([t]), Inicio, Inicio.AddHours(8), [_zona], [], [], [],
            new HashSet<Guid> { _zona.Id }, default)!.Single();
        fila.Revision.Should().Be(RevisionTramoCentro.ZonaParalizada);
        fila.RevisarDocumentacionDeTrabajo.Should().BeTrue();
    }

    [Fact]
    public void No_devuelve_un_recorrido_parcial_si_una_zona_o_franja_no_es_valida()
    {
        var t = Tramo();
        var segundo = t with { DesdeUtc = t.HastaUtc, HastaUtc = Inicio.AddHours(2) };
        Revisar(t, segundo)!.Should().HaveCount(2);
        Revisar(t, t).Should().BeNull();
        Revisar(t, segundo with { HastaUtc = Inicio.AddHours(9) }).Should().BeNull();
        Revisar(t, segundo with { ZonaId = Guid.NewGuid() }).Should().BeNull();
        Revisar(t, segundo with { Motivo = (MotivoTramoCentro)999 }).Should().BeNull();
        Revisar(t with { Motivo = default }).Should().BeNull();
        Revisar(t with { Recorrido = default }).Should().BeNull();
        Revisar(t with { ManipulaEquipos = null }).Should().BeNull();
        _zona.Retirar(Guid.NewGuid(), Inicio.AddHours(2));
        Revisar(t with { VersionZona = _zona.Version }).Should().BeNull();
    }
}
