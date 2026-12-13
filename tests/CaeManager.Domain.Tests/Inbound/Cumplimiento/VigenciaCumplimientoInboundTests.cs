using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Cumplimiento;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Inbound.Cumplimiento;

public sealed class VigenciaCumplimientoInboundTests
{
    private static readonly DateOnly Inicio = new(2026, 3, 25);
    private readonly ContratoAcceso _contrato = ContratoAcceso.Crear(
        Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Inicio, Inicio.AddDays(4), null);

    [Fact]
    public void Dos_renovaciones_anticipadas_y_el_paso_a_indefinido_conservan_el_inicio()
    {
        var primera = VigenciaCumplimientoInbound.Observar(_contrato, Inicio, null, null)!;
        primera.Cubre(Inicio.AddDays(4)).Should().BeTrue();
        primera.Cubre(Inicio.AddDays(5)).Should().BeFalse();
        var anterior = primera;
        for (var i = 1; i <= 2; i++)
        {
            var dia = Inicio.AddDays(i);
            _contrato.Renovar(Inicio.AddDays(4 + i), Guid.NewGuid(), DiaDeNegocio.InicioEnUtc(dia));
            anterior = VigenciaCumplimientoInbound.Observar(_contrato, dia, anterior, null)!;
            anterior.Revision.Should().Be(i + 1);
            anterior.InicioCobertura.Should().Be(Inicio);
            VigenciaCumplimientoInbound.Observar(_contrato, dia, anterior, primera).Should().BeNull();
        }

        _contrato.Actualizar(null, CambioNotasContrato.Conservar, Guid.NewGuid(), DiaDeNegocio.InicioEnUtc(Inicio.AddDays(3)));
        var indefinida = VigenciaCumplimientoInbound.Observar(_contrato, Inicio.AddDays(3), anterior, null)!;
        indefinida.InicioCobertura.Should().Be(Inicio);
        indefinida.Cubre(DateOnly.MaxValue).Should().BeTrue();
    }

    [Theory]
    [InlineData(5, false)]
    [InlineData(6, true)]
    public void Solo_un_dia_completo_sin_cobertura_corta_el_arrastre(int desplazamiento, bool hayHueco)
    {
        var primera = VigenciaCumplimientoInbound.Observar(_contrato, Inicio, null, null)!;
        var dia = Inicio.AddDays(desplazamiento);
        _contrato.Renovar(dia.AddDays(2), Guid.NewGuid(), DiaDeNegocio.InicioEnUtc(dia));
        var nueva = VigenciaCumplimientoInbound.Observar(_contrato, dia, primera, null)!;
        nueva.InicioCobertura.Should().Be(hayHueco ? dia : Inicio);
        nueva.Cubre(dia.AddDays(-1)).Should().BeFalse();
    }

    [Fact]
    public void Corregir_una_errata_el_mismo_dia_respeta_la_cobertura_al_entrar()
    {
        var primera = VigenciaCumplimientoInbound.Observar(_contrato, Inicio, null, null)!;
        var dia = Inicio.AddDays(3);
        _contrato.Actualizar(Inicio, CambioNotasContrato.Conservar, Guid.NewGuid(), DiaDeNegocio.InicioEnUtc(dia));
        var errata = VigenciaCumplimientoInbound.Observar(_contrato, dia, primera, null)!;
        errata.Cubre(dia).Should().BeFalse();
        _contrato.Renovar(Inicio.AddDays(4), Guid.NewGuid(), DiaDeNegocio.InicioEnUtc(dia).AddMinutes(1));
        var corregida = VigenciaCumplimientoInbound.Observar(_contrato, dia, errata, primera)!;
        corregida.Revision.Should().Be(3);
        corregida.InicioCobertura.Should().Be(Inicio);
        corregida.Cubre(dia).Should().BeTrue();
    }
}
