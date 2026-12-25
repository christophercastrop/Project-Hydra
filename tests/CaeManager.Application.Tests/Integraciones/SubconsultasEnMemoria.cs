using System.Linq.Expressions;
using System.Reflection;

namespace CaeManager.Application.Tests.Integraciones;

/// <summary>
/// Cambia, dentro de las lambdas de una consulta en memoria, las llamadas a <see cref="Queryable"/> por sus gemelas de
/// <see cref="Enumerable"/>.
///
/// <para>
/// LINQ to Objects ya hace ese cambio con la consulta exterior, pero no con una subconsulta
/// (<c>Where(x =&gt; db.Otros.Any(o =&gt; o.Id == x.Id))</c>): la ejecuta como consulta aparte y vuelve a compilar su
/// expresión por cada fila. El resultado es el mismo, y con unos cientos de filas el test pasa de segundos a milisegundos.
/// Lo que no tiene gemela exacta se deja como estaba.
/// </para>
/// </summary>
internal sealed class SubconsultasEnMemoria : ExpressionVisitor
{
    private static readonly ILookup<string, MethodInfo> MetodosDeEnumerable =
        typeof(Enumerable).GetMethods(BindingFlags.Public | BindingFlags.Static).ToLookup(m => m.Name);

    private static readonly MethodInfo ComoConsulta =
        typeof(Queryable).GetMethods().Single(m => m is { Name: nameof(Queryable.AsQueryable), IsGenericMethodDefinition: true });

    private int _lambdas;

    private SubconsultasEnMemoria()
    {
    }

    public static Expression Compilables(Expression consulta) => new SubconsultasEnMemoria().Visit(consulta);

    protected override Expression VisitLambda<T>(Expression<T> node)
    {
        _lambdas++;
        try
        {
            return base.VisitLambda(node);
        }
        finally
        {
            _lambdas--;
        }
    }

    protected override Expression VisitMethodCall(MethodCallExpression node)
    {
        if (_lambdas == 0 || node.Method.DeclaringType != typeof(Queryable) || EnMemoria(node) is not { } enMemoria)
            return base.VisitMethodCall(node);

        if (node.Type.IsAssignableFrom(enMemoria.Type))
            return enMemoria;

        // Quien la recibe espera una consulta: se le da la secuencia envuelta. Una ordenada no se puede envolver sin perder el tipo.
        return node.Type.IsGenericType && node.Type.GetGenericTypeDefinition() == typeof(IQueryable<>)
            ? Expression.Call(ComoConsulta.MakeGenericMethod(node.Type.GetGenericArguments()), enMemoria)
            : base.VisitMethodCall(node);
    }

    private Expression? EnMemoria(MethodCallExpression node)
    {
        // Una lambda que llega en una variable no se puede leer aquí: esa llamada se queda como está.
        if (node.Arguments.Any(a => a.NodeType != ExpressionType.Quote && typeof(LambdaExpression).IsAssignableFrom(a.Type)))
            return null;

        var argumentos = node.Arguments.Select(Argumento).ToArray();
        var genericos = node.Method.IsGenericMethod ? node.Method.GetGenericArguments() : [];
        var gemelas = MetodosDeEnumerable[node.Method.Name]
            .Where(m => m.GetGenericArguments().Length == genericos.Length && m.GetParameters().Length == argumentos.Length)
            .Select(m => genericos.Length == 0 ? m : m.MakeGenericMethod(genericos))
            .Where(m => m.GetParameters().Zip(argumentos, (p, a) => p.ParameterType.IsAssignableFrom(a.Type)).All(vale => vale))
            .ToList();

        return gemelas.Count == 1 ? Expression.Call(gemelas[0], argumentos) : null;
    }

    private Expression Argumento(Expression argumento) => argumento switch
    {
        UnaryExpression { NodeType: ExpressionType.Quote } cita => Visit(cita.Operand),
        MethodCallExpression llamada when llamada.Method.DeclaringType == typeof(Queryable) => EnMemoria(llamada) ?? Visit(llamada),
        _ => Visit(argumento),
    };
}
