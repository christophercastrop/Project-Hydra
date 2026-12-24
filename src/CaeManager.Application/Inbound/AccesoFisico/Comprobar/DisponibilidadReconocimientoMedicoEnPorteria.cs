using CaeManager.Application.Inbound.ConsentimientoLectura;

namespace CaeManager.Application.Inbound.AccesoFisico.Comprobar;

/// <summary>
/// Dónde nombra la portería el reconocimiento médico entre lo que falta (decisión del 2026-12-24): en Development y en el
/// despliegue de staging, y siempre con la opción encendida. Lo decide el servidor en cada comprobación; apagada, sale el rótulo
/// genérico de los requisitos que revelan salud.
/// </summary>
/// <remarks>
/// Usa el mismo identificador de despliegue que <see cref="DisponibilidadAutorizacionUnica"/>, pero la regla es propia: abrir una
/// en producción no abre la otra. Con «produccion», o con dos valores distintos a la vez, está siempre cerrada. Sin identificador,
/// o con otro, solo se abre en Development. Abrir producción es un cambio expreso de esta regla, después de la revisión del DPD.
/// </remarks>
public sealed class DisponibilidadReconocimientoMedicoEnPorteria(string entorno, Func<string?> leerOpcion, Func<string?> leerDespliegue)
{
    public const string Clave = "Inbound:PorteriaReconocimientoMedico:Habilitada";

    public bool Disponible =>
        string.Equals(leerOpcion(), "true", StringComparison.OrdinalIgnoreCase)
        && leerDespliegue() switch
        {
            DisponibilidadAutorizacionUnica.DespliegueProduccion => false,
            DisponibilidadAutorizacionUnica.DespliegueStaging => true,
            _ => string.Equals(entorno, "Development", StringComparison.OrdinalIgnoreCase),
        };
}