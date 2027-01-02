using CaeManager.Infrastructure.Inbound.Autorizacion;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

public partial class LecturaInboundBajoRuntimeTests
{
    [Fact]
    public async Task La_baja_logica_de_la_Empresa_elegida_retira_su_lectura_y_el_indicador_del_resumen()
    {
        await using var contexto = Contexto(_lector.Id, _usuarioLector);
        var lector = new LectorDocumentosInboundEnBase(contexto);
        (await lector.AutorizacionDelContratoAsync(_vigente.Id))!.IncluyeDocumentosEmpresa.Should().BeTrue();
        (await lector.ArchivoAutorizadoAsync(_vigente.Id, _deEmpresa)).Should().NotBeNull();

        await using (var origen = Contexto(_contratista.Id))
        {
            var elegida = await origen.Empresas.SingleAsync(e => e.Id == _empresaPropia);
            elegida.MarcarComoEliminado(_usuarioContratista);
            await origen.SaveChangesAsync();
        }

        (await lector.AutorizacionDelContratoAsync(_vigente.Id))!.IncluyeDocumentosEmpresa.Should().BeFalse();
        (await lector.ArchivoAutorizadoAsync(_vigente.Id, _deEmpresa)).Should().BeNull();
        (await lector.DocumentosAutorizadosAsync(_vigente.Id)).Select(d => d.DocumentoId).Should().Equal(_deTrabajador);
    }
}
