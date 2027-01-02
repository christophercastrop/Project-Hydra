namespace CaeManager.Application.Asignaciones;

internal static class FechaDeBajaAsignacion
{
    internal const string Mensaje = "La baja es inmediata. Si el alta es futura, solo se puede cancelar con la misma fecha del alta.";

    // Una Asignación se cierra al escribir la baja. El intervalo vacío permite cancelar un alta futura.
    internal static bool EsProgramada(DateOnly alta, DateOnly baja, DateOnly hoy) =>
        baja > hoy && baja > alta;
}
