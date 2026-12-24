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
/// que el episodio no ha registrado todavía, o si un registro anterior falló. Lo que un
/// episodio terminado dejó sin registrar se reintenta aparte, tal como se detectó: la
/// actividad posterior cuenta solo para su propia ventana.
/// </para>
///
/// <para>
/// <b>Concurrencia.</b> Todo el estado de un sujeto cambia bajo el cerrojo de su ventana, y
/// el registro en la base ocurre fuera de él. Quien recibe la <see cref="Deteccion"/> se
/// lleva reclamadas sus etiquetas: otra operación simultánea con el mismo Tenant no la
/// repite, y si el registro falla <see cref="RegistroFallido"/> devuelve solo esas, y al
/// episodio del que salieron.
/// </para>
///
/// <para>
/// <b>Topes por sujeto.</b> Se conservan como mucho <see cref="MinimoEntradasConservadas"/>
/// entradas, o tantas como el umbral si es mayor, y las etiquetas de las descartadas hasta
/// <see cref="MaximoEtiquetas"/>. Un episodio nace con las etiquetas de la ventana y deja de
/// aceptar otras al llegar a ese mismo tope. Hay como mucho un episodio abierto y uno
/// terminado por reintentar.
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
    /// que caben en el incidente. Con esa última llamada la base marca la lista como truncada. La base
    /// conserva las primeras por identificador, así que la última en llegar puede ocupar el sitio de
    /// otra: un incidente marcado como truncado no enumera todos sus Tenants.
    /// </summary>
    public const int MaximoEtiquetas = IncidenteSeguridadSospechado.MaximoTenantsAfectados + 1;

    /// <summary>
    /// Entradas que se conservan por sujeto aunque el umbral sea menor. Descartar las más antiguas por
    /// encima de este tope no cambia cuándo se alcanza el umbral: cada entrada pesa al menos uno, así
    /// que las conservadas ya lo suman, y las descartadas habrían caducado antes que ellas. Lo que sí
    /// baja es el recuento, que desde entonces se da como mínimo (<see cref="Deteccion.SumaEsMinima"/>).
    /// </summary>
    public const int MinimoEntradasConservadas = 1_000;

    private readonly ConcurrentDictionary<string, Ventana> _ventanas = new(StringComparer.Ordinal);
    private DateTime _ultimaPoda = DateTime.MinValue;

    /// <summary>Lo que hay que registrar ahora de un episodio.</summary>
    /// <param name="Etiquetas">
    /// Las que faltan por registrar y después, si el episodio sigue abierto, el resto de las suyas y de
    /// la ventana; cada grupo, ordenado. Con el episodio abierto van todas, y no solo las nuevas, porque
    /// la base puede abrir otro incidente en vez de agrupar.
    /// </param>
    /// <param name="Reclamadas">Las que esta detección registra por primera vez, para devolverlas si falla.</param>
    /// <param name="Suma">La mayor suma de la ventana durante el episodio (para la evidencia).</param>
    /// <param name="SumaEsMinima">La suma puede quedarse corta: se descartaron entradas que seguían en la ventana.</param>
    /// <param name="DetectadoEnUtc">Cuándo se alcanzó el umbral, aunque el registro llegue más tarde.</param>
    /// <param name="EsPrimera">Es la detección que abre el episodio, y no la ampliación de una ya registrada.</param>
    /// <param name="PrimerIncidenteId">En una ampliación, el primer incidente del episodio, si ya se conoce.</param>
    public sealed record Deteccion(
        IReadOnlyList<Guid> Etiquetas, IReadOnlyList<Guid> Reclamadas, long Suma, bool SumaEsMinima,
        DateTime DetectadoEnUtc, bool EsPrimera, Guid? PrimerIncidenteId)
    {
        internal Episodio? Episodio { get; init; }

        /// <summary>
        /// Cada detección de una serie lleva los Tenants de las anteriores. El reintento de un episodio
        /// terminado lleva solo los que faltaban, así que va en una serie propia.
        /// </summary>
        internal object Serie { get; init; } = new();
    }

    /// <summary>
    /// Suma <paramref name="peso"/> al sujeto y devuelve lo que haya que registrar, casi siempre nada.
    /// Pide registro al alcanzar el umbral, cuando el episodio abierto recibe una etiqueta aún no
    /// registrada (con independencia de cuánto sume la ventana en ese momento) y cuando queda algo de
    /// un registro fallido y ya pasó su enfriamiento. Lo ya registrado no vuelve a pedirse hasta que
    /// el episodio termina (la deduplicación de la base lo agruparía igual, pero así ni se llama).
    /// Devuelve dos detecciones, primero la del episodio abierto, si además hay que reintentar la de
    /// uno terminado.
    /// </summary>
    public IReadOnlyList<Deteccion> Sumar(string sujeto, long peso, long umbral, TimeSpan duracion, DateTime ahoraUtc, Guid? etiqueta = null)
    {
        if (peso <= 0 || umbral <= 0)
            return [];

        if (_ventanas.Count >= MaximoSujetos && !_ventanas.ContainsKey(sujeto))
        {
            if (ahoraUtc - _ultimaPoda > TimeSpan.FromMinutes(1))
            {
                _ultimaPoda = ahoraUtc;
                Podar(ahoraUtc, duracion);
            }
            if (_ventanas.Count >= MaximoSujetos)
                return [];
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
                ventana.CerrarSiHaTerminado(ahoraUtc);

                if (ventana.Abierto is null && ventana.Suma >= umbral)
                    ventana.Abrir(ahoraUtc, duracion, registraEtiquetasNuevas);
                else if (registraEtiquetasNuevas && etiqueta is { } nueva)
                    ventana.Abierto?.AnadirPendiente(nueva);

                ventana.AnotarSumaEnEpisodio();
                return ahoraUtc >= ventana.NoRegistrarAntesDeUtc ? ventana.Reclamar() : [];
            }
        }
    }

    /// <summary>
    /// Devuelve a su episodio lo que reclamó una detección cuyo registro falló, para que la
    /// señal no se pierda: la primera operación del sujeto a partir de
    /// <paramref name="reintentarDesdeUtc"/>, toque el Tenant que toque, vuelve a pedir el
    /// registro. El enfriamiento evita que, con la base caída, cada operación siguiente
    /// pague la espera de otro fallo.
    /// </summary>
    public void RegistroFallido(string sujeto, Deteccion deteccion, DateTime reintentarDesdeUtc)
    {
        if (deteccion.Episodio is not { } episodio || !_ventanas.TryGetValue(sujeto, out var ventana))
            return;
        lock (ventana)
        {
            episodio.Devolver(deteccion);
            ventana.NoRegistrarAntesDeUtc = reintentarDesdeUtc;
            // El episodio pudo terminar mientras el registro estaba en curso.
            if (episodio != ventana.Abierto)
                ventana.DejarPorReintentar(episodio);
        }
    }

    /// <summary>Anota en qué incidente quedó la detección, para que las ampliaciones del episodio lo citen.</summary>
    public void RegistroHecho(string sujeto, Deteccion deteccion, Guid incidenteId)
    {
        if (deteccion.Episodio is not { } episodio || !_ventanas.TryGetValue(sujeto, out var ventana))
            return;
        lock (ventana)
            episodio.PrimerIncidenteId ??= incidenteId;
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

    /// <summary>Lo detectado desde que se alcanza el umbral. Se lee y se cambia con el cerrojo de su ventana tomado.</summary>
    internal sealed class Episodio(DateTime detectadoEnUtc, DateTime hastaUtc)
    {
        // Registradas o con el registro en curso.
        private readonly HashSet<Guid> _registradas = [];
        private readonly HashSet<Guid> _pendientes = [];
        private bool _primeraPorRegistrar = true;

        public DateTime DetectadoEnUtc { get; private set; } = detectadoEnUtc;
        public DateTime HastaUtc { get; } = hastaUtc;
        public Guid? PrimerIncidenteId { get; set; }

        /// <summary>Queda algo sin registrar: la propia detección o alguna etiqueta.</summary>
        public bool PorRegistrar => _primeraPorRegistrar || _pendientes.Count > 0;

        /// <summary>Etiquetas que solo sirven de evidencia, cuando las nuevas no piden registro.</summary>
        public IReadOnlyCollection<Guid> SoloEvidencia { get; set; } = [];

        private long _sumaMaxima;
        private bool _sumaEsMinima;

        public void AnotarSuma(long suma, bool esMinima)
        {
            _sumaMaxima = Math.Max(_sumaMaxima, suma);
            _sumaEsMinima |= esMinima;
        }

        public void PonerPendientes(IEnumerable<Guid> etiquetas) => _pendientes.UnionWith(etiquetas);

        public void AnadirPendiente(Guid etiqueta)
        {
            if (!_registradas.Contains(etiqueta) && _registradas.Count + _pendientes.Count < MaximoEtiquetas)
                _pendientes.Add(etiqueta);
        }

        /// <param name="enVentana">Etiquetas de la ventana si el episodio sigue abierto; vacío si ha terminado.</param>
        /// <param name="abierto">Un episodio terminado reintenta solo lo que le faltaba.</param>
        public Deteccion Reclamar(IEnumerable<Guid> enVentana, bool abierto)
        {
            var reclamadas = _pendientes.Order().ToList();
            var resto = abierto ? enVentana.Union(_registradas).Except(_pendientes) : [];
            var deteccion = new Deteccion(
                [.. reclamadas, .. resto.Union(SoloEvidencia).Order()], reclamadas, _sumaMaxima, _sumaEsMinima,
                DetectadoEnUtc, _primeraPorRegistrar, _primeraPorRegistrar ? null : PrimerIncidenteId)
            { Episodio = this, Serie = abierto ? this : new object() };

            _registradas.UnionWith(_pendientes);
            _pendientes.Clear();
            _primeraPorRegistrar = false;
            return deteccion;
        }

        public void Devolver(Deteccion deteccion)
        {
            _registradas.ExceptWith(deteccion.Reclamadas);
            _pendientes.UnionWith(deteccion.Reclamadas);
            _primeraPorRegistrar |= deteccion.EsPrimera;
        }

        /// <summary>
        /// Se queda con lo que otro episodio terminado tiene por registrar, y lo deja vacío: con la base
        /// caída durante varias ventanas no se acumula un episodio por ventana. Un Tenant pendiente del
        /// otro sigue pendiente aunque conste ya en este, porque es de otra detección.
        /// </summary>
        public void Absorber(Episodio otro)
        {
            foreach (var etiqueta in otro._pendientes.Order())
            {
                if (_pendientes.Count >= MaximoEtiquetas)
                    break;
                _registradas.Remove(etiqueta);
                _pendientes.Add(etiqueta);
            }
            SoloEvidencia = SoloEvidencia.Union(otro.SoloEvidencia).Take(MinimoEntradasConservadas).ToList();
            _primeraPorRegistrar |= otro._primeraPorRegistrar;
            AnotarSuma(otro._sumaMaxima, otro._sumaEsMinima);
            if (otro.DetectadoEnUtc < DetectadoEnUtc)
                DetectadoEnUtc = otro.DetectadoEnUtc;
            PrimerIncidenteId ??= otro.PrimerIncidenteId;

            otro._pendientes.Clear();
            otro._primeraPorRegistrar = false;
            otro.SoloEvidencia = [];
        }
    }

    /// <summary>Estado de un sujeto. Se lee y se cambia siempre con su cerrojo tomado.</summary>
    private sealed class Ventana
    {
        private readonly Queue<(DateTime Momento, long Peso, Guid? Etiqueta)> _entradas = new();

        // Etiquetas de las entradas descartadas por el tope, con su último momento.
        private readonly Dictionary<Guid, DateTime> _etiquetasDescartadas = [];
        private DateTime? _ultimaDescartadaUtc;
        private DateTime _inicioVentanaUtc;

        /// <summary>Episodio terminado con algo sin registrar.</summary>
        private Episodio? _porReintentar;

        public long Suma { get; private set; }
        public DateTime UltimaUtc { get; private set; }
        public Episodio? Abierto { get; private set; }

        /// <summary>Enfriamiento tras un registro fallido.</summary>
        public DateTime NoRegistrarAntesDeUtc { get; set; } = DateTime.MinValue;

        /// <summary>La poda la sacó del diccionario: nadie más suma en ella.</summary>
        public bool Retirada { get; set; }

        public void Anotar(DateTime ahoraUtc, long peso, Guid? etiqueta, TimeSpan duracion, long maximoEntradas)
        {
            _entradas.Enqueue((ahoraUtc, peso, etiqueta));
            Suma += peso;
            UltimaUtc = ahoraUtc;
            _inicioVentanaUtc = ahoraUtc - duracion;

            while (_entradas.Peek().Momento < _inicioVentanaUtc)
                Suma -= _entradas.Dequeue().Peso;
            while (_entradas.Count > maximoEntradas)
                Descartar();
        }

        private void Descartar()
        {
            var (momento, peso, etiqueta) = _entradas.Dequeue();
            Suma -= peso;
            _ultimaDescartadaUtc = momento;
            if (etiqueta is not { } id)
                return;

            if (_etiquetasDescartadas.Count >= MaximoEtiquetas && !_etiquetasDescartadas.ContainsKey(id))
            {
                foreach (var (vieja, ultima) in _etiquetasDescartadas)
                {
                    if (ultima < _inicioVentanaUtc)
                        _etiquetasDescartadas.Remove(vieja);
                }
                if (_etiquetasDescartadas.Count >= MaximoEtiquetas)
                    return;
            }
            _etiquetasDescartadas[id] = momento;
        }

        public void CerrarSiHaTerminado(DateTime ahoraUtc)
        {
            if (Abierto is not { } episodio || ahoraUtc < episodio.HastaUtc)
                return;
            Abierto = null;
            if (episodio.PorRegistrar)
                DejarPorReintentar(episodio);
        }

        public void Abrir(DateTime ahoraUtc, TimeSpan duracion, bool registraEtiquetas)
        {
            Abierto = new Episodio(ahoraUtc, ahoraUtc + duracion);
            if (registraEtiquetas)
                Abierto.PonerPendientes(EtiquetasEnVentana());
            else
                Abierto.SoloEvidencia = EtiquetasEnVentana().ToList();
        }

        public void AnotarSumaEnEpisodio()
            => Abierto?.AnotarSuma(Suma, esMinima: _ultimaDescartadaUtc >= _inicioVentanaUtc);

        public void DejarPorReintentar(Episodio episodio)
        {
            if (_porReintentar is null)
                _porReintentar = episodio;
            else if (_porReintentar != episodio)
                _porReintentar.Absorber(episodio);
        }

        public IReadOnlyList<Deteccion> Reclamar()
        {
            var terminado = _porReintentar;
            _porReintentar = null;
            return (Abierto is { PorRegistrar: true }, terminado) switch
            {
                (false, null) => [],
                (true, null) => [Abierto!.Reclamar(EtiquetasEnVentana(), abierto: true)],
                (false, not null) => [terminado.Reclamar([], abierto: false)],
                (true, not null) => [Abierto!.Reclamar(EtiquetasEnVentana(), abierto: true), terminado.Reclamar([], abierto: false)],
            };
        }

        private IEnumerable<Guid> EtiquetasEnVentana()
            => _entradas.Where(e => e.Etiqueta is not null).Select(e => e.Etiqueta!.Value)
                .Concat(_etiquetasDescartadas.Where(e => e.Value >= _inicioVentanaUtc).Select(e => e.Key))
                .Distinct();
    }
}
