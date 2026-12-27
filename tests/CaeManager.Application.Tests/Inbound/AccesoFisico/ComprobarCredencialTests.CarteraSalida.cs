using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AccesoFisico.Registrar;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.AccesoFisico;
using FluentAssertions;

namespace CaeManager.Application.Tests.Inbound.AccesoFisico;

public partial class ComprobarCredencialTests
{
    [Fact]
    public async Task El_Gestor_CAE_sin_el_Centro_en_cartera_no_consulta_la_clave_ni_registra_la_salida()
    {
        var entrada = EntradaYaRegistrada(_centro, _credencial.Id);
        _registros.Filas.Add(entrada);

        var resultado = await RegistrarSalidaComoGestorCae([Guid.NewGuid()]);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        _registros.Traza.Should().NotContain("clave").And.NotContain("guarda");
        _registros.Filas.Should().Equal(entrada);
    }

    [Fact]
    public async Task Si_el_Gestor_CAE_pierde_el_Centro_al_tomar_el_cerrojo_la_entrada_sigue_abierta()
    {
        var entrada = EntradaYaRegistrada(_centro, _credencial.Id);
        _registros.Filas.Add(entrada);
        var centros = new List<Guid> { Guid.NewGuid(), _centro };
        _registros.AlTomarElCerrojo = () => centros.Remove(_centro);

        var resultado = await RegistrarSalidaComoGestorCae(centros);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        _registros.Traza.Should().Contain("deshace").And.NotContain("guarda");
        _registros.Filas.Should().Equal(entrada);
    }

    [Fact]
    public async Task El_Gestor_CAE_con_el_Centro_en_cartera_registra_la_salida_de_la_entrada_abierta()
    {
        _registros.Filas.Add(EntradaYaRegistrada(_centro, _credencial.Id));

        var resultado = await RegistrarSalidaComoGestorCae([Guid.NewGuid(), _centro]);

        resultado.EsExitoso.Should().BeTrue();
        _registros.Filas.Select(f => f.Tipo).Should().Equal(TipoRegistroAcceso.Entrada, TipoRegistroAcceso.Salida);
        _registros.Filas[^1].CentroId.Should().Be(_centro);
    }

    private async Task<Result<RegistroAccesoDto>> RegistrarSalidaComoGestorCae(IReadOnlyList<Guid> centros)
    {
        var reloj = new RelojFijo(Ahora);
        using var relojDelFlujo = DiaDeNegocio.FijarRelojEnEsteFlujo(reloj);
        var usuario = new UsuarioLecturaInboundFalso(rol: "GestorCae", usuarioId: Guid.NewGuid());
        var cartera = new AlcanceDatosServiceFalso(
            tieneAccesoTotal: false, clienteIdsVisibles: [_cliente], centroIdsVisibles: centros);
        var handler = new RegistrarSalidaCommandHandler(
            _firmante, _credenciales, _asignaciones, _contratos, new EvidenciasFalsas(_evidencias), _plantillasConsulta,
            _tipos, cartera, usuario, new AutorizacionInbound(usuario), _registros, _registros, reloj);
        return await handler.Handle(new RegistrarSalidaCommand(Token(), _centro, Guid.NewGuid(), EntradaAbierta()), CancellationToken.None);
    }
}
