using CaeManager.Domain.Common;

namespace CaeManager.Application.Inbound.Requisitos;

/// <summary>
/// Solo se habilita cuando todas las ranuras, incluida la de reversión, interpretan el historial.
/// Desactivar la escritura no hace compatible un lector antiguo con revisiones ya guardadas.
/// </summary>
public sealed record EscrituraHistorialRequisitos(bool LectoresCompatibles)
{
    public const string Clave = "Inbound:Requisitos:LectoresHistorialCompatibles";
    internal static Error RelevoEnCurso => Error.Crear("Requisitos.RelevoEnCurso",
        "La edición de requisitos está temporalmente desactivada durante la actualización.");
}
