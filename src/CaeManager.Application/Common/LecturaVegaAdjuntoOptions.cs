namespace CaeManager.Application.Common;

/// <summary>
/// Interruptor propio y exclusivo de la lectura en segundo plano, por Vega, de los adjuntos de entrada
/// (<see cref="Comunicaciones.LecturaVega.LecturaVegaAdjuntosEntrantesService"/> y su hosted service, DN-K, D1 (a),
/// 2026-11-22). Apagado por defecto: la lectura en segundo plano se fusiona construida e inactiva, y el encendido es un
/// paso aparte, con el DPA.
///
/// <para>
/// Se exige además de <see cref="ExtraccionDocumentoAdjuntoOptions.Activa"/> y de Nivel 0 del Tenant propietario, nunca
/// en su lugar. Existe porque aquella puerta es compartida con F-05 (a demanda): encenderla para F-05 no debe poner a
/// Vega a leer cada adjunto que llegue. Solo la mira el camino en segundo plano; F-05 no la consulta.
/// </para>
///
/// <para>
/// <see cref="TopeDiarioPorTenant"/> acota el coste de IA (decisión de la coordinadora, 2026-11-22): falla cerrado, así
/// que encender <see cref="Activa"/> sin fijar la cifra no lee nada. La cifra la fija Chris antes del encendido; aquí no
/// hay valor por defecto a propósito.
/// </para>
/// </summary>
public class LecturaVegaAdjuntoOptions
{
    public const string SeccionConfiguracion = "LecturaVegaAdjunto";

    public bool Activa { get; set; }

    /// <summary>
    /// Lecturas guardadas (leídas o fallidas; no las que no llegaron a Vega porque el archivo agotó las suyas) que el camino en segundo plano hace como mucho
    /// por Tenant propietario y día UTC. Sin configurar, cero o negativo: no se lee nada aunque <see cref="Activa"/> esté
    /// encendida. No afecta a F-05 (a demanda). Además de las filas guardadas, cada réplica cuenta en memoria sus llamadas
    /// a Vega del día, guardaran fila o no.
    /// <para>
    /// Límite conocido: en una conmutación de líder, dos réplicas pueden coincidir un ciclo, calcular el mismo cupo y leer
    /// los mismos adjuntos. Esas filas nunca pasan del tope (unicidad por adjunto), pero ese ciclo puede costar hasta el
    /// doble de llamadas que su cupo, con 20 (el lote) como máximo por réplica. La cuenta en memoria de llamadas se pierde
    /// también en un reinicio: con un guardado que falla siempre, cada reinicio concede otro tope entero ese día.
    /// </para>
    /// </summary>
    public int? TopeDiarioPorTenant { get; set; }

    /// <summary>El tope válido, o <c>null</c> si falta o no es positivo (y entonces no se lee nada).</summary>
    public int? TopeDiarioValido => TopeDiarioPorTenant > 0 ? TopeDiarioPorTenant : null;

    /// <summary>Interruptor propio encendido y con un tope válido: lo mínimo para que el camino en segundo plano lea.</summary>
    public bool PuedeLeer => Activa && TopeDiarioValido is not null;
}
