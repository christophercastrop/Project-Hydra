using System.Resources;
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
/// <b>Lo que no retiene.</b> Retiene las delegaciones y las asignaciones que ya existen al llamarla. Quedan fuera:
/// <list type="bullet">
/// <item>una caducidad por fecha, que ocurre sin que nadie escriba;</item>
/// <item>el rol y los demás datos de la cuenta;</item>
/// <item>la Sesión Privilegiada, que no depende de estas filas y se revalida aparte;</item>
/// <item>el Producto Contratado y la conexión de un buzón;</item>
/// <item>los Centros y las Relaciones Empresariales que dan alcance a una Empresa cuando la Asignación de Operación está acotada a
/// un Cliente empresarial;</item>
/// <item>una delegación o asignación creada después de la llamada. Si se crea y se retira antes de que la transacción termine,
/// esa retirada no espera.</item>
/// </list>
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

/// <summary>Los mensajes salen en el idioma de quien los pide; <see cref="Error"/> se compara por su código.</summary>
public static class BloqueoAccesoEfectivoErrores
{
    private static readonly ResourceManager Textos = new(
        "CaeManager.Application.Common.Recursos.ErroresAccesoEfectivo", typeof(BloqueoAccesoEfectivoErrores).Assembly);

    /// <summary>Alguien está cambiando el acceso y no ha terminado dentro del tope de espera.</summary>
    public static Error EsperaAgotada => Error.Crear("Acceso.CambioEnCurso", Textos.GetString("CambioEnCurso")!);

    /// <summary>
    /// Alguien se ha incorporado al equipo del Coordinador CAE después de retener el acceso, y sin contar con él no se alcanza
    /// lo pedido. Reintentando ya queda retenido.
    /// </summary>
    public static Error CambioDeEquipo => Error.Crear("Acceso.CambioDeEquipo", Textos.GetString("CambioDeEquipo")!);
}