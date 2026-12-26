using CaeManager.Application.Dashboard.Catalogo;
using CaeManager.Application.Dashboard.Queries;
using CaeManager.Domain.Configuracion;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Dashboard;

/// <summary>
/// Una preferencia guardada es un contrato persistido: guarda códigos de KPI, y el
/// catálogo puede retirar uno después. <c>"ope.ocupacion-gestores"</c> (ocupación por
/// Gestor CAE) se retiró con preferencias ya guardadas que lo contienen; el Dashboard
/// tiene que seguir cargándolas, sin el código retirado y sin lanzar.
/// </summary>
public class ObtenerPreferenciaDashboardQueryHandlerTests
{
    private const string CodigoRetirado = "ope.ocupacion-gestores";
    private const string CodigoAutomaticoVsManualRetirado = "ia.automatico-vs-manual";
    private const string CodigoFacturacionEstimadaRetirado = "fact.estimado-mes-actual";

    private sealed class RepositorioFalso(PreferenciaDashboardUsuario? preferencia) : IPreferenciaDashboardUsuarioRepository
    {
        public Task<PreferenciaDashboardUsuario?> ObtenerPorUsuarioIdAsync(Guid usuarioId, CancellationToken cancellationToken = default) =>
            Task.FromResult(preferencia?.UsuarioId == usuarioId ? preferencia : null);

        public void Agregar(PreferenciaDashboardUsuario preferencia) => throw new NotSupportedException("una lectura no escribe");
    }

    private static Task<IReadOnlyList<string>> Cargar(Guid usuarioId, string? rol, params string[] codigosGuardados) =>
        new ObtenerPreferenciaDashboardQueryHandler(
                new CurrentUserServiceFalso(usuarioId, rol),
                new RepositorioFalso(new PreferenciaDashboardUsuario(usuarioId, codigosGuardados)))
            .Handle(new ObtenerPreferenciaDashboardQuery(), CancellationToken.None);

    [Fact]
    public async Task Una_preferencia_guardada_con_el_KPI_de_ocupacion_carga_sin_el_y_conserva_el_resto_en_orden()
    {
        var usuario = Guid.NewGuid();

        var seleccion = await Cargar(usuario, "CoordinadorCae",
            CatalogoKpis.HorasPorCliente, CodigoRetirado, CatalogoKpis.PalancaIa);

        seleccion.Should().Equal(CatalogoKpis.HorasPorCliente, CatalogoKpis.PalancaIa);
    }

    [Fact]
    public async Task Una_preferencia_guardada_con_el_KPI_automatico_vs_manual_carga_sin_el_y_conserva_el_resto_en_orden()
    {
        var seleccion = await Cargar(Guid.NewGuid(), "GestorCae",
            CatalogoKpis.PalancaIa, CodigoAutomaticoVsManualRetirado, CatalogoKpis.HorasPorCliente);

        seleccion.Should().Equal(CatalogoKpis.PalancaIa, CatalogoKpis.HorasPorCliente);
    }

    [Fact]
    public async Task Direccion_CAE_conserva_en_orden_los_indicadores_que_acompañaban_a_la_facturacion_estimada()
    {
        var seleccion = await Cargar(Guid.NewGuid(), "DireccionCae",
            CatalogoKpis.CosteMesActualIa, CodigoFacturacionEstimadaRetirado, CatalogoKpis.FalsosAvisos);

        seleccion.Should().Equal(CatalogoKpis.CosteMesActualIa, CatalogoKpis.FalsosAvisos);
    }

    [Fact]
    public async Task Una_preferencia_que_solo_tenia_el_KPI_de_ocupacion_cae_en_el_conjunto_por_defecto_del_rol()
    {
        var usuario = Guid.NewGuid();

        var seleccion = await Cargar(usuario, "DireccionCae", CodigoRetirado);

        seleccion.Should().Equal(CatalogoKpis.KpisPorDefectoPorRol("DireccionCae"),
            "una selección que se queda vacía al filtrar no puede dejar el Dashboard en blanco");
        seleccion.Should().NotContain(CodigoRetirado);
    }

    [Theory]
    [InlineData("DireccionCae", CodigoRetirado)]
    [InlineData("CoordinadorCae", CodigoRetirado)]
    [InlineData("GestorCae", CodigoRetirado)]
    [InlineData(null, CodigoRetirado)]
    [InlineData("DireccionCae", CodigoAutomaticoVsManualRetirado)]
    [InlineData("CoordinadorCae", CodigoAutomaticoVsManualRetirado)]
    [InlineData("GestorCae", CodigoAutomaticoVsManualRetirado)]
    [InlineData(null, CodigoAutomaticoVsManualRetirado)]
    [InlineData("DireccionCae", CodigoFacturacionEstimadaRetirado)]
    public void El_codigo_retirado_no_esta_en_el_catalogo_ni_en_ningun_conjunto_por_defecto(string? rol, string codigoRetirado)
    {
        CatalogoKpis.Todos.Select(k => k.Codigo).Should().NotContain(codigoRetirado,
            "reutilizar el código resucitaría, con otro significado, las preferencias que aún lo guardan");
        CatalogoKpis.KpisPorDefectoPorRol(rol).Should().NotContain(codigoRetirado);
        CatalogoKpis.KpisPorDefectoPorRol(rol).Should().OnlyContain(c => CatalogoKpis.Todos.Any(k => k.Codigo == c),
            "un conjunto por defecto que nombra un KPI inexistente se filtraría en silencio en la página");
    }

    /// <summary>
    /// «Indicadores de IA y BPO» solo pinta las categorías Ia, Operativa y Fricción. Un conjunto por defecto sin
    /// ninguno de ellos deja la pantalla vacía y sin pulso para quien no personalizó nada (Administrador y Consulta
    /// llegan a ella y no tienen rama propia).
    /// </summary>
    [Theory]
    [InlineData("Administrador")]
    [InlineData("DireccionCae")]
    [InlineData("CoordinadorCae")]
    [InlineData("GestorCae")]
    [InlineData("Consulta")]
    [InlineData(null)]
    public void El_conjunto_por_defecto_de_cada_rol_incluye_algun_KPI_visible_en_Indicadores_de_IA_y_BPO(string? rol)
    {
        CategoriaKpi[] visibles = [CategoriaKpi.Ia, CategoriaKpi.Operativa, CategoriaKpi.Friccion];

        CatalogoKpis.KpisPorDefectoPorRol(rol)
            .Select(c => CatalogoKpis.Todos.Single(k => k.Codigo == c))
            .Should().Contain(k => visibles.Contains(k.Categoria));
    }
}
