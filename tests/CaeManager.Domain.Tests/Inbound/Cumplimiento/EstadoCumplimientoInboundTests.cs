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

    [Theory]
    [InlineData(nameof(EstadoCumplimientoInbound.ContratoAccesoId))]
    [InlineData(nameof(EstadoCumplimientoInbound.ParticipacionId))]
    [InlineData(nameof(EstadoCumplimientoInbound.EmpresaContratistaId))]
    [InlineData(nameof(EstadoCumplimientoInbound.TipoDocumentoId))]
    public void Aplicar_rechaza_cada_identificador_obligatorio_vacio(string vacio)
    {
        Guid Id(string campo) => campo == vacio ? Guid.Empty : Guid.NewGuid();
        var actual = new EstadoCumplimientoInbound(Id(nameof(EstadoCumplimientoInbound.ContratoAccesoId)),
            Id(nameof(EstadoCumplimientoInbound.ParticipacionId)), Id(nameof(EstadoCumplimientoInbound.EmpresaContratistaId)),
            Guid.NewGuid(), Id(nameof(EstadoCumplimientoInbound.TipoDocumentoId)));

        var aplicar = () => actual.Aplicar("Apto", null, null, Hoy);

        aplicar.Should().Throw<InvalidOperationException>();
        actual.Estado.Should().BeNull();
        actual.Revision.Should().Be(0);
    }

    [Fact]
    public void El_identificador_de_Trabajador_vacio_representa_a_la_Empresa_contratista()
    {
        var actual = new EstadoCumplimientoInbound(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.Empty, Guid.NewGuid());

        actual.Aplicar("Apto", null, null, Hoy).Should().NotBeNull();
        actual.Estado.Should().Be("Apto");
    }

    [Theory]
    [InlineData("Vencido", false, false)]
    [InlineData(null, true, false)]
    [InlineData("Vencido", true, true)]
    public void Retirar_con_causa_o_vencimiento_falla_antes_de_modificar_la_proyeccion(
        string? causa, bool conVencimiento, bool revelaSalud)
    {
        var actual = Nuevo();
        actual.Aplicar("Apto", null, Hoy, Hoy);

        var retirar = () => actual.Aplicar(null, causa, conVencimiento ? Hoy : null, Hoy, revelaSalud);

        retirar.Should().Throw<ArgumentException>();
        actual.Estado.Should().Be("Apto");
        actual.Causa.Should().BeNull();
        actual.Vencimiento.Should().Be(Hoy);
        actual.SoloEstadoActual.Should().BeFalse();
        actual.Revision.Should().Be(1);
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

    [Fact]
    public void La_nueva_cobertura_no_reabre_el_historial_de_salud_aunque_se_repita_el_estado()
    {
        var actual = Nuevo();
        actual.Aplicar("NoApto", "Vencido", Hoy, Hoy, revelaSalud: true).Should().BeNull();
        actual.InterrumpirCobertura();
        actual.Estado.Should().BeNull();
        actual.Aplicar("NoApto", "Vencido", Hoy, Hoy.AddDays(2)).Should().BeNull();
        var revision = actual.Revision;
        actual.Aplicar("NoApto", "Vencido", Hoy, Hoy.AddDays(3)).Should().BeNull();
        actual.Revision.Should().Be(revision);
        actual.SoloEstadoActual.Should().BeTrue();
        actual.Causa.Should().BeNull();
        actual.Vencimiento.Should().BeNull();
    }
}
