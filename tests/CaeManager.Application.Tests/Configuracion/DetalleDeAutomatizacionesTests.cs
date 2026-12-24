using CaeManager.Application.Configuracion;
using CaeManager.Application.Configuracion.Queries.ObtenerEstadoAutomatizaciones;
using CaeManager.Application.Tests.Reportes;
using CaeManager.Domain.Configuracion;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Configuracion;

public class DetalleDeAutomatizacionesTests
{
    [Theory]
    [InlineData(DetalleFalloResumenVencimientos.CodigoEnvio)]
    [InlineData(DetalleFalloResumenVencimientos.CodigoCiclo)]
    [InlineData(DetalleFalloResumenVencimientos.CodigoSinDestinatarios)]
    public async Task La_consulta_oculta_el_detalle_antiguo_y_proyecta_solo_el_codigo_seguro_del_resumen(string codigo)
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

        var detalle = codigo switch
        {
            DetalleFalloResumenVencimientos.CodigoEnvio => DetalleFalloResumenVencimientos.DeEnvios(Guid.NewGuid(), 2),
            DetalleFalloResumenVencimientos.CodigoCiclo => DetalleFalloResumenVencimientos.DeCiclo(Guid.NewGuid()),
            _ => DetalleFalloResumenVencimientos.CodigoSinDestinatarios
        };
        resumen.RegistrarEjecucion(DateTime.UtcNow, false, detalle);
        var actual = await consulta.Handle(new ObtenerEstadoAutomatizacionesQuery(), CancellationToken.None);
        actual.Single(t => t.Id == resumen.TrabajoId).UltimoMensajeError.Should().Be(codigo);
    }

    /// <summary>El resumen sale a las 7:00 de Madrid: el ciclo siguiente no depende de a qué hora fue la última ejecución.</summary>
    [Theory]
    [InlineData("2026-12-24T06:00:05Z", "2026-12-25T06:00:00Z")] // A su hora.
    [InlineData("2026-12-24T09:00:00Z", "2026-12-25T06:00:00Z")] // Arranque a las 10:00.
    [InlineData("2026-12-24T23:30:00Z", "2026-12-25T06:00:00Z")] // 00:30 del día 25 en Madrid: ese mismo día.
    [InlineData("2026-10-24T05:00:05Z", "2026-10-25T06:00:00Z")] // Acaba el horario de verano.
    [InlineData("2027-03-27T06:00:05Z", "2027-03-28T05:00:00Z")] // Empieza el horario de verano.
    public async Task El_proximo_ciclo_del_resumen_son_las_7_de_Madrid(string ultima, string proximo)
    {
        var contexto = new ConfiguracionQueryContextFalso();
        var resumen = new EstadoAutomatizacion(CatalogoAutomatizaciones.AlertasVencimientoDiarias);
        resumen.RegistrarEjecucion(DateTimeOffset.Parse(ultima).UtcDateTime, true);
        contexto.ListaEstadosAutomatizacion.Add(resumen);

        var trabajos = await new ObtenerEstadoAutomatizacionesQueryHandler(contexto)
            .Handle(new ObtenerEstadoAutomatizacionesQuery(), CancellationToken.None);

        trabajos.Single(t => t.Id == resumen.TrabajoId).ProximoCicloUtc.Should().Be(DateTimeOffset.Parse(proximo).UtcDateTime);
    }

    [Fact]
    public async Task El_proximo_ciclo_de_un_trabajo_con_cadencia_se_cuenta_desde_la_ultima_ejecucion_y_sin_cadencia_no_hay()
    {
        var ultima = new DateTime(2026, 12, 24, 9, 0, 0, DateTimeKind.Utc);
        var contexto = new ConfiguracionQueryContextFalso();
        foreach (var id in new[] { CatalogoAutomatizaciones.VigilanciaVisitasUrgentes, CatalogoAutomatizaciones.IngestaCorreoM365 })
        {
            var estado = new EstadoAutomatizacion(id);
            estado.RegistrarEjecucion(ultima, true);
            contexto.ListaEstadosAutomatizacion.Add(estado);
        }

        var trabajos = await new ObtenerEstadoAutomatizacionesQueryHandler(contexto)
            .Handle(new ObtenerEstadoAutomatizacionesQuery(), CancellationToken.None);

        trabajos.Single(t => t.Id == CatalogoAutomatizaciones.VigilanciaVisitasUrgentes).ProximoCicloUtc.Should().Be(ultima.AddHours(1));
        trabajos.Single(t => t.Id == CatalogoAutomatizaciones.IngestaCorreoM365).ProximoCicloUtc.Should().BeNull();
        trabajos.Single(t => t.Id == CatalogoAutomatizaciones.AlertasVencimientoDiarias).ProximoCicloUtc.Should().BeNull("aún no se ha ejecutado");
    }
}
