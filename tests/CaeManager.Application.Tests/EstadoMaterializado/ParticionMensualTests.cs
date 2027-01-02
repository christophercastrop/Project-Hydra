using CaeManager.Application.EstadoMaterializado;
using CaeManager.Domain.Documentos;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.EstadoMaterializado;

public sealed class ParticionMensualTests
{
    [Fact]
    public void La_lectura_materializada_no_mezcla_la_tolerancia_mensual_con_la_del_Centro_ni_con_los_vencidos()
    {
        var mensual = Guid.NewGuid();
        var contextual = Guid.NewGuid();
        var vencido = Guid.NewGuid();
        var sinBloqueo = Guid.NewGuid();
        var grupos = IdsPorEstadoLeido.De([
            (mensual, (short)EstadoDocumento.EnToleranciaMensual, 0, 0),
            (contextual, (short)EstadoDocumento.EnTolerancia, 0, 0),
            (vencido, (short)EstadoDocumento.Vencido, 1, 0),
            (sinBloqueo, (short)EstadoDocumento.Vencido, 1, 1)
        ]);

        grupos.EnToleranciaMensual.Should().Equal(mensual);
        grupos.Vencido.Should().Equal(vencido);
        grupos.VencidoSinBloqueo.Should().Equal(sinBloqueo);
        grupos.Vigente.Should().BeEmpty();
    }
}
