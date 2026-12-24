using CaeManager.Application.Common;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;

namespace CaeManager.Application.Comunicaciones;

/// <summary>
/// Escribe sobre una o varias conversaciones reteniendo hasta confirmar las delegaciones y asignaciones que dan acceso a ellas.
/// Es a una escritura lo que <see cref="LecturaConVisibilidad"/> a una consulta: el Command le pasa lo que escribe y la pieza
/// pone el resto.
///
/// <para>
/// <b>En cada intento</b>, dentro de una sola transacción (<see cref="ITransaccionDeComando"/>) y por este orden:
/// <list type="number">
/// <item>retiene las delegaciones y asignaciones que dan acceso a la cuenta (<see cref="IBloqueoAccesoEfectivo"/>). Si alguien
/// las está retirando, espera, con un tope; si la retirada espera a su vez a otra escritura, pasa ella antes y aquí se pide
/// reintentar;</item>
/// <item>descarta lo memoizado sobre quién ve qué y vuelve a acotar Comunicaciones si el Tenant activo es solo Inbound
/// (<see cref="MemoriasDeAutorizacion"/>). Va después de retener: lo leído antes de la espera es de antes de la retirada;</item>
/// <item>relee cada conversación y comprueba su visibilidad (<see cref="AlcanceDeMensajesDeConversacion.CargarActualAsync"/>),
/// y deja pedida la comparación de su versión al guardar;</item>
/// <item>ejecuta la escritura y confirma. Quien fuera a retirarlas espera hasta aquí.</item>
/// </list>
/// Al salir, también con excepción, vuelve a descartar lo memoizado. Si la escritura no termina con éxito, descarta además lo que
/// dejó sin guardar.
/// </para>
///
/// <para>
/// <b>Lo que exige a la escritura.</b> Guarda ella (<see cref="IUnitOfWork"/>), por el mismo DbContext, y no llama a ningún
/// proveedor: la transacción retiene filas. Crea en cada intento lo que añade, porque la estrategia de reintentos la repite
/// entera sobre un contexto vacío. Dentro de una transacción ya abierta se une a ella, y quien la abrió la deshace si aquí se
/// devuelve un fallo.
/// </para>
///
/// <para>
/// <b>Si se pierde la respuesta del COMMIT</b>, no repite lo que ya se guardó
/// (<see cref="ITransaccionDeComando.EjecutarConRecuperacionAsync"/>): devuelve el resultado del intento confirmado, y lo que la
/// escritura dejó en variables de quien llama es de ese intento. Lo reconoce por su auditoría, así que una escritura que termina
/// con éxito tiene que haber guardado al menos una entidad auditada. Si no puede saberlo, lanza
/// <see cref="ConfirmacionDeComandoInciertaException"/>: quien llama no debe decir que no se guardó. Unida a una transacción
/// exterior, todo esto corresponde a quien la abrió.
/// </para>
/// </summary>
public sealed class EscrituraConVisibilidad(
    ITransaccionDeComando transaccion, IBloqueoAccesoEfectivo bloqueo, MemoriasDeAutorizacion memorias,
    IAlcanceDatosService alcance, IConversacionRepository conversaciones, IDescarteCambiosPendientes descarteCambios)
{
    /// <param name="conversacionIds">Las conversaciones sobre las que se escribe, al menos una. Basta una fuera de alcance para no escribir nada.</param>
    /// <param name="noEncontrada">Lo que se responde si una no existe o no se alcanza, sin distinguirlo.</param>
    /// <param name="escribir">Recibe las conversaciones cargadas, en orden de Id, y la cancelación del intento.</param>
    /// <param name="cancellationToken">La cancelación de la petición.</param>
    /// <exception cref="ArgumentException">No se indicó ninguna conversación: no habría acceso que comprobar.</exception>
    /// <exception cref="ConfirmacionDeComandoInciertaException">Se envió el COMMIT y no se pudo saber si se confirmó.</exception>
    public async Task<Result> EjecutarAsync(
        IReadOnlyCollection<Guid> conversacionIds, Error noEncontrada,
        Func<IReadOnlyList<Conversacion>, CancellationToken, Task<Result>> escribir, CancellationToken cancellationToken)
    {
        if (conversacionIds.Count == 0)
            throw new ArgumentException("Indica al menos una conversación.", nameof(conversacionIds));

        // Antes de abrir: un fallo dentro vacía el contexto y perdería lo que el circuito tuviera sin guardar.
        if (conversaciones.HayCambiosPendientes())
            return Result.Fallo(AlcanceDeMensajesDeConversacion.CambiosSinGuardar);

        return await transaccion.EjecutarConRecuperacionAsync(async dentro =>
        {
            var bloqueado = await bloqueo.BloquearAsync(dentro);
            if (bloqueado.EsFallido)
                return bloqueado;

            memorias.Descartar();
            try
            {
                using var equipo = AmbitoEquipoBloqueado.Fijar(bloqueado.Valor);
                using var soloInbound = AmbitoComunicacionesSoloInbound.Fijar(await memorias.VolverAAcotarComunicacionesAsync(dentro));

                var cargadas = new List<Conversacion>();
                foreach (var id in conversacionIds.Distinct().Order())
                {
                    var carga = await alcance.CargarActualAsync(conversaciones, id, noEncontrada, dentro);
                    if (carga.EsFallido)
                        // Con alguien recién incorporado al equipo no se sabe si por él la alcanzaría: que lo reintente.
                        return carga.Error == noEncontrada && bloqueado.Valor.HayIncorporaciones
                            ? Result.Fallo(BloqueoAccesoEfectivoErrores.CambioDeEquipo)
                            : carga;
                    cargadas.Add(carga.Valor);
                }

                foreach (var conversacion in cargadas)
                    conversaciones.ExigirMismaVersionAlGuardar(conversacion);
                var resultado = await escribir(cargadas, dentro);
                if (resultado.EsFallido)
                    descarteCambios.DescartarCambiosPendientes();
                return resultado;
            }
            catch
            {
                // Unida a una transacción exterior nadie más vacía el contexto, y el siguiente Command guardaría los restos.
                descarteCambios.DescartarCambiosPendientes();
                throw;
            }
            finally
            {
                memorias.Descartar();
            }
        }, cancellationToken);
    }
}