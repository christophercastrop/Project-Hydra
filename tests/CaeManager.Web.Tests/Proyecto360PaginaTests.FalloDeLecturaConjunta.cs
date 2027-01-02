using Bunit;
using CaeManager.Application.Proyectos.Queries.ObtenerTecnicosProyecto;
using CaeManager.Application.Trabajadores.Queries.ObtenerDocumentacionPorCentroDeTrabajador;
using CaeManager.Domain.Documentos;
using CaeManager.Web.Features.Proyectos.Pages;
using CaeManager.Web.Tests.Email;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CaeManager.Web.Tests;

public partial class Proyecto360PaginaTests
{
    [Fact]
    public async Task Si_fallan_el_lote_y_el_primer_tecnico_se_recupera_el_estado_del_segundo()
    {
        var registro = new RegistroQueCapturaTodo<ProyectoDetalle>();
        Services.AddSingleton<ILogger<ProyectoDetalle>>(registro);
        var segundo = Guid.NewGuid();
        _mediador.TecnicosAdicionales.Add(new TecnicoProyectoDto(
            Guid.NewGuid(), segundo, "López, Marta", new(2026, 6, 3), null, true));
        _mediador.EstadosPorTrabajador[segundo] = EstadoDocumento.Vencido;
        _mediador.FraccionDelTecnico = new FraccionCumplimiento(3, 5);
        var lote = _mediador.Retener(r => r is ObtenerDocumentacionPorCentroDeTrabajadorQuery { TrabajadorIdsAdicionales.Count: > 0 });
        var primero = _mediador.Retener(r => r is ObtenerDocumentacionPorCentroDeTrabajadorQuery q && q.TrabajadorId == TrabajadorActivoId);

        var cut = Renderizar(AbiertoId);
        await cut.InvokeAsync(() => lote.SetException(new InvalidOperationException("Fallo de la lectura conjunta")));
        await cut.InvokeAsync(() => primero.SetException(new InvalidOperationException("Fallo de la primera ficha")));

        cut.WaitForAssertion(() =>
        {
            var filas = cut.FindAll("[data-pieza=fila]");
            filas.Single(f => f.TextContent.Contains("Salas Moreno, Javier")).TextContent.Should()
                .Contain("Activo").And.NotContain(" de 5").And.NotContain("Sin asignar al Centro");
            filas.Single(f => f.TextContent.Contains("López, Marta")).TextContent.Should()
                .Contain("Vencido").And.Contain("3 de 5");
        });
        registro.DebeRegistrarDiagnostico("Falló la consulta por lote", nameof(InvalidOperationException))
            .Nivel.Should().Be(LogLevel.Warning);
        registro.DebeEstarLimpioDeDatosPersonales("Fallo de la lectura conjunta", "Fallo de la primera ficha");
    }
}
