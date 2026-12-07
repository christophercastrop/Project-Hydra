using System.Data.Common;
using System.Diagnostics;

namespace CaeManager.Application.Common;

/// <summary>Diagnóstico para registros operativos que excluye mensajes, datos y rutas de los archivos fuente.</summary>
public static class DiagnosticoExcepcion
{
    public static string Describir(Exception excepcion) =>
        string.Join(Environment.NewLine, EnumerarCausas(excepcion).Select(causa =>
        {
            var estadoSql = EstadoSql(causa);
            var tipo = causa.GetType().Name;
            var diagnostico = estadoSql is null ? tipo : $"{tipo} (SqlState: {estadoSql})";
            return diagnostico + Environment.NewLine + new StackTrace(causa, fNeedFileInfo: false);
        }));

    public static string? PrimerEstadoSql(Exception excepcion) =>
        EnumerarCausas(excepcion).Select(EstadoSql).FirstOrDefault(estado => estado is not null);

    public static IEnumerable<Exception> EnumerarCausas(Exception excepcion)
    {
        yield return excepcion;

        IEnumerable<Exception> internas = excepcion switch
        {
            AggregateException grupo => grupo.InnerExceptions,
            { InnerException: { } interna } => [interna],
            _ => [],
        };
        foreach (var interna in internas)
            foreach (var causa in EnumerarCausas(interna))
                yield return causa;
    }

    private static string? EstadoSql(Exception excepcion) =>
        excepcion is DbException { SqlState: { Length: 5 } estado }
        && estado.All(c => char.IsAsciiDigit(c) || char.IsAsciiLetterUpper(c))
            ? estado
            : null;
}
