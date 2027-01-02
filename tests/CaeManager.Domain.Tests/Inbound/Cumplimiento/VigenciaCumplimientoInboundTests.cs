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
    public void La_revision_anticipada_no_adelanta_la_cobertura_y_la_tardia_no_la_retrotrae()
    {
        var anticipada = VigenciaCumplimientoInbound.Observar(_contrato, Inicio.AddDays(-2), null, null)!;
        anticipada.Cubre(Inicio.AddDays(-1)).Should().BeFalse();
        anticipada.Cubre(Inicio).Should().BeTrue();

        var efecto = Inicio.AddDays(2);
        _contrato.Renovar(Inicio.AddDays(8), Guid.NewGuid(), DiaDeNegocio.InicioEnUtc(efecto));
        var renovada = VigenciaCumplimientoInbound.Observar(_contrato, efecto, anticipada, null)!;
        renovada.InicioCobertura.Should().Be(Inicio);
        anticipada.Cubre(efecto.AddDays(-1)).Should().BeTrue();
        renovada.Cubre(efecto.AddDays(-1)).Should().BeFalse();
        renovada.Cubre(efecto).Should().BeTrue();
    }

    [Fact]
    public void Una_revision_futura_o_de_otro_contrato_se_rechaza_incluso_si_coincide_el_fin()
    {
        var revision = VigenciaCumplimientoInbound.Observar(_contrato, Inicio, null, null)!;
        var otro = ContratoAcceso.Crear(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Inicio, Inicio.AddDays(4), null);

        Action futura = () => VigenciaCumplimientoInbound.Observar(_contrato, Inicio.AddDays(-1), revision, null);
        Action ajena = () => VigenciaCumplimientoInbound.Observar(otro, Inicio, revision, null);
        futura.Should().Throw<InvalidOperationException>();
        ajena.Should().Throw<InvalidOperationException>();
        VigenciaCumplimientoInbound.Observar(_contrato, Inicio, revision, null).Should().BeNull();
    }

    [Fact]
    public void Renovar_tras_un_hueco_y_reanudar_no_rellena_los_dias_sin_cobertura()
    {
        var primera = VigenciaCumplimientoInbound.Observar(_contrato, Inicio, null, null)!;
        var hueco = Inicio.AddDays(5);
        _contrato.VigenteEn(hueco).Should().BeFalse();
        _contrato.Renovar(Inicio.AddDays(12), Guid.NewGuid(), DiaDeNegocio.InicioEnUtc(Inicio.AddDays(6)));
        var segunda = VigenciaCumplimientoInbound.Observar(_contrato, Inicio.AddDays(6), primera, null)!;
        var pausa = Inicio.AddDays(7);
        _contrato.Suspender();
        _contrato.VigenteEn(pausa).Should().BeFalse();
        ContratoAcceso.EstaVigenteEn(pausa).Compile()(_contrato).Should().BeFalse();
        var corte = VigenciaCumplimientoInbound.Observar(_contrato, pausa, segunda, null);
        corte.Should().NotBeNull();
        VigenciaCumplimientoInbound.Observar(_contrato, pausa.AddDays(1), corte, null).Should().BeNull();
        _contrato.Reanudar();
        var vuelta = pausa.AddDays(2);
        var tercera = VigenciaCumplimientoInbound.Observar(_contrato, vuelta, corte, null)!;
        tercera.InicioCobertura.Should().Be(vuelta);
        _contrato.VigenteEn(vuelta).Should().BeTrue();
        var historial = new[] { primera, segunda, corte!, tercera };
        bool Cubre(int dia) => historial.Last(v => v.FechaEfecto <= Inicio.AddDays(dia)).Cubre(Inicio.AddDays(dia));
        Enumerable.Range(4, 6).Select(Cubre).Should().Equal(true, false, true, false, false, true);
    }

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
