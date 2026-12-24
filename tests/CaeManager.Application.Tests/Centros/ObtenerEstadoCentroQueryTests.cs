using CaeManager.Application.Centros;
using CaeManager.Application.Centros.Queries.ObtenerEstadoCentro;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Application.Tests.Proyectos;
using CaeManager.Application.Tests.Reportes;
using CaeManager.Application.Tests.TiposDocumento;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Documentos;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Centros;

/// <summary>
/// D-17: el estado del panel de Centro trae el MISMO cumplimiento que la lista (<c>CalcularCumplimientoAsync</c>), y
/// <c>null</c> —nada medido— cuando no hay Trabajador×TipoDocumento obligatorio aplicable. Fuera del alcance del usuario
/// la query devuelve null sin calcular nada, igual que si el Centro no existe o está eliminado, con alcance total o con
/// una cartera que todavía lista su id.
/// </summary>
public class ObtenerEstadoCentroQueryTests
{
    private static readonly Centro CentroVisible = new(Guid.NewGuid(), Guid.NewGuid(), "Planta Springfield");
    private static readonly Guid CentroId = CentroVisible.Id;

    private readonly CentrosSinEliminados _centros = new(CentroVisible);

    /// <summary>Los Centros que deja leer el filtro global: los eliminados no salen.</summary>
    private sealed class CentrosSinEliminados(params Centro[] centros) : ICentrosQueryContext
    {
        public List<Centro> Lista { get; } = [.. centros];

        public IQueryable<Centro> Centros =>
            new TestAsyncQueryable<Centro>(Lista.Where(c => !c.EstaEliminado).AsQueryable());

        public IQueryable<CanalGestionDocumental> CanalesGestionDocumental =>
            new TestAsyncQueryable<CanalGestionDocumental>(Array.Empty<CanalGestionDocumental>().AsQueryable());

        public IQueryable<CentroAlias> CentrosAlias =>
            new TestAsyncQueryable<CentroAlias>(Array.Empty<CentroAlias>().AsQueryable());
    }

    private sealed class CalculoFalso(FraccionCumplimiento? fraccion) : ICalculoEstadoCentroService
    {
        public int Llamadas { get; private set; }

        public Task<IReadOnlyDictionary<Guid, ResultadoEstadoCentro>> CalcularAsync(
            IReadOnlyList<Guid> centroIds, CancellationToken cancellationToken)
        {
            Llamadas++;
            return Task.FromResult<IReadOnlyDictionary<Guid, ResultadoEstadoCentro>>(
                new Dictionary<Guid, ResultadoEstadoCentro> { [CentroId] = new(EstadoCentro.Vigente, []) });
        }

        public Task<IReadOnlyDictionary<Guid, FraccionCumplimiento>> CalcularCumplimientoAsync(
            IReadOnlyList<Guid> centroIds, CancellationToken cancellationToken)
        {
            Llamadas++;
            IReadOnlyDictionary<Guid, FraccionCumplimiento> resultado = fraccion is null
                ? new Dictionary<Guid, FraccionCumplimiento>()
                : new Dictionary<Guid, FraccionCumplimiento> { [CentroId] = fraccion };
            return Task.FromResult(resultado);
        }

