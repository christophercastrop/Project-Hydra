using CaeManager.Application.Configuracion;
using CaeManager.Application.Configuracion.Queries.ObtenerEstadoAutomatizaciones;
using CaeManager.Application.Tests.Reportes;
using CaeManager.Domain.Configuracion;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Configuracion;

public class DetalleDeAutomatizacionesTests
{
    [Fact]
    public async Task La_consulta_oculta_el_detalle_antiguo_del_resumen_y_conserva_el_detalle_seguro()
    {
        var contexto = new ConfiguracionQueryContextFalso();
        var resumen = new EstadoAutomatizacion(CatalogoAutomatizaciones.AlertasVencimientoDiarias);
        resumen.RegistrarEjecucion(DateTime.UtcNow, false, "persona@example.test: buzón no disponible");
        var otra = new EstadoAutomatizacion(CatalogoAutomatizaciones.IngestaCorreoM365);
        otra.RegistrarEjecucion(DateTime.UtcNow, false, "Token caducado");
        contexto.ListaEstadosAutomatizacion.AddRange([resumen, otra]);
        var consulta = new ObtenerEstadoAutomatizacionesQueryHandler(contexto);

        var anterior = await consulta.Handle(new ObtenerEstadoAutomatizacionesQuery(), CancellationToken.None);
        anterior.Single(t => t.Id == resumen.TrabajoId).UltimoMensajeError.Should().BeNull();
        anterior.Single(t => t.Id == otra.TrabajoId).UltimoMensajeError.Should().Be("Token caducado");

        var detalle = DetalleFalloResumenVencimientos.DeEnvios(Guid.NewGuid(), 2);
        resumen.RegistrarEjecucion(DateTime.UtcNow, false, detalle);
        var actual = await consulta.Handle(new ObtenerEstadoAutomatizacionesQuery(), CancellationToken.None);
        actual.Single(t => t.Id == resumen.TrabajoId).UltimoMensajeError.Should().Be(detalle);
    }
}
