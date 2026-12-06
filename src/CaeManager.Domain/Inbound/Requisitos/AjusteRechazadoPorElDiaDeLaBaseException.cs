namespace CaeManager.Domain.Inbound.Requisitos;

/// <summary>
/// La base rechazó el guardado de un ajuste de requisito del contrato de acceso con el disparador de «retirar con fecha»
/// (<c>ajuste_requisito_contrato_retirar_con_fecha</c>, migración <c>RetirarConFechaAjustesYActividadesContrato</c>), que
/// decide con el día de Madrid del <c>now()</c> de su transacción. El dominio ya había aceptado la escritura con el día de su
/// reloj, así que los dos días no coincidían: la medianoche de Madrid cayó entre una lectura y otra, o los relojes de la
/// aplicación y de la base difieren. Solo la lanza la persistencia, nunca otro 23514.
/// </summary>
public sealed class AjusteRechazadoPorElDiaDeLaBaseException(Exception innerException)
    : Exception("La base rechazó el ajuste con su propio día de negocio.", innerException);
