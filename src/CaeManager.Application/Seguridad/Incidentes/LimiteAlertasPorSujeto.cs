namespace CaeManager.Application.Seguridad.Incidentes;

/// <summary>
/// Decide cuándo alerta el registro de una detección, para una señal cuyas detecciones pueden
/// ampliarse. La detección que abre un episodio alerta de su incidente en el acto. Una ampliación que
/// abre un incidente aparte también, salvo que la última alerta del sujeto sea de hace menos de
/// <see cref="EntreAlertas"/>: entonces su alerta se aplaza hasta que se cumpla ese tiempo, haya o no
/// más actividad (<see cref="SacarVencidas"/>).
///
/// <para>
/// <b>Una alerta aplazada por episodio.</b> Cada ampliación de un episodio lleva todos sus Tenants, así
/// que la última sustituye a la anterior sin mover la hora fijada. Los incidentes sustituidos se
/// recuerdan: si la detección que abre otro episodio se agrupa en uno de ellos, alerta de él. Si hay
/// aplazadas de varios episodios del mismo sujeto, salen de una en una, cada
/// <see cref="EntreAlertas"/>.
/// </para>
///
/// <para>
/// <b>En memoria.</b> Al parar el proceso con orden, las aplazadas se encolan antes de cerrar el envío
/// (<see cref="SacarTodas"/>). Si el proceso termina sin parada ordenada se pierden, y esos incidentes
/// quedan registrados como Sospechado sin que salga su alerta.
/// </para>
///
/// <para>
/// <b>Un estado por sujeto y un solo cerrojo.</b> Las ventanas de una misma señal comparten la
/// instancia, porque la función de registro las agrupa en el mismo incidente. Solo se llega aquí al
/// registrar una detección y en la pasada del servicio de envío, así que el cerrojo no lo paga cada
/// operación.
/// </para>
/// </summary>
internal sealed class LimiteAlertasPorSujeto
{
    /// <summary>Tiempo mínimo entre la última alerta de un sujeto y la de una ampliación.</summary>
    public static readonly TimeSpan EntreAlertas = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Incidentes que se recuerdan por sujeto, con los de alerta aplazada entre ellos. Con la lista
    /// llena no se aplaza ninguna: se alerta en el acto.
    /// </summary>
    public const int MaximoIncidentes = VentanaDeslizantePorSujeto.MaximoEtiquetas;

    private readonly object _cerrojo = new();
    private readonly Dictionary<string, Estado> _estados = new(StringComparer.Ordinal);
    private DateTime _ultimaPoda = DateTime.MinValue;

    /// <param name="Alertar">La alerta de este incidente se encola ahora.</param>
    /// <param name="SinAlertaPropia">Incidentes del sujeto que siguen sin alerta propia.</param>
    public readonly record struct Decision(bool Alertar, int SinAlertaPropia);

    /// <param name="ventanaDeduplicacion">
    /// La que se pasa a la función de registro, que solo agrupa con incidentes detectados dentro de ella:
    /// pasada esa ventana, un incidente recordado ya no puede volver como agrupado y se olvida. Se suma
    /// <see cref="EntreAlertas"/> como margen entre el reloj del proceso y el de la base.
    /// </param>
    public Decision Decidir(
        string sujeto, IncidenteRegistrado registrado, VentanaDeslizantePorSujeto.Deteccion deteccion,
        DateTime ahoraUtc, TimeSpan ventanaDeduplicacion)
    {
        lock (_cerrojo)
        {
            var caducaAntesDe = ahoraUtc - ventanaDeduplicacion - EntreAlertas;
            Podar(ahoraUtc, caducaAntesDe);

            if (!_estados.TryGetValue(sujeto, out var estado))
            {
                if (_estados.Count >= VentanaDeslizantePorSujeto.MaximoSujetos)
                    return new Decision(registrado.EsNuevo, 0);
                _estados[sujeto] = estado = new Estado();
            }
            estado.UltimaUtc = ahoraUtc;
            estado.Olvidar(caducaAntesDe);

            var alertar = estado.Decidir(registrado, deteccion, ahoraUtc);
            return new Decision(alertar, estado.SinAlertaPropia);
        }
    }

    /// <summary>Alertas aplazadas a las que ya les toca salir: una por sujeto como mucho.</summary>
    public IReadOnlyList<Guid> SacarVencidas(DateTime ahoraUtc)
    {
        lock (_cerrojo)
            return _estados.Values.Select(e => e.SacarVencida(ahoraUtc)).OfType<Guid>().ToList();
    }

    /// <summary>Todas las alertas aplazadas, sin esperar a su hora: para la parada del proceso.</summary>
    public IReadOnlyList<Guid> SacarTodas(DateTime ahoraUtc)
    {
        lock (_cerrojo)
            return _estados.Values.SelectMany(e => e.SacarTodas(ahoraUtc)).ToList();
    }

