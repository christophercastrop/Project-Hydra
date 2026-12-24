using System.Collections.Concurrent;
using CaeManager.Domain.Plataforma;

namespace CaeManager.Application.Seguridad.Incidentes;

/// <summary>
/// Suma ponderada por sujeto en una ventana deslizante, en memoria (mismo criterio que
/// <see cref="InicioSesion.RafagaFallosPorIp"/>): sin consultas a la base por cada
/// exportación o rechazo, y cruzando Tenants, que una consulta bajo RLS no podría.
///
/// <para>
/// <b>Límites conocidos.</b> Es por proceso: un reinicio o una segunda instancia
/// empiezan de cero. Para una señal de alta certeza es aceptable (un falso negativo
/// tras un reinicio, nunca un falso positivo); si se escala a varias instancias
/// activas a la vez, el contador tendrá que pasar a la base.
/// </para>
///
/// <para>
/// <b>Episodio.</b> Al alcanzar el umbral se abre un episodio que dura lo que la ventana.
/// Mientras dura, una operación solo vuelve a pedir registro si trae una etiqueta (Tenant)
/// que el episodio no ha registrado todavía, o si un registro anterior falló.
/// </para>
///
/// <para>
/// <b>Concurrencia.</b> Todo el estado de un sujeto cambia bajo el cerrojo de su ventana, y
/// el registro en la base ocurre fuera de él. Quien recibe la <see cref="Deteccion"/> se
/// lleva reclamadas sus etiquetas: otra operación simultánea con el mismo Tenant no la
/// repite, y si el registro falla <see cref="RegistroFallido"/> devuelve solo esas.
/// </para>
///
/// <para>
/// <b>Topes por sujeto.</b> Se conservan como mucho <see cref="MinimoEntradasConservadas"/>
/// entradas, o tantas como el umbral si es mayor. Un episodio nace con las etiquetas de esas
/// entradas y deja de aceptar otras al llegar a <see cref="MaximoEtiquetas"/>.
/// </para>
/// </summary>
/// <param name="registraEtiquetasNuevas">
/// Si una etiqueta nueva dentro del episodio vuelve a pedir registro. Falso cuando la etiqueta
/// la elige quien envía la petición: entonces solo sirve de evidencia.
/// </param>
public sealed class VentanaDeslizantePorSujeto(bool registraEtiquetasNuevas)
{
    /// <summary>Tope de sujetos vigilados a la vez: una inundación de sujetos distintos no agota la memoria.</summary>
    public const int MaximoSujetos = 20_000;

    /// <summary>
    /// Etiquetas de un episodio a partir de las cuales una nueva ya no pide registro: una más de las
    /// que caben en el incidente. Esa última llamada es la que hace que la función de registro marque
    /// la lista como truncada; las siguientes no añadirían nada.
    /// </summary>
    public const int MaximoEtiquetas = IncidenteSeguridadSospechado.MaximoTenantsAfectados + 1;

    /// <summary>
    /// Entradas que se conservan por sujeto aunque el umbral sea menor. Descartar las más antiguas
    /// por encima de este tope no cambia ninguna detección: cada entrada pesa al menos uno, así que
    /// las conservadas ya suman el umbral, y las descartadas habrían caducado antes que ellas.
    /// </summary>
    public const int MinimoEntradasConservadas = 1_000;

    private readonly ConcurrentDictionary<string, Ventana> _ventanas = new(StringComparer.Ordinal);
    private DateTime _ultimaPoda = DateTime.MinValue;

    /// <summary>Lo que hay que registrar ahora de un sujeto.</summary>
    /// <param name="Etiquetas">
    /// Todas las del episodio y la ventana, distintas: primero las que faltan por registrar y después
    /// el resto, cada grupo ordenado. Van todas, y no solo las nuevas, porque la base puede abrir otro
    /// incidente en vez de agrupar, y ese también tiene que estar completo.
    /// </param>
    /// <param name="Reclamadas">Las que esta detección registra por primera vez, para devolverlas si falla.</param>
    /// <param name="Suma">La mayor suma de la ventana durante el episodio (para la evidencia).</param>
    public sealed record Deteccion(IReadOnlyList<Guid> Etiquetas, IReadOnlyList<Guid> Reclamadas, long Suma);

    /// <summary>
    /// Suma <paramref name="peso"/> al sujeto y devuelve lo que haya que registrar, o <c>null</c>.
    /// Pide registro al alcanzar el umbral, cuando el episodio abierto recibe una etiqueta aún no
    /// registrada (con independencia de cuánto sume la ventana en ese momento) y cuando queda algo de
    /// un registro fallido y ya pasó su enfriamiento. Lo ya registrado no vuelve a pedirse hasta que
    /// el episodio termina (la deduplicación de la base lo agruparía igual, pero así ni se llama).
    /// </summary>
    public Deteccion? Sumar(string sujeto, long peso, long umbral, TimeSpan duracion, DateTime ahoraUtc, Guid? etiqueta = null)
    {
        if (peso <= 0 || umbral <= 0)
            return null;

        if (_ventanas.Count >= MaximoSujetos && !_ventanas.ContainsKey(sujeto))
        {
            if (ahoraUtc - _ultimaPoda > TimeSpan.FromMinutes(1))
            {
                _ultimaPoda = ahoraUtc;
                Podar(ahoraUtc, duracion);
            }
            if (_ventanas.Count >= MaximoSujetos)
                return null;
        }

        while (true)
        {
            var ventana = _ventanas.GetOrAdd(sujeto, _ => new Ventana());
            lock (ventana)
            {
                // La poda pudo retirarla entre GetOrAdd y el lock: sumar aquí perdería el
                // peso en una ventana que ya no está en el diccionario. Se vuelve a pedir.
                if (ventana.Retirada)
                    continue;

                ventana.Anotar(ahoraUtc, peso, etiqueta, duracion, Math.Max(umbral, MinimoEntradasConservadas));

                // Un episodio con algo sin registrar no termina: el registro fallido se
                // reintenta aunque la ventana haya pasado.
                if (ventana.EpisodioHastaUtc is { } hasta && ahoraUtc >= hasta && !ventana.PorRegistrar)
                    ventana.EpisodioHastaUtc = null;

                if (ventana.EpisodioHastaUtc is null)
                {
                    if (ventana.Suma < umbral)
                        return null;
                    ventana.AbrirEpisodio(ahoraUtc + duracion, registraEtiquetasNuevas);
                }
                else if (registraEtiquetasNuevas && etiqueta is { } nueva)
                {
                    ventana.AnadirPendiente(nueva);
                }

                ventana.SumaMaxima = Math.Max(ventana.SumaMaxima, ventana.Suma);
                return ventana.PorRegistrar && ahoraUtc >= ventana.NoRegistrarAntesDeUtc ? ventana.Reclamar() : null;
            }
        }
    }

