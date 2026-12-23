namespace CaeManager.Application.Common;

/// <summary>
/// El rol efectivo resuelto dentro de una instantánea de lectura, para no volver a leerlo en ella. Resolverlo en un Tenant
/// beneficiario delegado cuesta dos sentencias (qué Asignación de Operación autoriza y si sigue autorizando), y una sola lectura
/// de Comunicaciones lo pregunta varias veces: el acceso total, la cartera, el alcance de gestión, el triaje y la nota interna.
/// Dentro de la misma foto la respuesta es la misma.
///
/// <para>
/// <b>Cuánto dura.</b> Solo lo que dura el marco, y el marco solo lo abre <see cref="Comunicaciones.LecturaConVisibilidad"/>
/// (<see cref="Abrir"/> es <c>internal</c>), vacío y dentro de la instantánea, en cada intento. Por eso nada resuelto antes de
/// abrirla entra, y nada resuelto dentro sale: al cerrarlo, también con excepción o cancelación, se vacía y deja de servir
/// incluso a una tarea que lo hubiera heredado. Sin marco se resuelve en cada llamada, como siempre: una revocación se nota en
/// la siguiente. Un marco anidado empieza vacío y, al cerrarse, devuelve el de fuera.
/// </para>
///
/// <para>
/// <b>Qué guarda.</b> Un valor por clave, y solo si la resolución terminó bien. La clave la pone quien resuelve, con todo lo que
/// decide la respuesta (el servicio, la identidad y las coordenadas de contexto): una que cambie dentro de la instantánea se
/// resuelve de nuevo.
/// </para>
/// </summary>
public static class RolDentroDeLaInstantanea
{
    private static readonly AsyncLocal<Marco?> _actual = new();

    /// <summary>Lo ya resuelto en este marco para <paramref name="clave"/>; sin marco, o si falta, lo resuelve.</summary>
    public static async Task<T> ResolverAsync<T>(object clave, Func<Task<T>> resolver)
    {
        if (_actual.Value is not { } marco) return await resolver();
        if (marco.TryBuscar(clave, out var resuelto)) return (T)resuelto!;

        var valor = await resolver();
        marco.Guardar(clave, valor);
        return valor;
    }

    internal static IDisposable Abrir()
    {
        var marco = new Marco(_actual.Value);
        _actual.Value = marco;
        return marco;
    }

    private sealed class Marco(Marco? anterior) : IDisposable
    {
        private readonly object _cerrojo = new();
        private readonly Dictionary<object, object?> _resuelto = [];
        private bool _cerrado;

        /// <summary>Un nulo guardado también cuenta como resuelto: «sin rol» es una respuesta, no una falta.</summary>
        public bool TryBuscar(object clave, out object? valor)
        {
            lock (_cerrojo) return _resuelto.TryGetValue(clave, out valor);
        }

        public void Guardar(object clave, object? valor)
        {
            lock (_cerrojo)
            {
                if (!_cerrado) _resuelto[clave] = valor;
            }
        }

        public void Dispose()
        {
            lock (_cerrojo)
            {
                _cerrado = true;
                _resuelto.Clear();
            }
            _actual.Value = anterior;
        }
    }
}