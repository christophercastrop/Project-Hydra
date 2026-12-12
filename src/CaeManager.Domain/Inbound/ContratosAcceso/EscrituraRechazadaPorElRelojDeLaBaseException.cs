namespace CaeManager.Domain.Inbound.ContratosAcceso;

/// <summary>Cuál de los dos rechazos temporales de la base sobre el contrato de acceso fue.</summary>
public enum RechazoTemporalDeLaBase
{
    /// <summary>
    /// <c>TR_ParticipacionesContratoAcceso_SalidaIrreversible</c> (migración <c>AnadeParticipacionesContratoAcceso</c>): la
    /// participación ya empezó según el día de Madrid del <c>now()</c> de la transacción, así que se retira, no se anula.
    /// </summary>
    ParticipacionYaEmpezada,

    /// <summary>
    /// <c>TR_ActividadesContrato_CierreInmutable</c> (migración <c>RetirarConFechaAjustesYActividadesContrato</c>): la hora del
    /// cierre de la Actividad difiere más de 5 minutos del <c>now()</c> de la transacción.
    /// </summary>
    CierreDeActividadFueraDeHora,
}

/// <summary>
/// La base rechazó con su propio reloj una escritura del contrato de acceso que el dominio había aceptado con el suyo: la
/// medianoche de Madrid cayó entre una lectura y otra, o los relojes de la aplicación y de la base difieren. Solo la lanza la
/// persistencia, y solo para los dos rechazos de <see cref="RechazoTemporalDeLaBase"/>; cualquier otro 23514 sigue siendo un
/// error. <see cref="FilaId"/> es la fila que nombra el propio rechazo, para que quien lo traduce compruebe que es la suya.
/// </summary>
public sealed class EscrituraRechazadaPorElRelojDeLaBaseException(RechazoTemporalDeLaBase rechazo, Guid filaId, Exception innerException)
    : Exception("La base rechazó la escritura del contrato de acceso con su propio reloj.", innerException)
{
    public RechazoTemporalDeLaBase Rechazo { get; } = rechazo;

    public Guid FilaId { get; } = filaId;
}
