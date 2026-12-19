using System.Collections;
using System.Linq.Expressions;
using CaeManager.Application.Centros;
using CaeManager.Application.Centros.Queries.ObtenerCentros;
using CaeManager.Application.EstadoMaterializado;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using FluentAssertions;
using Microsoft.EntityFrameworkCore.Query;
using Xunit;

namespace CaeManager.Application.Tests.Centros;

/// <summary>
/// El camino «con estado» del listado de Centros (franja de estado, resumen por grupo, filtro u orden por estado o por
/// cumplimiento) tiene que conocer el estado de todos los Centros que pasan los filtros antes de paginar, pero no su fila
/// entera: de todos lee solo el Id, el Cliente empresarial y las columnas que compara el orden pedido, y la fila entera solo
/// de los de la página. Aquí se mide lo que se lee de la consulta de Centros (filas y columnas por ida) y se comprueba que
/// las páginas, el total, el orden, los recuentos y el resumen son los mismos que da el camino que pagina en la consulta.
///
/// <para>
/// Las columnas medidas son las que usa la proyección final de cada rama, sobre un tipo anónimo intermedio con todas las
/// candidatas: que la base de datos lea solo esas supone que EF Core poda los miembros del anónimo que no se usan, y este
/// test no lo prueba (un <c>Distinct</c>, un orden o una paginación sobre ese anónimo obligaría a leerlas todas y aquí
/// seguiría en verde).
///
/// La consulta corre en memoria (LINQ a objetos): mide qué pide el handler, no la traducción a SQL ni el aislamiento real
/// entre Tenants, que prueban las suites de integración sobre PostgreSQL (la traducción de la proyección de cada columna
/// ordenable por el camino con estado, <c>CentrosOrdenacionSqlTests</c>; el alcance y el Tenant,
/// <c>ObtenerCentrosQueryResumenPorGrupoBajoRlsTests</c> y <c>BusquedaYFiltrosDeListadosTests</c>). El Centro de otro Tenant está en el almacén del
/// contexto falso y lo aparta el mismo filtro global que aplica el contexto real; el que queda fuera de la cartera lo
/// aparta el alcance del usuario.
/// </para>
/// </summary>
public class ObtenerCentrosCaminoConEstadoTests
{
    private const int CentrosVisibles = 30;
    private static readonly string[] Nombres = ["Ávila", "avila", "Burgos", "burgos", "Cádiz", "Zamora", "León"];

    private readonly CentrosMedidos _centros = new();
    private readonly EmpresasQueryContextFalso _empresas = new();
    private readonly Dictionary<Guid, EstadoCentroLeido> _estados = [];
    private readonly List<Guid> _visibles = [];
    private readonly Centro _deOtroTenant;
    private readonly Centro _fueraDeCartera;

    public ObtenerCentrosCaminoConEstadoTests()
    {
        var clientes = new[]
        {
            Empresa.CrearComoCliente("Zeta Cliente S.L.", "B10000016", false, null, null),
            Empresa.CrearComoCliente("Álamo Cliente S.L.", "B10000024", false, null, null),
        };
        var empresas = new[] { new Empresa("Beta Empresa S.L.", "B20000014"), new Empresa("alfa Empresa S.L.", "B20000022") };
        _empresas.ListaEmpresas.AddRange([.. clientes, .. empresas]);

        var estados = Enum.GetValues<EstadoCentro>();
        for (var i = 0; i < CentrosVisibles; i++)
        {
            // Nombres y códigos repetidos (y códigos nulos) para que el desempate por Id decida de verdad entre páginas.
            var centro = new Centro(
                clientes[i % 2].Id, empresas[i / 2 % 2].Id, Nombres[i % Nombres.Length], i % 3 == 0 ? null : $"C{i * 7 % 11:00}");
            _centros.Almacen.Add(centro);
            _visibles.Add(centro.Id);
            _estados[centro.Id] = new EstadoCentroLeido(
                estados[i % estados.Length], i % 4 == 0 ? new FraccionCumplimiento(0, 0) : new FraccionCumplimiento(i % 5, 5));
        }

        _deOtroTenant = new Centro(clientes[0].Id, empresas[0].Id, "Ávila", "C00");
        _fueraDeCartera = new Centro(clientes[1].Id, empresas[1].Id, "Ávila", "C00");
        _centros.Almacen.AddRange([_deOtroTenant, _fueraDeCartera]);
        _centros.DeOtroTenant.Add(_deOtroTenant.Id);
        foreach (var excluido in new[] { _deOtroTenant, _fueraDeCartera })
            _estados[excluido.Id] = new EstadoCentroLeido(EstadoCentro.Vigente, new FraccionCumplimiento(5, 5));
    }

