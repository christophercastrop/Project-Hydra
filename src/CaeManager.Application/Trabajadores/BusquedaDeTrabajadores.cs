using System.Linq.Expressions;
using CaeManager.Application.Common;
using CaeManager.Domain.Trabajadores;
using Microsoft.EntityFrameworkCore.Query;

namespace CaeManager.Application.Trabajadores;

/// <summary>
/// La búsqueda de Trabajadores por texto, la misma en el listado y en el buscador global (Ctrl/Cmd+K).
/// Solo filtra: el alcance de cartera y el Tenant los aplica quien consulta.
/// </summary>
public static class BusquedaDeTrabajadores
{
    /// <summary>
    /// Trabajadores cuyo nombre completo contiene todas las palabras de <paramref name="termino"/>
    /// (<see cref="TextoDeBusqueda.Palabras"/>), cada una en el nombre o en los apellidos y en cualquier orden:
    /// «maria lopez» y «lopez maria» encuentran a «María López». Un término sin palabras no filtra.
    ///
    /// Se compara cada columna por su lado, sin unirlas, que es como están hechos sus índices de búsqueda.
    /// </summary>
    /// <param name="trabajadores">Consulta de partida, que el filtro solo estrecha.</param>
    /// <param name="termino">Lo que ha escrito la persona. Los comodines son texto.</param>
    /// <param name="conAlias">También vale que el alias contenga el término entero.</param>
    /// <param name="conDocumento">
    /// También vale que el documento de identidad contenga el término entero. Solo para quien puede leerlo.
    /// </param>
    public static IQueryable<Trabajador> QueCoincidenCon(
        this IQueryable<Trabajador> trabajadores, string termino, bool conAlias, bool conDocumento)
    {
        var palabras = TextoDeBusqueda.Palabras(termino);
        if (palabras.Count == 0) return trabajadores;

        // Un solo predicado: todas las palabras en el nombre completo, o el documento, o el alias. Los dos últimos, una sola vez
        // y con el término entero. Se compone aquí porque el número de palabras no se conoce al escribir la lambda.
        var trabajador = Expression.Parameter(typeof(Trabajador), "t");
        var coincide = palabras
            .Select(palabra => Sobre(trabajador, t =>
                TextoDeBusqueda.Contiene(t.Nombre, palabra) || TextoDeBusqueda.Contiene(t.Apellidos, palabra)))
            .Aggregate(Expression.AndAlso);

        if (conDocumento)
            coincide = Expression.OrElse(coincide, Sobre(trabajador, t => TextoDeBusqueda.Contiene(t.Dni, termino)));

        if (conAlias)
            coincide = Expression.OrElse(coincide, Sobre(trabajador, t => t.Alias != null && TextoDeBusqueda.Contiene(t.Alias, termino)));

        return trabajadores.Where(Expression.Lambda<Func<Trabajador, bool>>(coincide, trabajador));
    }

    /// <summary>El cuerpo de la condición, escrito sobre el parámetro común: EF lo traduce como una sola lambda.</summary>
    private static Expression Sobre(ParameterExpression trabajador, Expression<Func<Trabajador, bool>> condicion) =>
        ReplacingExpressionVisitor.Replace(condicion.Parameters[0], trabajador, condicion.Body);
}