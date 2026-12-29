using CaeManager.Application.Inbound.AccesoFisico.Comprobar;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Tests.Clientes;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.AccesoFisico;

public partial class ComprobarCredencialTests
{
    [Fact]
    public async Task Suspension_informa_sin_ampliar_identidad_y_reanudar_recupera_el_pase()
    {
        EnRegla();
        var token = Token();
        var antes = await ComprobarOk(token);
        antes.Resultado.Should().Be(ResultadoComprobacionCredencial.Autorizado);
        _contrato.Suspender();

        var dto = await ComprobarOk(token);
        dto.Resultado.Should().Be(ResultadoComprobacionCredencial.NoAutorizado);
        dto.HayContratoSuspendido.Should().BeTrue();
        System.Text.Json.JsonSerializer.Serialize(dto).Should().Contain(nameof(dto.HayContratoSuspendido));
        System.Text.Json.JsonSerializer.Serialize(antes).Should().NotContain(nameof(dto.HayContratoSuspendido));
        dto.DocumentoIdentidad.Should().Be("****678Z");
        dto.TrabajadorId.Should().BeNull();
        dto.ContratoAccesoId.Should().BeNull();
        dto.RequisitosPendientes.Should().BeEmpty();

        _contrato.Reanudar();
        (await ComprobarOk(token)).Should().BeEquivalentTo(antes);
    }

    [Fact]
    public async Task La_suspension_no_se_infiere_fuera_de_cartera_ni_tras_el_cierre_real()
    {
        EnRegla();
        _contrato.Suspender();
        var token = Token();
        var acotada = await ComprobarOk(token, ConPuerta(CapacidadInbound.ControlarAcceso, CapacidadInbound.ValidarInbound),
            usuario: Guid.NewGuid(), alcance: new AlcanceDatosServiceFalso(tieneAccesoTotal: false,
                clienteIdsVisibles: [Guid.NewGuid()], centroIdsVisibles: [_centro]));
        acotada.HayContratoSuspendido.Should().BeFalse();
        (await ComprobarOk(token)).HayContratoSuspendido.Should().BeTrue();
        _contrato.Finalizar(Hoy, Hoy);
        (await ComprobarOk(token)).HayContratoSuspendido.Should().BeFalse();
    }

    [Fact]
    public async Task La_suspension_del_contrato_sin_evidencia_del_Trabajador_no_se_le_atribuye()
    {
        EnRegla();
        _contrato.Suspender();
        _evidencias.Clear();
        var dto = await ComprobarOk(Token());
        dto.HayContratoSuspendido.Should().BeFalse();
        dto.Resultado.Should().Be(ResultadoComprobacionCredencial.NoAutorizado);
    }
}