    private ObtenerCentrosQueryHandler Handler() => new(
        _centros, _empresas,
        new AlcanceDatosServiceFalso(tieneAccesoTotal: false, centroIdsVisibles: [.. _visibles, _deOtroTenant.Id]),
        new CalculoSinCausas(), new LectorFijo(_estados), CaeManager.Application.Tests.Common.PoliticaNotaInternaPruebas.Con("GestorCae"));

    public static TheoryData<string?, int> ColumnasPorOrden => new()
    {
        { null, 4 },
        { nameof(CentroListaDto.Nombre), 3 },
        { nameof(CentroListaDto.CodigoCentro), 3 },
        { nameof(CentroListaDto.ClienteRazonSocial), 4 },
        { nameof(CentroListaDto.EmpresaRazonSocial), 4 },
        { nameof(CentroListaDto.Estado), 3 },
        { nameof(CentroListaDto.CumplimientoPorcentaje), 3 },
    };

    [Theory]
    [MemberData(nameof(ColumnasPorOrden))]
    public async Task De_todos_los_Centros_lee_solo_las_claves_y_la_fila_entera_solo_de_la_pagina(string? ordenarPor, int columnasDeLasClaves)
    {
        // La petición del listado: franja de estado y resumen por grupo, que siempre van por el camino con estado.
        var resultado = await Handler().Handle(
            new ObtenerCentrosQuery(null, null, OrdenarPor: ordenarPor, Pagina: 2, TamanoPagina: 10,
                ConRecuentosPorEstado: true, ConResumenPorGrupo: true),
            CancellationToken.None);

        resultado.Elementos.Should().HaveCount(10);
        _centros.Lecturas.Should().Equal(
            new LecturaMedida(Filas: CentrosVisibles, Columnas: columnasDeLasClaves),
            new LecturaMedida(Filas: 10, Columnas: 7));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(null, true)]
    [InlineData(nameof(CentroListaDto.Nombre), false)]
    [InlineData(nameof(CentroListaDto.Nombre), true)]
    [InlineData(nameof(CentroListaDto.CodigoCentro), false)]
    [InlineData(nameof(CentroListaDto.CodigoCentro), true)]
    [InlineData(nameof(CentroListaDto.ClienteRazonSocial), false)]
    [InlineData(nameof(CentroListaDto.ClienteRazonSocial), true)]
    [InlineData(nameof(CentroListaDto.EmpresaRazonSocial), false)]
    [InlineData(nameof(CentroListaDto.EmpresaRazonSocial), true)]
    public async Task Cada_pagina_el_total_y_el_orden_son_los_del_camino_que_pagina_en_la_consulta(string? ordenarPor, bool descendente)
    {
        for (var pagina = 1; pagina <= 3; pagina++)
        {
            var conEstado = await Handler().Handle(
                new ObtenerCentrosQuery(null, null, OrdenarPor: ordenarPor, Descendente: descendente, Pagina: pagina,
                    TamanoPagina: 12, ConRecuentosPorEstado: true), CancellationToken.None);
            var sinEstado = await Handler().Handle(
                new ObtenerCentrosQuery(null, null, OrdenarPor: ordenarPor, Descendente: descendente, Pagina: pagina,
                    TamanoPagina: 12), CancellationToken.None);

            conEstado.TotalElementos.Should().Be(CentrosVisibles);
            sinEstado.TotalElementos.Should().Be(CentrosVisibles);
            conEstado.Elementos.Select(Visible).Should().Equal(sinEstado.Elementos.Select(Visible), $"página {pagina}");
        }
    }

