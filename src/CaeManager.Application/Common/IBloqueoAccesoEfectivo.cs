using CaeManager.Domain.Common;

namespace CaeManager.Application.Common;

/// <summary>
/// Retiene, hasta el final de la transacción en curso, lo que hoy da acceso a la cuenta actual en el Tenant activo: quien vaya
/// a retirarlo espera a que la transacción termine. Si la retirada llegó antes, espera ella aquí, y lo que se lea después ya no
/// ve ese acceso.
///
/// <para>
/// No decide nada: ni comprueba el acceso ni lo concede. Quien llama descarta después lo memoizado
/// (<see cref="MemoriasDeAutorizacion.Descartar"/>) y vuelve a comprobarlo en la misma transacción, con el equipo devuelto
/// fijado en <see cref="AmbitoEquipoBloqueado"/>. <see cref="Comunicaciones.EscrituraConVisibilidad"/> hace las tres cosas.
/// </para>
///
/// <para>
/// <b>Lo que no retiene.</b> Una caducidad por fecha, que ocurre sin que nadie escriba; el rol y los demás datos de la cuenta; la Sesión
/// Privilegiada, que no depende de estas filas y se revalida aparte; el Producto Contratado; y la conexión de un buzón.
/// </para>
/// </summary>
public interface IBloqueoAccesoEfectivo
{
    /// <returns>
    /// Las cuentas cuya cartera queda retenida: la actual y las de su equipo. O
    /// <see cref="BloqueoAccesoEfectivoErrores.EsperaAgotada"/>: entonces la transacción ya no sirve y hay que deshacerla.
    /// </returns>
    /// <exception cref="InvalidOperationException">Sin una transacción abierta.</exception>
    Task<Result<EquipoBloqueado>> BloquearAsync(CancellationToken cancellationToken = default);
}

public static class BloqueoAccesoEfectivoErrores
{
    /// <summary>Alguien está cambiando el acceso y no ha terminado dentro del tope de espera.</summary>
    public static readonly Error EsperaAgotada = Error.Crear(
        "Acceso.CambioEnCurso",
        "Alguien está cambiando ahora mismo los permisos de esta cuenta y no se ha guardado nada. Vuelve a intentarlo en unos segundos.");

    /// <summary>
    /// Alguien se ha incorporado al equipo del Coordinador CAE después de retener el acceso, y sin contar con él no se alcanza
    /// lo pedido. Reintentando ya queda retenido.
    /// </summary>
    public static readonly Error CambioDeEquipo = Error.Crear(
        "Acceso.CambioDeEquipo", "Tu equipo acaba de cambiar y no se ha guardado nada. Vuelve a intentarlo.");
}