    /// <summary>
    /// Devuelve a pendiente lo que reclamó una detección cuyo registro falló, para que la
    /// señal no se pierda: la primera operación del sujeto a partir de
    /// <paramref name="reintentarDesdeUtc"/>, toque el Tenant que toque, vuelve a pedir el
    /// registro. El enfriamiento evita que, con la base caída, cada operación siguiente
    /// pague la espera de otro fallo.
    /// </summary>
    public void RegistroFallido(string sujeto, Deteccion deteccion, DateTime reintentarDesdeUtc)
    {
        if (!_ventanas.TryGetValue(sujeto, out var ventana))
            return;
        lock (ventana)
        {
            ventana.Registradas.ExceptWith(deteccion.Reclamadas);
            ventana.Pendientes.UnionWith(deteccion.Reclamadas);
            ventana.PorRegistrar = true;
            ventana.NoRegistrarAntesDeUtc = reintentarDesdeUtc;
            // El episodio pudo terminar mientras el registro estaba en curso.
            ventana.EpisodioHastaUtc ??= reintentarDesdeUtc;
        }
    }

    private void Podar(DateTime ahoraUtc, TimeSpan duracion)
    {
        foreach (var (sujeto, ventana) in _ventanas)
        {
            lock (ventana)
            {
                if (ahoraUtc - ventana.UltimaUtc > duracion && _ventanas.TryRemove(sujeto, out _))
                    ventana.Retirada = true;
            }
        }
    }

    /// <summary>Estado de un sujeto. Se lee y se cambia siempre con su cerrojo tomado.</summary>
    private sealed class Ventana
    {
        private readonly Queue<(DateTime Momento, long Peso, Guid? Etiqueta)> _entradas = new();

        public long Suma { get; private set; }
        public long SumaMaxima { get; set; }
        public DateTime UltimaUtc { get; private set; }

        /// <summary>Fin del episodio abierto; nulo si no hay ninguno.</summary>
        public DateTime? EpisodioHastaUtc { get; set; }

        /// <summary>El episodio tiene algo sin registrar: la propia detección o alguna etiqueta.</summary>
        public bool PorRegistrar { get; set; }

        /// <summary>Enfriamiento tras un registro fallido.</summary>
        public DateTime NoRegistrarAntesDeUtc { get; set; } = DateTime.MinValue;

        /// <summary>Etiquetas del episodio registradas o con el registro en curso.</summary>
        public HashSet<Guid> Registradas { get; } = [];

        /// <summary>Etiquetas del episodio que faltan por registrar.</summary>
        public HashSet<Guid> Pendientes { get; } = [];

        /// <summary>La poda la sacó del diccionario: nadie más suma en ella.</summary>
        public bool Retirada { get; set; }

        public void Anotar(DateTime ahoraUtc, long peso, Guid? etiqueta, TimeSpan duracion, long maximoEntradas)
        {
            _entradas.Enqueue((ahoraUtc, peso, etiqueta));
            Suma += peso;
            UltimaUtc = ahoraUtc;
            while (_entradas.Count > maximoEntradas || ahoraUtc - _entradas.Peek().Momento > duracion)
                Suma -= _entradas.Dequeue().Peso;
        }

        public void AbrirEpisodio(DateTime hastaUtc, bool conEtiquetas)
        {
            EpisodioHastaUtc = hastaUtc;
            PorRegistrar = true;
            SumaMaxima = 0;
            Registradas.Clear();
            Pendientes.Clear();
            if (conEtiquetas)
                Pendientes.UnionWith(EtiquetasEnVentana());
        }

        public void AnadirPendiente(Guid etiqueta)
        {
            if (Registradas.Contains(etiqueta) || Registradas.Count + Pendientes.Count >= MaximoEtiquetas)
                return;
            if (Pendientes.Add(etiqueta))
                PorRegistrar = true;
        }

        public Deteccion Reclamar()
        {
            var reclamadas = Pendientes.Order().ToList();
            var resto = EtiquetasEnVentana().Union(Registradas).Except(Pendientes).Order();
            var deteccion = new Deteccion([.. reclamadas, .. resto], reclamadas, SumaMaxima);

            Registradas.UnionWith(Pendientes);
            Pendientes.Clear();
            PorRegistrar = false;
            return deteccion;
        }

        private IEnumerable<Guid> EtiquetasEnVentana()
            => _entradas.Where(e => e.Etiqueta is not null).Select(e => e.Etiqueta!.Value).Distinct();
    }
}