    private void Podar(DateTime ahoraUtc, DateTime caducaAntesDe)
    {
        if (ahoraUtc - _ultimaPoda < TimeSpan.FromMinutes(1))
            return;
        _ultimaPoda = ahoraUtc;
        foreach (var (sujeto, estado) in _estados)
        {
            if (estado.UltimaUtc < caducaAntesDe && !estado.TieneAplazadas)
                _estados.Remove(sujeto);
        }
    }

    private sealed class Estado
    {
        // Incidentes sin alerta propia y, con Omitida falso, los que una detección que abre episodio
        // encontró ya abiertos. Lo segundo cubre que esa detección llegue aquí antes que la ampliación
        // simultánea que creó el incidente: entonces la ampliación alerta en el acto.
        private readonly Dictionary<Guid, (DateTime Utc, bool Omitida)> _incidentes = [];

        // Por serie de detecciones: el incidente de la última sin alerta y cuántos Tenants llevaba.
        private readonly Dictionary<object, (Guid IncidenteId, int Tenants)> _aplazadas = [];
        private DateTime _aplazadaHastaUtc;
        private DateTime? _ultimaAlertaUtc;

        public DateTime UltimaUtc { get; set; }
        public bool TieneAplazadas => _aplazadas.Count > 0;
        public int SinAlertaPropia => _incidentes.Values.Count(i => i.Omitida);

        public void Olvidar(DateTime caducaAntesDe)
        {
            foreach (var (id, incidente) in _incidentes)
            {
                if (incidente.Utc < caducaAntesDe && !_aplazadas.Values.Any(a => a.IncidenteId == id))
                    _incidentes.Remove(id);
            }
        }

        public bool Decidir(IncidenteRegistrado registrado, VentanaDeslizantePorSujeto.Deteccion deteccion, DateTime ahoraUtc)
        {
            var id = registrado.IncidenteId;
            var recordado = _incidentes.TryGetValue(id, out var incidente);
            var hayHueco = recordado || _incidentes.Count < MaximoIncidentes;

            if (!registrado.EsNuevo && !(recordado && incidente.Omitida))
            {
                if (deteccion.EsPrimera && hayHueco)
                    _incidentes.TryAdd(id, (ahoraUtc, Omitida: false));
                return false;
            }

            var esperadaPorPrimera = recordado && !incidente.Omitida;
            if (deteccion.EsPrimera || esperadaPorPrimera || !hayHueco
                || _ultimaAlertaUtc is not { } ultima || ahoraUtc - ultima >= EntreAlertas)
            {
                // Esta alerta ya cubre la aplazada de su serie, que llevaba los mismos Tenants o menos.
                if (CubreLaAplazada(deteccion))
                    _aplazadas.Remove(deteccion.Serie);
                Alertado(id, ahoraUtc);
                return true;
            }

            _incidentes.TryAdd(id, (ahoraUtc, Omitida: true));
            if (_aplazadas.Count == 0)
                _aplazadaHastaUtc = ultima + EntreAlertas;
            // Dos ampliaciones simultáneas pueden llegar aquí en otro orden: se queda la más completa.
            if (CubreLaAplazada(deteccion))
                _aplazadas[deteccion.Serie] = (id, deteccion.Etiquetas.Count);
            return false;
        }

        public Guid? SacarVencida(DateTime ahoraUtc)
        {
            if (_aplazadas.Count == 0 || ahoraUtc < _aplazadaHastaUtc)
                return null;
            var id = _aplazadas.Values.MaxBy(a => a.Tenants).IncidenteId;
            Alertado(id, ahoraUtc);
            _aplazadaHastaUtc = ahoraUtc + EntreAlertas;
            return id;
        }

        public IReadOnlyList<Guid> SacarTodas(DateTime ahoraUtc)
        {
            var ids = _aplazadas.Values.Select(a => a.IncidenteId).Distinct().ToList();
            foreach (var id in ids)
                Alertado(id, ahoraUtc);
            return ids;
        }

        private bool CubreLaAplazada(VentanaDeslizantePorSujeto.Deteccion deteccion)
            => !_aplazadas.TryGetValue(deteccion.Serie, out var aplazada) || deteccion.Etiquetas.Count >= aplazada.Tenants;

        private void Alertado(Guid id, DateTime ahoraUtc)
        {
            _ultimaAlertaUtc = ahoraUtc;
            _incidentes.Remove(id);
            foreach (var (serie, aplazada) in _aplazadas)
            {
                if (aplazada.IncidenteId == id)
                    _aplazadas.Remove(serie);
            }
        }
    }
}
