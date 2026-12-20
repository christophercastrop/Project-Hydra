using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.Presencia;
using Microsoft.Extensions.Logging;

namespace CaeManager.Infrastructure.Comunicaciones;

/// <summary>
/// Implementación en proceso de <see cref="IPresenciaEnConversaciones"/> — singleton. Quien pierde la red sigue figurando
/// hasta que el servidor retira su circuito, unos minutos después.
/// </summary>
public sealed class PresenciaEnConversaciones(ILogger<PresenciaEnConversaciones> logger) : IPresenciaEnConversaciones
{
    private readonly object _cerrojo = new();
    private readonly Dictionary<(Guid TenantId, Guid ConversacionId), List<Entrada>> _entradas = [];

    public IEntradaEnConversacion Entrar(IdentidadEnConversacion identidad, Guid conversacionId, Action alCambiar)
    {
        var entrada = new Entrada(this, (identidad.TenantId, conversacionId), (identidad.UsuarioId, identidad.Actor.ActorRealUsuarioId), alCambiar);
        lock (_cerrojo)
        {
            if (!_entradas.TryGetValue(entrada.Clave, out var lista))
                _entradas[entrada.Clave] = lista = [];
            lista.Add(entrada);
        }

        Avisar(entrada);
        return entrada;
    }

    /// <summary>Fuera del cerrojo y uno a uno: una pantalla muerta no impide que las demás se enteren.</summary>
    private void Avisar(Entrada origen)
    {
        Entrada[] otras;
        lock (_cerrojo)
            otras = _entradas.TryGetValue(origen.Clave, out var lista) ? [.. lista.Where(e => e != origen)] : [];

        foreach (var otra in otras)
        {
            try
            {
                otra.AlCambiar();
            }
            catch (Exception ex)
            {
                logger.LogDebug("No se pudo avisar de un cambio de presencia (circuito probablemente muerto). {Diagnostico}", DiagnosticoExcepcion.Describir(ex));
            }
        }
    }

    private sealed class Entrada(
        PresenciaEnConversaciones presencia, (Guid TenantId, Guid ConversacionId) clave,
        (Guid UsuarioId, Guid? ActorRealId) persona, Action alCambiar)
        : IEntradaEnConversacion
    {
        private bool _escribiendo;

        public (Guid TenantId, Guid ConversacionId) Clave { get; } = clave;
        public Action AlCambiar { get; } = alCambiar;

        /// <summary>El usuario efectivo y quien está detrás: con el mismo usuario y otro actor real son dos personas.</summary>
        private (Guid UsuarioId, Guid? ActorRealId) Persona { get; } = persona;

        public IReadOnlyList<PersonaEnConversacion> Otras()
        {
            lock (presencia._cerrojo)
            {
                // Ya fuera: no se sigue mirando quién hay en una conversación que se cerró.
                if (!presencia._entradas.TryGetValue(Clave, out var lista) || !lista.Contains(this))
                    return [];
                return lista.Where(e => e.Persona != Persona)
                    .GroupBy(e => e.Persona.UsuarioId)
                    .Select(g => new PersonaEnConversacion(g.Key, g.Any(e => e._escribiendo)))
                    .ToList();
            }
        }

        public void Escribiendo(bool escribiendo)
        {
            lock (presencia._cerrojo)
            {
                if (_escribiendo == escribiendo)
                    return;
                _escribiendo = escribiendo;
            }

            presencia.Avisar(this);
        }

        public void Dispose()
        {
            lock (presencia._cerrojo)
            {
                if (!presencia._entradas.TryGetValue(Clave, out var lista) || !lista.Remove(this))
                    return;
                if (lista.Count == 0)
                    presencia._entradas.Remove(Clave);
            }

            presencia.Avisar(this);
        }
    }
}