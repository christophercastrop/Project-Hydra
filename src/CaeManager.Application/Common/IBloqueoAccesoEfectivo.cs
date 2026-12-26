using System.Resources;
using CaeManager.Domain.Common;

namespace CaeManager.Application.Common;

/// <summary>
/// Retiene, hasta el final de la transacción en curso, las delegaciones y asignaciones ya existentes que dan acceso a la cuenta
/// actual en el Tenant activo: quien vaya a retirarlas espera a que la transacción termine. Si la retirada llegó antes, espera
/// ella aquí, y lo que se lea después ya no ve ese acceso. Una retirada que ya está esperando pasa antes que quien llega después:
/// este no retiene nada más y tiene que reintentarlo.
///
/// <para>
/// No decide nada: ni comprueba el acceso ni lo concede. Quien llama descarta después lo memoizado
/// (<see cref="MemoriasDeAutorizacion.Descartar"/>) y vuelve a comprobarlo en la misma transacción, con el equipo devuelto
/// fijado en <see cref="AmbitoEquipoBloqueado"/>. <see cref="Comunicaciones.EscrituraConVisibilidad"/> hace las tres cosas.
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

    /// <summary>
    /// Lo mismo para otra cuenta, a la que se va a dejar algo a cargo: retiene lo que le da acceso al Tenant activo, haya o no
    /// sesión. Tampoco decide nada: quien llama comprueba después el acceso de esa cuenta en la misma transacción.
    /// </summary>
    /// <param name="usuarioId">La cuenta.</param>
    /// <param name="tenantOrigenId">Su Tenant, el de la organización con la que accede.</param>
    /// <param name="cancellationToken">La cancelación de la petición.</param>
    /// <returns>Lo mismo que <see cref="BloquearAsync"/>.</returns>
    /// <exception cref="InvalidOperationException">Sin una transacción abierta.</exception>
    Task<Result<EquipoBloqueado>> BloquearCuentaAsync(
        Guid usuarioId, Guid tenantOrigenId, CancellationToken cancellationToken = default);
}

/// <summary>Los mensajes salen en el idioma de quien los pide; <see cref="Error"/> se compara por su código.</summary>
public static class BloqueoAccesoEfectivoErrores
{
    private static readonly ResourceManager Textos = new(
        "CaeManager.Application.Common.Recursos.ErroresAccesoEfectivo", typeof(BloqueoAccesoEfectivoErrores).Assembly);

    /// <summary>
    /// Alguien está cambiando el acceso: no ha terminado dentro del tope de espera, o ya esperaba su turno y pasa antes.
    /// </summary>
    public static Error EsperaAgotada => Error.Crear("Acceso.CambioEnCurso", Textos.GetString("CambioEnCurso")!);

    /// <summary>
    /// Alguien se ha incorporado al equipo del Coordinador CAE después de retener el acceso, y sin contar con él no se alcanza
    /// lo pedido. Reintentando ya queda retenido.
    /// </summary>
    public static Error CambioDeEquipo => Error.Crear("Acceso.CambioDeEquipo", Textos.GetString("CambioDeEquipo")!);
}