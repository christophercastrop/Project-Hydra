using FluentAssertions;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

public partial class SenalesInboundBajoRuntimeTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Un_Documento_de_un_tipo_que_no_se_pide_no_avisa_a_ese_Tenant_TCE_y_si_a_quien_lo_pide(bool deEmpresa)
    {
        await using (var contexto = Contexto(_tce.Id))
        {
            var centro = contexto.ContratosAcceso.Single(c => c.Id == _contrato).CentroId;
            await PedidosDelCentroDePrueba.RetirarAsync(contexto, centro);
        }
        var documento = deEmpresa ? _deEmpresa : _deAna;

        await SenalarAsync(_tec.Id, _usuarioTec, documento);

        (await SenalesAsync()).Should().BeEquivalentTo(new[]
        {
            new Senal(_otroTce.Id, _tec.Id, _deOtroTce, DocumentoSubido, documento, false),
        });
    }
}
