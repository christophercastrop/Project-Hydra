namespace CaeManager.Application.Comunicaciones.LecturaVega;

/// <summary>
/// Estado en memoria del proceso del tope diario de la lectura por Vega en segundo plano, por Tenant propietario y día
/// UTC. Singleton: <see cref="LecturaVegaAdjuntosEntrantesService"/> es scoped (un ámbito por Tenant y ciclo de un
/// minuto) y sin este estado se perdería entre ciclos. Una entrada por Tenant, que se reinicia al cambiar de día: no
/// crece con el tiempo. Guarda dos cosas:
/// <list type="bullet">
/// <item>Las llamadas a Vega de hoy, guardaran fila o no. Es la segunda cota del tope: un guardado que falla siempre
/// (sin GRANT, una política que rechaza la fila) dejaría el adjunto sin lectura y lo volvería a leer cada minuto sin que
/// el recuento de filas lo viera.</item>
/// <item>Si ya se avisó hoy de que el tope dejó adjuntos sin leer, para avisar una vez por Tenant y día.</item>
/// </list>
///
/// <para>
/// Límite: el estado es por réplica y vive en memoria. Tras una conmutación de líder o un reinicio, la réplica parte de
/// cero ese día (manda el recuento de filas) y puede avisar una vez más. Si además el guardado falla siempre, cada
/// reinicio concede otro tope entero de llamadas ese día; lo mismo si el borrado en cascada de adjuntos retira filas de
/// hoy antes de un reinicio.
/// </para>
/// </summary>
public sealed class AvisosTopeLecturaVegaAdjunto
{
    private readonly Dictionary<Guid, EstadoDelDia> _porTenant = [];
    private readonly Lock _cerrojo = new();

    /// <summary>Llamadas a Vega registradas hoy para el Tenant.</summary>
    public int LlamadasDe(Guid tenantId, DateOnly dia)
    {
        lock (_cerrojo)
            return Del(tenantId, dia).Llamadas;
    }

    public void RegistrarLlamada(Guid tenantId, DateOnly dia)
    {
        lock (_cerrojo)
            Del(tenantId, dia).Llamadas++;
    }

    /// <summary><c>true</c> solo la primera vez que se pide para ese Tenant y día; después, <c>false</c> hasta otro día.</summary>
    public bool PrimeraVez(Guid tenantId, DateOnly dia)
    {
        lock (_cerrojo)
        {
            var estado = Del(tenantId, dia);
            if (estado.Avisado)
                return false;
            estado.Avisado = true;
            return true;
        }
    }

    private EstadoDelDia Del(Guid tenantId, DateOnly dia)
    {
        if (!_porTenant.TryGetValue(tenantId, out var estado) || estado.Dia != dia)
            _porTenant[tenantId] = estado = new EstadoDelDia(dia);
        return estado;
    }

    private sealed class EstadoDelDia(DateOnly dia)
    {
        public DateOnly Dia { get; } = dia;
        public int Llamadas { get; set; }
        public bool Avisado { get; set; }
    }
}
