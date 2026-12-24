using System.Linq.Expressions;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Tests.Integraciones;

/// <summary>El doble de las consultas de EF da lo mismo que LINQ to Objects a secas, sin recompilar la subconsulta por fila.</summary>
public class SubconsultasEnMemoriaTests
{
    private sealed record Padre(int Id, string Nombre);

    private sealed record Hijo(int PadreId, int Valor);

    private readonly List<Padre> _padres = [new(1, "uno"), new(2, "dos"), new(3, "tres")];
    private readonly List<Hijo> _hijos = [new(1, 10), new(1, 30), new(2, 5), new(9, 99)];

    private IQueryable<Padre> Padres => new TestAsyncQueryable<Padre>(_padres.AsQueryable());
    private IQueryable<Hijo> Hijos => new TestAsyncQueryable<Hijo>(_hijos.AsQueryable());

    [Fact]
    public async Task Las_subconsultas_dan_lo_mismo_que_en_LINQ_to_Objects()
    {
        Expression<Func<Hijo, bool>> enVariable = h => h.Valor > 5;

        var obtenido = await Padres
            .Where(p => Hijos.Any(h => h.PadreId == p.Id))
            .Select(p => new
            {
                p.Nombre,
                Suma = Hijos.Where(h => h.PadreId == p.Id).Sum(h => h.Valor),
                Mayor = Hijos.Where(h => h.PadreId == p.Id).OrderByDescending(h => h.Valor).ThenBy(h => h.PadreId).Select(h => h.Valor).First(),
                Maximo = Hijos.Where(h => h.PadreId == p.Id).Max(h => (int?)h.Valor),
                Contiene = Hijos.Select(h => h.PadreId).Distinct().Contains(p.Id),
                Lista = Hijos.Where(h => h.PadreId == p.Id).Select(h => h.Valor).ToList(),
                ConVariable = Hijos.Where(enVariable).Count(h => h.PadreId == p.Id),
                Hermanos = (from h in Hijos join o in Padres on h.PadreId equals o.Id where o.Id != p.Id select o.Nombre).Distinct().Count(),
            })
            .ToListAsync();

        obtenido.Should().BeEquivalentTo(
            [
                new { Nombre = "uno", Suma = 40, Mayor = 30, Maximo = (int?)30, Contiene = true, Lista = new List<int> { 10, 30 }, ConVariable = 2, Hermanos = 1 },
                new { Nombre = "dos", Suma = 5, Mayor = 5, Maximo = (int?)5, Contiene = true, Lista = new List<int> { 5 }, ConVariable = 0, Hermanos = 1 },
            ],
            o => o.WithStrictOrdering());
    }

    /// <summary>Lo que evita recompilar por fila: dentro de las lambdas no queda ninguna llamada que ejecute una consulta aparte.</summary>
    [Fact]
    public void Dentro_de_las_lambdas_no_queda_ninguna_llamada_a_Queryable()
    {
        var hijos = Hijos;
        var consulta = Padres.Where(p => hijos.Where(h => h.PadreId == p.Id).OrderBy(h => h.Valor).Any(h => hijos.Count(o => o.Valor > h.Valor) > 0));

        LlamadasAnidadas.En(consulta.Expression).Should().Equal(["Any", "OrderBy", "Where", "Count"], "control: así llega la consulta");
        LlamadasAnidadas.En(SubconsultasEnMemoria.Compilables(consulta.Expression)).Should().BeEmpty();
    }

    private sealed class LlamadasAnidadas : ExpressionVisitor
    {
        private readonly List<string> _nombres = [];
        private int _lambdas;

        public static List<string> En(Expression expresion)
        {
            var visita = new LlamadasAnidadas();
            visita.Visit(expresion);
            return visita._nombres;
        }

        protected override Expression VisitLambda<T>(Expression<T> node)
        {
            _lambdas++;
            var visitada = base.VisitLambda(node);
            _lambdas--;
            return visitada;
        }

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            if (_lambdas > 0 && node.Method.DeclaringType == typeof(Queryable))
                _nombres.Add(node.Method.Name);
            return base.VisitMethodCall(node);
        }
    }

    [Fact]
    public async Task Una_subconsulta_que_se_proyecta_como_consulta_sigue_siendolo()
    {
        var consultas = await Padres.Select(p => Hijos.Where(h => h.PadreId == p.Id)).ToListAsync();
        var ordenadas = await Padres.Select(p => Hijos.OrderBy(h => h.Valor)).ToListAsync();

        consultas.Select(c => c.Count()).Should().Equal(2, 1, 0);
        ordenadas[0].ThenBy(h => h.PadreId).Select(h => h.Valor).Should().Equal(5, 10, 30, 99);
    }

    [Fact]
    public async Task La_subconsulta_lee_los_datos_de_cada_fila_en_el_momento()
    {
        var lecturas = 0;
        Func<IQueryable<Hijo>> contada = () =>
        {
            lecturas++;
            return Hijos;
        };

        (await Padres.CountAsync(p => contada().Any(h => h.PadreId == p.Id))).Should().Be(2);

        lecturas.Should().Be(3, "la fuente se pide una vez por fila, como antes");
    }

    [Fact]
    public async Task Un_error_de_la_subconsulta_se_ve_igual()
    {
        var leer = () => Padres.Select(p => Hijos.Where(h => h.PadreId == p.Id).Select(h => h.Valor).First()).ToListAsync();

        await leer.Should().ThrowAsync<InvalidOperationException>("el tercero no tiene hijos");
    }
}
