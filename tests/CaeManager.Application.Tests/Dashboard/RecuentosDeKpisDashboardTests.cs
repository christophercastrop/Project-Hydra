using CaeManager.Application.Centros;
using CaeManager.Application.Dashboard;
using CaeManager.Application.Dashboard.Queries;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Application.Tests.Proyectos;
using CaeManager.Application.Tests.Reportes;
using CaeManager.Application.Visitas;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Visitas;
using FluentAssertions;

namespace CaeManager.Application.Tests.Dashboard;

/// <summary>
/// R-04: los recuentos agregados de los KPI de Inicio dan las cifras de la siembra, con y sin alcance, y 0 sin filas que
/// agrupar. Tenant y número de sentencias, contra PostgreSQL en <c>RecuentosDeKpisDeInicioBajoRlsTests</c>.
/// </summary>
public class RecuentosDeKpisDashboardTests
{
    [Fact]
    public async Task Sin_Trabajadores_Centros_ni_Visitas_los_recuentos_valen_cero()
    {
        var kpis = await Handler(new MundoAcreditaciones(), new VisitasFalsas(), new AlcanceDatosServiceFalso())
            .Handle(new ObtenerKpisDashboardQuery(), CancellationToken.None);

        Recuentos(kpis).Should().Equal(0, 0, 0, 0, 0, 0);
    }

    private static int[] Recuentos(KpisDashboardDto kpis) =>
        [kpis.TrabajadoresActivos, kpis.TrabajadoresNuevosEsteMes, kpis.Centros, kpis.ClientesEmpresarialesEnAlcance,
            kpis.VisitasProgramadas, kpis.VisitasUrgentes];

    [Theory]
    [InlineData(true, 3, 2, 3, 2, 4, 3)]
    [InlineData(false, 2, 1, 1, 1, 3, 2)]
    public async Task Los_dos_recuentos_de_cada_tabla_respetan_el_mismo_alcance(bool sinAcotar,
        int activos, int nuevos, int centros, int clientes, int programadas, int urgentes)
    {
        var (mundo, visitas, ids) = Sembrar();
        var alcance = sinAcotar ? new AlcanceDatosServiceFalso() : new AlcanceDatosServiceFalso(tieneAccesoTotal: false,
            clienteIdsVisibles: [ids.ClienteA1], trabajadorIdsVisibles: [ids.Nuevo, ids.Antiguo], centroIdsVisibles: [ids.CentroA1]);

        var kpis = await Handler(mundo, visitas, alcance).Handle(new ObtenerKpisDashboardQuery(), CancellationToken.None);

        // Sin acotar, los Clientes empresariales distintos de los tres Centros; acotado, la lista. Ni la Visita cancelada ni
        // la pasada; urgentes, las que empiezan antes del límite de aviso de 48 horas.
        Recuentos(kpis).Should().Equal(activos, nuevos, centros, clientes, programadas, urgentes);
    }

    private sealed record Ids(Guid ClienteA1, Guid CentroA1, Guid Nuevo, Guid Antiguo);

    /// <summary>
    /// Tres Centros de dos Clientes empresariales, tres Trabajadores (uno dado de alta hace dos meses) y cinco Visitas:
    /// mañana, dentro de diez días, en curso en otro Centro, cancelada y pasada.
    /// </summary>
    private static (MundoAcreditaciones Mundo, VisitasFalsas Visitas, Ids Ids) Sembrar()
    {
        var mundo = new MundoAcreditaciones();
        var hoy = DiaDeNegocio.Hoy();
        var clienteA1 = Guid.NewGuid();
        var clienteA2 = Guid.NewGuid();
        var centroA1 = new Centro(clienteA1, mundo.EmpresaId, "Fábrica");
        var centroA2 = new Centro(clienteA1, mundo.EmpresaId, "Almacén");
        var centroA3 = new Centro(clienteA2, mundo.EmpresaId, "Plató");
        mundo.CentrosContexto.ListaCentros.AddRange([centroA1, centroA2, centroA3]);

        var nuevo = mundo.Trabajador("12345678Z");
        var antiguo = mundo.Trabajador("87654321X");
        var enElCorte = mundo.Trabajador("11111111H");
        var alta = typeof(EntidadBase).GetProperty(nameof(EntidadBase.CreadoEnUtc))!;
        alta.SetValue(antiguo, DateTime.UtcNow.AddMonths(-2));
        var (anyo, mes) = CorteDeMesDeNegocio.MesDe(DateTime.UtcNow);
        alta.SetValue(enElCorte, CorteDeMesDeNegocio.InicioEnUtc(anyo, mes)); // justo en el corte: cuenta como nuevo

        var visitas = new VisitasFalsas();
        var cancelada = new Visita(centroA1.Id, hoy.AddDays(1), hoy.AddDays(1), notas: null);
        cancelada.Cancelar(DateTime.UtcNow, "Obra aplazada");
        visitas.Lista.AddRange([
            new Visita(centroA1.Id, hoy.AddDays(1), hoy.AddDays(1), notas: null),
            new Visita(centroA1.Id, hoy.AddDays(10), hoy.AddDays(10), notas: null),
            new Visita(centroA1.Id, hoy.AddDays(1), hoy.AddDays(5), notas: null), // empieza antes del límite y acaba después
            new Visita(centroA3.Id, hoy.AddDays(-1), hoy.AddDays(1), notas: null),
            cancelada,
            new Visita(centroA1.Id, hoy.AddDays(-5), hoy.AddDays(-3), notas: null)]);

        return (mundo, visitas, new Ids(clienteA1, centroA1.Id, nuevo.Id, antiguo.Id));
    }

    private static ObtenerKpisDashboardQueryHandler Handler(MundoAcreditaciones mundo, VisitasFalsas visitas, AlcanceDatosServiceFalso alcance)
    {
        var configuracion = new ConfiguracionQueryContextFalso();
        configuracion.ListaParametrosSistema.Add(new ParametroSistema(30, 7, horasAvisoVisita: 48, horasCriticasVisita: 24));
        var empresas = new EmpresasQueryContextFalso();
        var proyectos = new ProyectosQueryContextFalso();
        var calculo = new CalculoEstadoCentroService(mundo.CentrosContexto, mundo.DocumentosContexto,
            mundo.TiposDocumentoContexto, mundo.TrabajadoresContexto, mundo.AsignacionesContexto,
            configuracion, empresas, proyectos, proyectos);
        var acceso = new EvaluacionDeAccesoPorCentroService(mundo.CentrosContexto, mundo.TiposDocumentoContexto,
            mundo.TrabajadoresContexto, mundo.AsignacionesContexto, mundo.DocumentosContexto, alcance);
        return new ObtenerKpisDashboardQueryHandler(mundo.CentrosContexto, configuracion,
            mundo.DocumentosContexto, mundo.TrabajadoresContexto, visitas, alcance, calculo, acceso,
            empresas, mundo.TiposDocumentoContexto, proyectos, mundo.AsignacionesContexto);
    }

    private sealed class VisitasFalsas : IVisitasQueryContext
    {
        public List<Visita> Lista { get; } = [];
        public IQueryable<Visita> Visitas => new TestAsyncQueryable<Visita>(Lista.AsQueryable());
        public IQueryable<VisitaTrabajador> VisitasTrabajadores =>
            new TestAsyncQueryable<VisitaTrabajador>(Array.Empty<VisitaTrabajador>().AsQueryable());
    }
}