    [Fact]
    public async Task El_filtro_y_el_orden_por_estado_paginan_lo_mismo_que_el_listado_entero_filtrado()
    {
        var todos = await TodosAsync();
        var pedidos = new[] { EstadoCentro.Vigente, EstadoCentro.Bloqueado };
        var esperados = todos
            .Where(c => pedidos.Contains(c.Estado))
            .OrderByDescending(c => CalculadoraEstadoCentro.Gravedad(c.Estado)).ThenBy(c => c.Nombre).ThenBy(c => c.Id)
            .ToList();
        esperados.Should().HaveCountGreaterThan(5, "el escenario necesita más de una página filtrada");

        var paginas = new List<CentroListaDto>();
        for (var pagina = 1; pagina <= 3; pagina++)
        {
            var resultado = await Handler().Handle(
                new ObtenerCentrosQuery(null, null, OrdenarPor: nameof(CentroListaDto.Estado), Descendente: true,
                    Pagina: pagina, TamanoPagina: 5, Estados: pedidos), CancellationToken.None);
            resultado.TotalElementos.Should().Be(esperados.Count);
            paginas.AddRange(resultado.Elementos);
        }

        paginas.Select(Visible).Should().Equal(esperados.Select(Visible));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task El_orden_por_cumplimiento_deja_los_que_no_exigen_nada_al_final_en_los_dos_sentidos(bool descendente)
    {
        var todos = await TodosAsync();
        var conValor = todos.Where(c => c.CumplimientoPorcentaje is not null);
        var esperados = (descendente
                ? conValor.OrderByDescending(c => c.CumplimientoPorcentaje)
                : conValor.OrderBy(c => c.CumplimientoPorcentaje))
            .ThenBy(c => c.Nombre).ThenBy(c => c.Id)
            .Concat(todos.Where(c => c.CumplimientoPorcentaje is null).OrderBy(c => c.Nombre).ThenBy(c => c.Id))
            .ToList();

        var paginas = new List<CentroListaDto>();
        for (var pagina = 1; pagina <= 3; pagina++)
            paginas.AddRange((await Handler().Handle(
                new ObtenerCentrosQuery(null, null, OrdenarPor: nameof(CentroListaDto.CumplimientoPorcentaje),
                    Descendente: descendente, Pagina: pagina, TamanoPagina: 12), CancellationToken.None)).Elementos);

        paginas.Select(Visible).Should().Equal(esperados.Select(Visible));
    }

    [Fact]
    public async Task Ni_el_Centro_de_otro_Tenant_ni_el_de_fuera_de_la_cartera_cuentan_en_paginas_recuentos_ni_resumen()
    {
        var resultado = await Handler().Handle(
            new ObtenerCentrosQuery("ávila", null, Pagina: 1, TamanoPagina: 100,
                ConRecuentosPorEstado: true, ConResumenPorGrupo: true), CancellationToken.None);

        var esperados = _centros.Almacen.Where(c => _visibles.Contains(c.Id) && TextoNormalizado(c.Nombre) == "avila").ToList();
        resultado.TotalElementos.Should().Be(esperados.Count);
        resultado.Elementos.Select(c => c.Id).Should().BeEquivalentTo(esperados.Select(c => c.Id));
        resultado.Elementos.Select(c => c.Id).Should().NotContain([_deOtroTenant.Id, _fueraDeCartera.Id]);
        resultado.RecuentosPorEstado!.Values.Sum().Should().Be(esperados.Count);
        resultado.ResumenPorGrupo!.Values.Sum(g => g.Total).Should().Be(esperados.Count);
    }

    private static string TextoNormalizado(string texto) => texto.ToLowerInvariant().Replace('á', 'a');

    private async Task<IReadOnlyList<CentroListaDto>> TodosAsync() =>
        (await Handler().Handle(new ObtenerCentrosQuery(null, null, TamanoPagina: 1000), CancellationToken.None)).Elementos;

    /// <summary>Lo que se pinta de cada fila (los recuentos de causas son listas: se comparan aparte, no aquí).</summary>
    private static object Visible(CentroListaDto c) => (
        c.Id, c.Nombre, c.CodigoCentro, c.ClienteId, c.ClienteRazonSocial, c.EmpresaId, c.EmpresaRazonSocial,
        c.Estado, c.CumplimientoPorcentaje);

    private sealed record LecturaMedida(int Filas, int Columnas);

    /// <summary>
    /// Contexto de Centros que mide cada ida a la «base de datos» que enumera filas: cuántas filas devuelve y cuántas
    /// columnas lee la proyección final (los argumentos del constructor que no son una constante). Los Centros de
    /// <see cref="DeOtroTenant"/> los aparta el mismo filtro global por Tenant que pone el contexto real.
    /// </summary>
    private sealed class CentrosMedidos : ICentrosQueryContext
    {
        public List<Centro> Almacen { get; } = [];
        public HashSet<Guid> DeOtroTenant { get; } = [];
        public List<LecturaMedida> Lecturas { get; } = [];

        public IQueryable<Centro> Centros =>
            new Medida<Centro>(Almacen.Where(c => !DeOtroTenant.Contains(c.Id)).AsQueryable(), Lecturas);

        public IQueryable<CentroAlias> CentrosAlias => new TestAsyncQueryable<CentroAlias>(Array.Empty<CentroAlias>().AsQueryable());

        public IQueryable<CanalGestionDocumental> CanalesGestionDocumental =>
            new TestAsyncQueryable<CanalGestionDocumental>(Array.Empty<CanalGestionDocumental>().AsQueryable());
    }

    private sealed class Medida<T>(IQueryable<T> interna, List<LecturaMedida> lecturas) : IOrderedQueryable<T>, IAsyncEnumerable<T>
    {
        public Type ElementType => interna.ElementType;
        public Expression Expression => interna.Expression;
        public IQueryProvider Provider => new ProveedorMedido(interna.Provider, lecturas);
        public IEnumerator<T> GetEnumerator() => interna.GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => interna.GetEnumerator();

        public IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        {
            var filas = interna.ToList();
            lecturas.Add(new LecturaMedida(filas.Count, ColumnasProyectadas(interna.Expression)));
            return new TestAsyncEnumerator<T>(filas.GetEnumerator());
        }

        private static int ColumnasProyectadas(Expression expresion)
        {
            if (expresion is not MethodCallExpression { Method.Name: nameof(Queryable.Select) } select)
                return -1;
            var cuerpo = ((LambdaExpression)((UnaryExpression)select.Arguments[1]).Operand).Body;
            return cuerpo is NewExpression nueva
                ? nueva.Arguments.Count(a => SinConversion(a) is not ConstantExpression)
                : -1;
        }

        private static Expression SinConversion(Expression e) =>
            e is UnaryExpression { NodeType: ExpressionType.Convert } conversion ? SinConversion(conversion.Operand) : e;
    }

    private sealed class ProveedorMedido(IQueryProvider interno, List<LecturaMedida> lecturas) : IAsyncQueryProvider
    {
        public IQueryable CreateQuery(Expression expression)
        {
            var consulta = interno.CreateQuery(expression);
            return (IQueryable)Activator.CreateInstance(
                typeof(Medida<>).MakeGenericType(consulta.ElementType), consulta, lecturas)!;
        }

        public IQueryable<TElement> CreateQuery<TElement>(Expression expression) =>
            new Medida<TElement>(interno.CreateQuery<TElement>(expression), lecturas);

        public object? Execute(Expression expression) => interno.Execute(expression);
        public TResult Execute<TResult>(Expression expression) => interno.Execute<TResult>(expression);

        // Escalares (el CountAsync del camino que pagina en la consulta): no materializan filas de Centros.
        public TResult ExecuteAsync<TResult>(Expression expression, CancellationToken cancellationToken = default)
        {
            var tipoResultado = typeof(TResult).GetGenericArguments().FirstOrDefault() ?? typeof(TResult);
            var resultado = interno.Execute(expression);
            var desdeResultado = typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(tipoResultado);
            return (TResult)desdeResultado.Invoke(null, [resultado])!;
        }
    }

    /// <summary>Tenant completo: el estado de cada Centro pedido sale de su fila guardada.</summary>
    private sealed class LectorFijo(IReadOnlyDictionary<Guid, EstadoCentroLeido> estados) : ILectorEstadoCentros
    {
        public Task<bool> TenantCompletoAsync(CancellationToken cancellationToken) => Task.FromResult(true);

        public Task<IReadOnlyDictionary<Guid, EstadoCentroLeido>> LeerAsync(
            IReadOnlyCollection<Guid> centroIds, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyDictionary<Guid, EstadoCentroLeido>>(
                centroIds.Where(estados.ContainsKey).ToDictionary(id => id, id => estados[id]));
    }

    private sealed class CalculoSinCausas : ICalculoEstadoCentroService
    {
        public Task<IReadOnlyDictionary<Guid, ResultadoEstadoCentro>> CalcularAsync(
            IReadOnlyList<Guid> centroIds, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyDictionary<Guid, ResultadoEstadoCentro>>(new Dictionary<Guid, ResultadoEstadoCentro>());

        public Task<IReadOnlyDictionary<Guid, FraccionCumplimiento>> CalcularCumplimientoAsync(
            IReadOnlyList<Guid> centroIds, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<ParDocumentalExigido>> ObtenerParesExigidosAsync(
            IReadOnlyList<Guid> centroIds, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<ParDocumentalDeEmpresaExigido>> ObtenerParesDeEmpresaExigidosAsync(
            IReadOnlyList<Guid> centroIds, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
