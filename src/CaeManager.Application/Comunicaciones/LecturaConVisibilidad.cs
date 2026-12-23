using CaeManager.Application.Common;
using CaeManager.Application.Plataforma;

namespace CaeManager.Application.Comunicaciones;

/// <summary>
/// La única forma de decidir la visibilidad y leer después dentro de una instantánea en una Query de Comunicaciones o de
/// Visitas. Una consulta le pasa su lectura y lo que devuelve cuando no hay acceso; la pieza pone el resto, para que ninguna
/// tenga que acordarse de cada paso.
///
/// <para>
/// <b>En cada intento</b>, dentro de la instantánea estricta
/// (<see cref="IComunicacionesQueryContext.EnInstantaneaDeLecturaEstrictaAsync{T}"/>) y por este orden:
/// <list type="number">
/// <item>descarta lo memoizado del ámbito que interviene en la autorización: el alcance (<see cref="IInvalidadorAlcance"/>)
/// y cada <see cref="IMemoPorContexto"/> que no sea <see cref="IMemoDePresentacion"/>. Lo memoizado antes de abrir la
/// instantánea es de otro momento. Y abre, vacío, el marco en el que el rol efectivo se resuelve una sola vez
/// (<see cref="RolDentroDeLaInstantanea"/>); al salir se cierra con lo que tenga;</item>
/// <item>con una Sesión Privilegiada seleccionada, la revalida contra la base. Si no resuelve (cerrada, vencida o con la
/// concesión revocada) no lee nada y devuelve el valor sin acceso. Sin selección no pregunta;</item>
/// <item>vuelve a decidir la condición de solo Inbound del Tenant activo (<see cref="AmbitoComunicacionesSoloInbound"/>) y la
/// fija alrededor de la lectura. La que la guarda de servicio fijó antes del handler se decidió fuera de la instantánea. Solo
/// estrecha: un marco ya activo no se abre (<see cref="MemoriasDeAutorizacion.VolverAAcotarComunicacionesAsync"/>). Al terminar
/// el intento, también con excepción, queda el marco anterior;</item>
/// <item>ejecuta la lectura;</item>
/// <item>al salir, también con excepción o cancelación, vuelve a descartar las mismas memorias. Lo que la lectura memoizó es
/// de la foto de la instantánea, que puede ser anterior a una revocación ya confirmada: guardado, la siguiente consulta del
/// circuito lo usaría con la caducidad recién empezada.</item>
/// </list>
/// </para>
///
/// <para>
/// <b>Lo que exige a la lectura.</b> Va por el mismo DbContext de la petición (los <c>I…QueryContext</c> y el mediador del
/// ámbito), no escribe y no guarda nada de un intento para el siguiente: la estrategia de reintentos la repite entera.
/// </para>
///
/// <para>
/// <b>Lo que no cubre.</b> La memo propia de <see cref="ISesionPrivilegiadaActual"/> no se descarta al salir: queda la que se
/// revalidó dentro, con su propio vencimiento. Y el marco solo acota lo que lo consulta (<see cref="VisibilidadConversacion"/>,
/// <see cref="AlcanceDatosServiceExtensions"/> y las sugerencias del detalle): una lectura que se cierra entera al Tenant solo
/// Inbound, como «Qué hay que hacer», lo pregunta ella dentro de la instantánea.
/// </para>
/// </summary>
public sealed class LecturaConVisibilidad(
    IComunicacionesQueryContext comunicaciones, IInvalidadorAlcance invalidadorAlcance, IEnumerable<IMemoPorContexto> memos,
    ISesionPrivilegiadaActual sesionPrivilegiada, ICoordenadaSesionPrivilegiada coordenadaSesion, MemoriasDeAutorizacion memorias)
{
    private readonly IReadOnlyList<IMemoPorContexto> _memosQueAutorizan = [.. memos.Where(m => m is not IMemoDePresentacion)];

    /// <param name="lectura">Decide la visibilidad y lee. Recibe la cancelación del intento.</param>
    /// <param name="sinAcceso">
    /// Lo que se devuelve, sin leer, cuando la Sesión Privilegiada seleccionada ya no resuelve: el mismo valor (vacío o null)
    /// que la consulta da a quien no tiene acceso.
    /// </param>
    /// <param name="cancellationToken">La cancelación de la petición.</param>
    public Task<T> EjecutarAsync<T>(
        Func<CancellationToken, Task<T>> lectura, T sinAcceso, CancellationToken cancellationToken) =>
        comunicaciones.EnInstantaneaDeLecturaEstrictaAsync(async dentro =>
        {
            DescartarMemorias();
            using var rol = RolDentroDeLaInstantanea.Abrir();
            try
            {
                if (coordenadaSesion.HaySeleccionada && await sesionPrivilegiada.RevalidarAsync(dentro) is null)
                    return sinAcceso;
                using var ambito = AmbitoComunicacionesSoloInbound.Fijar(await memorias.VolverAAcotarComunicacionesAsync(dentro));
                return await lectura(dentro);
            }
            finally
            {
                DescartarMemorias();
            }
        }, cancellationToken);

    private void DescartarMemorias()
    {
        invalidadorAlcance.Invalidar();
        foreach (var memo in _memosQueAutorizan) memo.Invalidar();
    }
}
