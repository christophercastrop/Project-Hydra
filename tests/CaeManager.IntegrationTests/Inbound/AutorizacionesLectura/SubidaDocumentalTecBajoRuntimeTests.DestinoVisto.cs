using CaeManager.Application.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Web.Features.Inbound.TenantTec.Servicios;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

public partial class SubidaDocumentalTecBajoRuntimeTests
{
    [Theory]
    [InlineData(AmbitoDocumentoRequisito.GeneralTec, false)]
    [InlineData(AmbitoDocumentoRequisito.EspecificoTce, true)]
    [InlineData(AmbitoDocumentoRequisito.EspecificoCentro, false)]
    [InlineData(AmbitoDocumentoRequisito.EspecificoCentro, true)]
    public async Task Un_destino_visto_distinto_dentro_del_mismo_Tenant_no_permite_crear_ni_renovar(
        AmbitoDocumentoRequisito pedido, bool conCentro)
    {
        var fila = await PrepararAsync(Tce, Tec, "Norte", "Ana", pedido: pedido);
        using var tenant = AmbitoTenantExplicito.Establecer(Tec.Id);
        await using var db = Runtime(Tec);
        await using var proveedor = Aplicacion(Tec);
        var distinto = new DestinatarioDocumento(Tce.Id, conCentro ? Guid.NewGuid() : null);
        distinto.Should().NotBe(fila.DestinoPropuesto);

        await RechazarAsync();
        (await db.Documentos.AnyAsync()).Should().BeFalse();

        await using (var ambito = proveedor.CreateAsyncScope())
        {
            var control = await SubirAsync(ambito.ServiceProvider, fila.Id, destino: fila.DestinoPropuesto);
            control.Resultado.Should().Be(ResultadoSubidaTec.Subido, control.Mensaje);
        }
        var original = await db.Documentos.AsNoTracking().SingleAsync();
        original.Destinatario.Should().Be(fila.DestinoPropuesto);

        await RechazarAsync();
        var conservado = await db.Documentos.AsNoTracking().SingleAsync();
        conservado.Id.Should().Be(original.Id);
        conservado.SustituidoEnUtc.Should().BeNull();
        conservado.Destinatario.Should().Be(fila.DestinoPropuesto);

        async Task RechazarAsync()
        {
            await using var ambito = proveedor.CreateAsyncScope();
            var respuesta = await SubirAsync(ambito.ServiceProvider, fila.Id, destino: distinto);
            respuesta.Resultado.Should().Be(ResultadoSubidaTec.Error);
            respuesta.ListaObsoleta.Should().BeTrue();
        }
    }
}
