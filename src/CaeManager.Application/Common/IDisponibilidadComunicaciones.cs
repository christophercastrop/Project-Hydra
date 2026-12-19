namespace CaeManager.Application.Common;

/// <summary>
/// Si esta instalación tiene abierto el módulo Comunicaciones. Puerto del Núcleo, para que una pantalla suya no ofrezca un
/// enlace a un hilo que acabaría en «no encontrado» sin depender del módulo. No autoriza nada.
/// </summary>
public interface IDisponibilidadComunicaciones
{
    bool EstaActivo { get; }
}