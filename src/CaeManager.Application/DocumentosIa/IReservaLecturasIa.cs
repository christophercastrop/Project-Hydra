using CaeManager.Domain.Common;
using CaeManager.Domain.DocumentosIa;

namespace CaeManager.Application.DocumentosIa;

/// <summary>
/// Puerta única de las lecturas de pago (<see cref="LimitesLecturasIaOptions"/>). Reservar comprueba los topes y deja escrita
/// la lectura en <see cref="AuditoriaExtraccionIa"/> en una transacción propia, con las del mismo Tenant en fila: dos a la vez
/// no pueden ocupar el mismo hueco. Sin Documento, el límite de cada archivo se cuenta por su huella. La reserva cuenta desde ese momento, también si el proceso cae antes de terminar.
/// </summary>
public interface IReservaLecturasIa
{
    /// <summary>El identificador de la auditoría reservada, o el error de <see cref="LimitesLecturasIa"/> si no cabe otra lectura.</summary>
    Task<Result<Guid>> ReservarAsync(string hashSha256, string tipoEsperado, Guid? documentoId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Si ahora mismo cabría esta lectura, sin reservarla: evita preparar un archivo que no se va a poder enviar. Informa;
    /// quien decide es la reserva.
    /// </summary>
    Task<Result> ComprobarCupoAsync(string hashSha256, Guid? documentoId, CancellationToken cancellationToken = default);

    /// <summary>Cierra la reserva con lo que pasó, en una transacción propia: quien llama puede deshacer lo suyo después.</summary>
    Task CompletarAsync(Guid auditoriaId, DesenlaceLecturaIa desenlace, CancellationToken cancellationToken = default);

    /// <summary>Suelta lo que se recordaba de una reserva que se cerró por otro camino.</summary>
    void Olvidar(Guid auditoriaId) { }

    /// <summary>
    /// El límite de este Documento si ya lo agotó, o <c>null</c>. No dice el del Tenant: con ese la lectura solo espera. Informa;
    /// quien decide es la reserva.
    /// </summary>
    Task<Error?> LimiteDelDocumentoAsync(Guid documentoId, CancellationToken cancellationToken = default);
}
