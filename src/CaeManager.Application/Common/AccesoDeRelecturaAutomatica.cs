using CaeManager.Application.Plataforma;

namespace CaeManager.Application.Common;

/// <summary>
/// Lo que una pantalla llama justo antes de releer datos sin que la persona lo haya pedido: un mensaje nuevo, un cambio de
/// estado documental o un reloj. Descarta el alcance memoizado del circuito y vuelve a comprobar la Sesión Privilegiada, para
/// que a quien perdió el acceso no le llegue nada posterior a la pérdida.
///
/// <para>
/// El plazo de la memoización (<c>CaducidadAlcanceOptions</c>, 60 s como máximo, decisión del 2026-09-23) sigue valiendo para
/// lo que pide la propia persona. Aquí no: el contenido llega solo, con datos que no existían cuando aún tenía acceso.
/// </para>
///
/// <para>
/// Si la comprobación lanza, quien llama no relee y la pantalla se queda con lo que ya enseñaba. Todo ocurre con la puerta de
/// acceso a datos tomada, para que una lectura en vuelo no vuelva a memoizar lo anterior. El alcance no se calcula aquí, sino en
/// la primera consulta que lo necesite.
/// </para>
/// </summary>
public sealed class AccesoDeRelecturaAutomatica(
    PuertaAccesoDatos puerta, IInvalidadorAlcance invalidador, ISesionPrivilegiadaActual sesionPrivilegiada,
    IEnumerable<IMemoPorContexto> memos)
{
    public Task RevalidarAsync(CancellationToken cancellationToken = default) =>
        puerta.EjecutarAsync(async () =>
        {
            // Sin Sesión Privilegiada seleccionada no consulta la base.
            await sesionPrivilegiada.RevalidarAsync(cancellationToken);
            invalidador.Invalidar();
            foreach (var memo in memos) memo.Invalidar();
        }, cancellationToken);
}
