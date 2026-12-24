namespace CaeManager.Application.Seguridad.Incidentes;

/// <summary>
/// Decide si el registro de una detección encola su alerta, para una señal cuyas detecciones pueden
/// ampliarse. La detección que abre un episodio siempre alerta de su incidente. Una ampliación que
/// abre un incidente aparte alerta como mucho una vez cada <see cref="EntreAlertas"/> por sujeto; si
/// no, el incidente queda registrado sin alerta propia y se recuerda: si otra detección se agrupa en
/// él, alerta cuando abre un episodio o cuando ya ha pasado ese tiempo.
///
/// <para>
/// <b>En memoria.</b> Un reinicio vacía la lista de incidentes sin alerta propia. Todos siguen
/// registrados como Sospechado y visibles en Plataforma.
/// </para>
///
/// <para>
/// <b>Un estado por sujeto y un solo cerrojo.</b> Las ventanas de una misma señal comparten la
/// instancia, porque la función de registro las agrupa en el mismo incidente. Solo se llega aquí al
/// registrar una detección, así que el cerrojo no lo paga cada operación.
/// </para>
/// </summary>
internal sealed class LimiteAlertasPorSujeto
{
    /// <summary>Tiempo mínimo entre la última alerta de un sujeto y la de una ampliación.</summary>
    public static readonly TimeSpan EntreAlertas = TimeSpan.FromMinutes(10);

    /// <summary>Incidentes que se recuerdan por sujeto. Con la lista llena no se omite ninguna alerta.</summary>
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
        string sujeto, IncidenteRegistrado registrado, bool esPrimera, DateTime ahoraUtc, TimeSpan ventanaDeduplicacion)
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

            var alertar = estado.Decidir(registrado, esPrimera, ahoraUtc);
            if (alertar)
            {
                estado.UltimaAlertaUtc = ahoraUtc;
                estado.Incidentes.Remove(registrado.IncidenteId);
            }
            return new Decision(alertar, estado.Incidentes.Values.Count(i => i.Omitida));
        }
    }

    private void Podar(DateTime ahoraUtc, DateTime caducaAntesDe)
    {
        if (ahoraUtc - _ultimaPoda < TimeSpan.FromMinutes(1))
            return;
        _ultimaPoda = ahoraUtc;
        foreach (var (sujeto, estado) in _estados)
        {
            if (estado.UltimaUtc < caducaAntesDe)
                _estados.Remove(sujeto);
        }
    }

    private sealed class Estado
    {
        public DateTime UltimaUtc { get; set; }
        public DateTime? UltimaAlertaUtc { get; set; }

        /// <summary>
        /// Incidentes con la alerta omitida y, con <c>Omitida</c> falso, los que una detección que abre
        /// episodio encontró ya abiertos. Lo segundo cubre que esa detección llegue aquí antes que la
        /// ampliación simultánea que creó el incidente: entonces la ampliación no omite su alerta.
        /// </summary>
        public Dictionary<Guid, (DateTime Utc, bool Omitida)> Incidentes { get; } = [];

        public void Olvidar(DateTime caducaAntesDe)
        {
            foreach (var (id, incidente) in Incidentes)
            {
                if (incidente.Utc < caducaAntesDe)
                    Incidentes.Remove(id);
            }
        }

        public bool Decidir(IncidenteRegistrado registrado, bool esPrimera, DateTime ahoraUtc)
        {
            var id = registrado.IncidenteId;
            var recordado = Incidentes.TryGetValue(id, out var incidente);
            var hayHueco = recordado || Incidentes.Count < MaximoIncidentes;

            if (!registrado.EsNuevo && !(recordado && incidente.Omitida))
            {
                if (esPrimera && hayHueco)
                    Incidentes.TryAdd(id, (ahoraUtc, Omitida: false));
                return false;
            }

            var esperadaPorPrimera = recordado && !incidente.Omitida;
            if (esPrimera || esperadaPorPrimera || !hayHueco
                || UltimaAlertaUtc is not { } ultima || ahoraUtc - ultima >= EntreAlertas)
                return true;

            Incidentes.TryAdd(id, (ahoraUtc, Omitida: true));
            return false;
        }
    }
}
