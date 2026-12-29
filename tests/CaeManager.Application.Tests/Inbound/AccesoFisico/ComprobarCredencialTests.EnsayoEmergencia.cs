using CaeManager.Application.Inbound.AccesoFisico.Comprobar;
using CaeManager.Application.Inbound.AccesoFisico.Registrar;
using CaeManager.Domain.Inbound.AccesoFisico;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.AccesoFisico;

public partial class ComprobarCredencialTests
{
    [Fact]
    public async Task Ensayo_emergencia_cierra_la_estancia_sin_carne_y_solo_el_nuevo_permite_reentrar()
    {
        EnRegla();
        var anterior = Token();
        (await Entrar(anterior)).EsExitoso.Should().BeTrue();
        var abierta = _registros.Filas.Single().Id;

        _firmante.RetirarTodo();
        (await ComprobarOk(anterior)).Should().BeEquivalentTo(ComprobacionCredencialDto.NoValida);
        (await Salir(anterior)).Error.Should().Be(RegistroAccesoErrores.CredencialNoValida);
        _registros.Filas.Should().ContainSingle();
        (await SalirSinCarne(abierta)).EsExitoso.Should().BeTrue();
        _registros.Filas.Last().Medio.Should().Be(MedioRegistroAcceso.Manual);
        (await SalirSinCarne(abierta)).Error.Should().Be(RegistroAccesoErrores.SinEntradaAbierta);

        var nuevo = Token();
        (await Entrar(anterior)).Error.Should().Be(RegistroAccesoErrores.CredencialNoValida);
        (await Entrar(nuevo)).EsExitoso.Should().BeTrue();
        (await Salir(nuevo)).EsExitoso.Should().BeTrue();
        _registros.Filas.Select(f => f.Tipo).Should().Equal(TipoRegistroAcceso.Entrada, TipoRegistroAcceso.Salida,
            TipoRegistroAcceso.Entrada, TipoRegistroAcceso.Salida);
    }
}
