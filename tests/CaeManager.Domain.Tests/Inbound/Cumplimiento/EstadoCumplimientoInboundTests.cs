using CaeManager.Domain.Inbound.Cumplimiento;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Inbound.Cumplimiento;

public class EstadoCumplimientoInboundTests
{
    private static readonly DateOnly Hoy = new(2026, 12, 10);

    private static EstadoCumplimientoInbound Nuevo() =>
        new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());

    [Fact]
    public void La_revision_ordena_los_cambios_del_mismo_dia_y_no_avanza_al_repetir_el_mismo_valor()
    {
        var actual = Nuevo();
        var ayer = Hoy.AddDays(-1);

        var primero = actual.Aplicar("NoApto", "Vencido", ayer, Hoy);
        primero.Should().NotBeNull();
        actual.Revision.Should().Be(1);
        actual.Aplicar("NoApto", "Vencido", ayer, Hoy).Should().BeNull();
        actual.Revision.Should().Be(1);

        var segundo = actual.Aplicar("Apto", null, Hoy.AddDays(30), Hoy);
        segundo.Should().NotBeNull();
        actual.Revision.Should().Be(2);
        primero!.EstadoCumplimientoId.Should().Be(actual.Id);
        primero.Revision.Should().Be(1);
        primero.FechaEfecto.Should().Be(Hoy);
        primero.Estado.Should().Be("NoApto");
        primero.Causa.Should().Be("Vencido");
        primero.Vencimiento.Should().Be(ayer);
        segundo!.Revision.Should().Be(2);
        segundo.FechaEfecto.Should().Be(Hoy);
        segundo.Estado.Should().Be("Apto");
        segundo.Causa.Should().BeNull();
        segundo.Vencimiento.Should().Be(Hoy.AddDays(30));
    }

    [Fact]
    public void Retirar_el_requisito_registra_una_sola_transicion_sin_estado_causa_ni_vencimiento()
    {
        var actual = Nuevo();
        actual.Aplicar("NoApto", "Vencido", Hoy.AddDays(-1), Hoy);
        var manana = Hoy.AddDays(1);

        var retirada = actual.Aplicar(null, null, null, manana);

        retirada.Should().NotBeNull();
        retirada!.Revision.Should().Be(2);
        retirada.FechaEfecto.Should().Be(manana);
        retirada.Estado.Should().BeNull();
        retirada.Causa.Should().BeNull();
        retirada.Vencimiento.Should().BeNull();
        actual.Estado.Should().BeNull();
        actual.Causa.Should().BeNull();
        actual.Vencimiento.Should().BeNull();
        actual.Aplicar(null, null, null, manana).Should().BeNull();
        actual.Revision.Should().Be(2);
    }

    [Fact]
    public void Al_detectar_informacion_de_salud_se_borran_la_causa_y_el_vencimiento_anteriores()
    {
        var actual = Nuevo();
        var ayer = Hoy.AddDays(-1);
        actual.Aplicar("NoApto", "Vencido", ayer, Hoy);

        var cambio = actual.Aplicar("NoApto", "Vencido", ayer, Hoy, revelaSalud: true);

        cambio.Should().BeNull();
        actual.Estado.Should().Be("NoApto");
        actual.Causa.Should().BeNull();
        actual.Vencimiento.Should().BeNull();
        actual.SoloEstadoActual.Should().BeTrue();
        actual.Revision.Should().Be(2);
    }

    [Fact]
    public void La_proteccion_de_salud_se_activa_incluso_sin_cambio_de_estado_y_persiste_tras_la_retirada()
    {
        var actual = Nuevo();
        actual.Aplicar("Apto", null, null, Hoy);

        actual.Aplicar("Apto", null, null, Hoy, revelaSalud: true).Should().BeNull();
        actual.SoloEstadoActual.Should().BeTrue();
        actual.Revision.Should().Be(2);

        actual.Aplicar("NoApto", "Vencido", Hoy.AddDays(-1), Hoy).Should().BeNull();
        actual.Estado.Should().Be("NoApto");
        actual.Causa.Should().BeNull();
        actual.Vencimiento.Should().BeNull();
        actual.Revision.Should().Be(3);
        actual.Aplicar("NoApto", "SinDocumentoValidado", null, Hoy).Should().BeNull();
        actual.Revision.Should().Be(3);

        actual.Aplicar(null, null, null, Hoy).Should().BeNull();
        actual.Estado.Should().BeNull();
        actual.SoloEstadoActual.Should().BeTrue();
        actual.Revision.Should().Be(4);

        actual.Aplicar("Apto", null, Hoy.AddDays(30), Hoy.AddDays(1)).Should().BeNull();
        actual.SoloEstadoActual.Should().BeTrue();
        actual.Vencimiento.Should().BeNull();
        actual.Revision.Should().Be(5);
    }
}
