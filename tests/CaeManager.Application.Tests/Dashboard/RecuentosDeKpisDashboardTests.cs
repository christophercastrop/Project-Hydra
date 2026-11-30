using CaeManager.Application.Centros;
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
/// R-04: los recuentos de Trabajadores, Centros y Visitas de los KPI de Inicio salen agregados (una fila por tabla) y dan
/// las mismas cifras que contarlos por separado, con y sin alcance acotado, y 0 cuando no hay ninguna fila que agrupar.
/// El filtro de Tenant y el número de sentencias se prueban contra PostgreSQL en <c>RecuentosDeKpisDeInicioBajoRlsTests</c>.
/// </summary>
public class RecuentosDeKpisDashboardTests
{
    [Fact]
    public async Task Sin_Trabajadores_Centros_ni_Visitas_los_recuentos_valen_cero()
    {
        var kpis = await Handler(new MundoAcreditaciones(), new VisitasFalsas(), new AlcanceDatosServiceFalso())
            .Handle(new ObtenerKpisDashboardQuery(), CancellationToken.None);

        kpis.TrabajadoresActivos.Should().Be(0);
        kpis.TrabajadoresNuevosEsteMes.Should().Be(0);
        kpis.Centros.Should().Be(0);
        kpis.ClientesEmpresarialesEnAlcance.Should().Be(0);
        kpis.VisitasProgramadas.Should().Be(0);
        kpis.VisitasUrgentes.Should().Be(0);
    }

    [Fact]
    public async Task Sin_acotar_cuentan_todos_los_activos_y_los_Clientes_empresariales_distintos()
    {
        var (mundo, visitas, _) = Sembrar();

        var kpis = await Handler(mundo, visitas, new AlcanceDatosServiceFalso())
            .Handle(new ObtenerKpisDashboardQuery(), CancellationToken.None);

        kpis.TrabajadoresActivos.Should().Be(3);
        kpis.TrabajadoresNuevosEsteMes.Should().Be(2, "el antiguo se dio de alta hace dos meses");
        kpis.Centros.Should().Be(3);
        kpis.ClientesEmpresarialesEnAlcance.Should().Be(2, "tres Centros de dos Clientes empresariales");
        kpis.VisitasProgramadas.Should().Be(3, "ni la cancelada ni la pasada");
        kpis.VisitasUrgentes.Should().Be(2, "mañana y la que está en curso, con aviso de 48 horas");
    }

    [Fact]
    public async Task Con_alcance_acotado_los_dos_recuentos_de_cada_tabla_respetan_el_mismo_alcance()
    {
        var (mundo, visitas, ids) = Sembrar();
        var alcance = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [ids.ClienteA1],
            trabajadorIdsVisibles: [ids.Nuevo, ids.Antiguo], centroIdsVisibles: [ids.CentroA1]);

        var kpis = await Handler(mundo, visitas, alcance).Handle(new ObtenerKpisDashboardQuery(), CancellationToken.None);

        kpis.TrabajadoresActivos.Should().Be(2);
        kpis.TrabajadoresNuevosEsteMes.Should().Be(1);
        kpis.Centros.Should().Be(1);
        kpis.ClientesEmpresarialesEnAlcance.Should().Be(1, "con alcance acotado es la lista de Clientes empresariales");
        kpis.VisitasProgramadas.Should().Be(2, "las del Centro del alcance");
        kpis.VisitasUrgentes.Should().Be(1);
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
        mundo.Trabajador("11111111H");
        typeof(EntidadBase).GetProperty(nameof(EntidadBase.CreadoEnUtc))!.SetValue(antiguo, DateTime.UtcNow.AddMonths(-2));

        var visitas = new VisitasFalsas();
        var cancelada = new Visita(centroA1.Id, hoy.AddDays(1), hoy.AddDays(1), notas: null);
        cancelada.Cancelar(DateTime.UtcNow, "Obra aplazada");
        visitas.Lista.AddRange([
            new Visita(centroA1.Id, hoy.AddDays(1), hoy.AddDays(1), notas: null),
            new Visita(centroA1.Id, hoy.AddDays(10), hoy.AddDays(10), notas: null),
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
            empresas, mundo.TiposDocumentoContexto, proyectos);
    }

    private sealed class VisitasFalsas : IVisitasQueryContext
    {
        public List<Visita> Lista { get; } = [];
        public IQueryable<Visita> Visitas => new TestAsyncQueryable<Visita>(Lista.AsQueryable());
        public IQueryable<VisitaTrabajador> VisitasTrabajadores =>
            new TestAsyncQueryable<VisitaTrabajador>(Array.Empty<VisitaTrabajador>().AsQueryable());
    }
}
