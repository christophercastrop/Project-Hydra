namespace CaeManager.Infrastructure.Inbound.Autorizacion;

/// <summary>
/// Señal interna de <see cref="VinculoContratoPorCifEnBase"/> (A-5, 2026-12-12): la Asignación de Cartera se perdió mientras
/// la función esperaba el bloqueo del contrato. Lanzarla dentro de la operación de la estrategia de ejecución deshace la
/// transacción propia; el adaptador la traduce a <c>FueraDeCartera</c> y no sale de él. Vive fuera del fichero del
/// adaptador porque la guarda de <c>LectoresInboundGuardadosTests</c> solo admite allí formas de fila <c>Fila*</c>, y es
/// pública porque esa guarda compila el fuente del adaptador fuera del ensamblado.
/// </summary>
public sealed class CarteraPerdidaEnVinculoException : Exception
{
}
