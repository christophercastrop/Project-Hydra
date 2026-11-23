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
/// </summary>
public class LecturaVegaAdjuntoOptions
{
    public const string SeccionConfiguracion = "LecturaVegaAdjunto";

    public bool Activa { get; set; }
}
