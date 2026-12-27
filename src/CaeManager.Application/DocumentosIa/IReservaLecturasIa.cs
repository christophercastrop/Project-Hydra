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

    /// <summary>Cierra la reserva con lo que pasó, en una transacción propia: quien llama puede deshacer lo suyo después.</summary>
    Task CompletarAsync(Guid auditoriaId, DesenlaceLecturaIa desenlace, CancellationToken cancellationToken = default);

    /// <summary>
    /// El tope que impediría leer ahora este listado de personal, o <c>null</c>. El del Tenant solo se da si ya consta una lectura
    /// suya con IA: sin ella, puede leerlo el parser local. Solo informa: quien decide es la reserva.
    /// </summary>
    Task<Error?> LimiteAlcanzadoAsync(Guid documentoId, CancellationToken cancellationToken = default);
}
