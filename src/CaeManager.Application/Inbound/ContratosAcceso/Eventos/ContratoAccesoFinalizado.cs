using System.Text.Json.Serialization;
using CaeManager.Application.BandejaSalida;

namespace CaeManager.Application.Inbound.ContratosAcceso.Eventos;

/// <summary>
/// <c>Inbound.ContratoAccesoFinalizado</c> v1: un contrato de acceso pasó a Finalizado con su cierre real
/// (<c>CerrarContratoAccesoCommand</c>; «Cerrar es Finalizar», D-21: el hecho se nombra por el estado al que llega), desde
/// Activo o desde Suspendido ya empezado (DECISION_LOG 2026-12-06). Es el mismo hecho en los dos casos, con el mismo
/// payload: el Suspendido finalizado es Finalizado en su estado efectivo (<c>ContratoAcceso.EstadoEfectivo</c>), y quien
/// se suscriba no tiene que distinguirlo. Es el
/// disparador de la cadena C-2 del plan Inbound § 3.2 (baja en cascada,
/// credenciales, entradas abiertas, reloj de conservación), que todavía no tiene suscriptores.
///
/// <para>
/// Payload v1, solo referencias: el contrato, el Centro, la Empresa contratista y la fecha de cierre. Nunca nombres.
/// </para>
///
/// <para>
/// Clave de idempotencia: el id del contrato. Un contrato se finaliza una sola vez: un Finalizado no se reabre (D-21) y
/// <c>ContratoAcceso.Finalizar</c> solo admite un contrato sin cierre real. Si un día se pudiera reabrir y volver a cerrar, la clave tendrá que
/// incluir una marca determinista del cierre (subiendo <see cref="VersionEsquema"/> si cambia el payload).
/// </para>
/// </summary>
public sealed record ContratoAccesoFinalizado(
    Guid ContratoAccesoId,
    Guid CentroId,
    Guid EmpresaContratistaId,
    DateOnly FechaCierre) : IEventoDominio
{
    public const string TipoEstable = "Inbound.ContratoAccesoFinalizado";

    [JsonIgnore]
    public string Tipo => TipoEstable;

    [JsonIgnore]
    public short VersionEsquema => 1;

    [JsonIgnore]
    public Guid AgregadoId => ContratoAccesoId;

    [JsonIgnore]
    public string ClaveIdempotencia => ContratoAccesoId.ToString("D");
}