        public Task<IReadOnlyList<ParDocumentalExigido>> ObtenerParesExigidosAsync(
            IReadOnlyList<Guid> centroIds, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<ParDocumentalDeEmpresaExigido>> ObtenerParesDeEmpresaExigidosAsync(
            IReadOnlyList<Guid> centroIds, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private ObtenerEstadoCentroQueryHandler Handler(ICalculoEstadoCentroService calculo, AlcanceDatosServiceFalso alcance) =>
        new(calculo, _centros, alcance);

    /// <summary>El cálculo de verdad, sin Trabajadores ni Tipos de documento: ningún Centro tiene causas.</summary>
    private CalculoEstadoCentroService CalculoReal()
    {
        var configuracion = new ConfiguracionQueryContextFalso();
        configuracion.ListaParametrosSistema.Add(new ParametroSistema(umbralAmbarDias: 30, umbralRojoDias: 7));
        var proyectos = new ProyectosQueryContextFalso();
        return new CalculoEstadoCentroService(
            _centros, new DocumentosQueryContextFalso(), new TiposDocumentoQueryContextFalso(),
            new TrabajadoresQueryContextFalso(), new AsignacionesQueryContextFalso(), configuracion,
            new EmpresasQueryContextFalso(), proyectos, proyectos);
    }

    private static AlcanceDatosServiceFalso Alcance(bool total, Guid centroId) => total
        ? new AlcanceDatosServiceFalso()
        : new AlcanceDatosServiceFalso(tieneAccesoTotal: false, centroIdsVisibles: [centroId]);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Un_centro_visible_sin_causas_es_Vigente(bool alcanceTotal)
    {
        var dto = await Handler(CalculoReal(), Alcance(alcanceTotal, CentroId))
            .Handle(new ObtenerEstadoCentroQuery(CentroId), CancellationToken.None);

        dto.Should().NotBeNull();
        dto!.Estado.Should().Be(EstadoCentro.Vigente);
        dto.Causas.Should().BeEmpty();
        dto.CumplimientoPorcentaje.Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Un_centro_que_no_existe_no_tiene_estado(bool alcanceTotal)
    {
        var inexistente = Guid.NewGuid();

        var dto = await Handler(CalculoReal(), Alcance(alcanceTotal, inexistente))
            .Handle(new ObtenerEstadoCentroQuery(inexistente), CancellationToken.None);

        dto.Should().BeNull("un Centro que no se ha evaluado no está Vigente");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Un_centro_eliminado_no_tiene_estado(bool alcanceTotal)
    {
        var eliminado = new Centro(Guid.NewGuid(), Guid.NewGuid(), "Planta Shelbyville");
        eliminado.MarcarComoEliminado(Guid.NewGuid());
        _centros.Lista.Add(eliminado);

        var dto = await Handler(CalculoReal(), Alcance(alcanceTotal, eliminado.Id))
            .Handle(new ObtenerEstadoCentroQuery(eliminado.Id), CancellationToken.None);

        dto.Should().BeNull("un Centro eliminado no se evalúa");
    }

    [Theory]
    [InlineData(0, 0, null)]    // denominador 0: nada medido
    [InlineData(3, 4, 75)]
    [InlineData(0, 2, 0)]       // medido y a cero: no es «sin datos»
    [InlineData(5, 5, 100)]
    public async Task El_estado_trae_el_cumplimiento_de_la_lista_y_null_si_no_hay_nada_medido(int alDia, int requeridos, int? esperado)
    {
        var handler = Handler(new CalculoFalso(new FraccionCumplimiento(alDia, requeridos)), new AlcanceDatosServiceFalso());

        var dto = await handler.Handle(new ObtenerEstadoCentroQuery(CentroId), CancellationToken.None);

        dto.Should().NotBeNull();
        dto!.CumplimientoPorcentaje.Should().Be(esperado);
    }

    [Fact]
    public async Task Sin_fraccion_calculada_para_el_centro_el_cumplimiento_es_null()
    {
        var handler = Handler(new CalculoFalso(null), new AlcanceDatosServiceFalso());

        var dto = await handler.Handle(new ObtenerEstadoCentroQuery(CentroId), CancellationToken.None);

        dto!.CumplimientoPorcentaje.Should().BeNull();
    }

    [Fact]
    public async Task Un_centro_fuera_de_alcance_no_devuelve_nada_ni_calcula()
    {
        var calculo = new CalculoFalso(new FraccionCumplimiento(1, 1));
        var handler = Handler(
            calculo, new AlcanceDatosServiceFalso(tieneAccesoTotal: false, centroIdsVisibles: [Guid.NewGuid()]));

        var dto = await handler.Handle(new ObtenerEstadoCentroQuery(CentroId), CancellationToken.None);

        dto.Should().BeNull();
        calculo.Llamadas.Should().Be(0);
    }
}
