using CaeManager.Application.Plataforma;

namespace CaeManager.Application.Common;

/// <summary>
/// Lo que una pantalla llama justo antes de releer datos sin que la persona lo haya pedido: un mensaje nuevo, un cambio de
/// estado documental o un reloj. Descarta el alcance memoizado del circuito y vuelve a comprobar la Sesión Privilegiada: la
/// relectura no usa un alcance de cartera u operación calculado antes del aviso. La ventana que queda es lo que tarda la propia
/// relectura, y la vigencia de la sesión de la persona no se comprueba aquí.
///
/// <para>
/// El plazo de la memoización (<c>CaducidadAlcanceOptions</c>, 60 s como máximo, decisión del 2026-09-23) sigue valiendo para
/// lo que pide la propia persona. Aquí no: el contenido llega solo, con datos que no existían cuando aún tenía acceso.
/// </para>
///
/// <para>
/// Solo se relee si devuelve <c>true</c>. Con una Sesión Privilegiada seleccionada que ya no es válida devuelve <c>false</c>:
/// no es un fallo. Si lanza, tampoco se relee: la pantalla se queda con lo que ya enseñaba y lo dice. Todo ocurre con la puerta de
/// acceso a datos tomada, para que una lectura en vuelo no vuelva a memoizar lo anterior. El alcance no se calcula aquí, sino en
/// la primera consulta que lo necesite.
/// </para>
/// </summary>
public sealed class AccesoDeRelecturaAutomatica(
    PuertaAccesoDatos puerta, IInvalidadorAlcance invalidador, ISesionPrivilegiadaActual sesionPrivilegiada,
    ICoordenadaSesionPrivilegiada coordenada, IEnumerable<IMemoPorContexto> memos)
{
    /// <returns>Si se puede releer.</returns>
    public Task<bool> RevalidarAsync(CancellationToken cancellationToken = default) =>
        puerta.EjecutarAsync(async () =>
        {
            // Antes de comprobar: la propia revocación puede retirar la selección mientras se comprueba.
            var haySeleccionada = coordenada.HaySeleccionada;
            // Sin Sesión Privilegiada seleccionada no consulta la base.
            var sesion = await sesionPrivilegiada.RevalidarAsync(cancellationToken);
            invalidador.Invalidar();
            foreach (var memo in memos) memo.Invalidar();
            return sesion is not null || !haySeleccionada;
        }, cancellationToken);
}
