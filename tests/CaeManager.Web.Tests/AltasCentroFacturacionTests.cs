using System.Globalization;
using Bunit;
using CaeManager.Application.Centros;
using CaeManager.Application.Dashboard;
using CaeManager.Application.Dashboard.Queries;
using CaeManager.Web.Features.Facturacion;
using CaeManager.Web.Features.Facturacion.Pages;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

public class AltasCentroFacturacionTests : BunitContext
{
    [Fact]
    public void Sin_linea_las_unidades_y_los_motivos_son_solo_los_del_tramo()
    {
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("es-ES");
        Services.AddLocalization();
        var tenant = Guid.NewGuid();
        var clienteEmpresarial = Guid.NewGuid();
        var inicio = CorteDeMesDeNegocio.InicioEnUtc(2027, 1);
        var fin = inicio.AddDays(10);
        var medida = new MedicionCuadroDireccion(0, 0, 0, 0, 3, 0, 0, [], new KpisDashboardDto(0, 0, 0, 0, 0, 0, 0, 0));
        var cifras = ObtenerCuadroDireccionQueryHandler.Cifras([medida], EstadoCifraMensual.Parcial, fin);
        var punto = new PuntoSerieCuadroDto(2027, 1, EstadoCifraMensual.Parcial, cifras, null)
        {
            AltasParaCobro =
            [
                new(clienteEmpresarial, "Norte", inicio, MotivoAltaCentro.SinActividad),
                new(clienteEmpresarial, "Sur", inicio.AddDays(1), MotivoAltaCentro.ActividadDesconocida),
                new(clienteEmpresarial, "Fuera", fin, MotivoAltaCentro.ActividadDesconocida),
            ],
        };
        var serie = new SerieCuadroDireccionDto([], [new SerieTenantCuadroDto(tenant, "Empresa", [punto])], 0);
        var modelo = FacturacionOperadorModelo.Construir(2027, 1, serie, new ConteoExtranjerosCobrablesDelMesDto(2027, 1, [], 0),
            null, [tenant], fin, new Dictionary<Guid, IReadOnlyList<TramoDeVigencia>> { [tenant] = [new(inicio, fin)] });
        var empresa = modelo.Empresas.Single();
        empresa.CentrosNuevos.Should().Be(1);
        empresa.ImportesOcultos.Should().BeTrue();
        var vista = Render<MotivosAltasCentro>(p => p.Add(c => c.Altas, empresa.AltasParaCobro));
        vista.FindAll("p").Select(p => p.TextContent).Should().Equal(
            "Se aplica a Norte la exención por baja sin actividad en el mes del alta o de la restauración. No se cobra el alta.",
            "El alta de Sur cuenta para el cobro porque no se ha podido comprobar si hubo actividad antes de la baja.");
    }
}
