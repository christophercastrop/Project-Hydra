using CaeManager.Domain.Common;

namespace CaeManager.Application.Common;

/// <summary>
/// La lectura de un listado de personal que se paga al proveedor de IA. Solo la usa
/// <c>ExtraccionTrabajadoresConParserLocalService</c>, después de probar el parser local y de reservar la lectura
/// (<c>IReservaLecturasIa</c>); el resto de la aplicación pasa por <see cref="IExtraccionTrabajadoresIaService"/>.
/// </summary>
public interface ILecturaDeTrabajadoresDePago
{
    Task<LecturaDeTrabajadoresDePago> LeerAsync(byte[] contenidoPdf, CancellationToken cancellationToken = default);
}

/// <summary>El resultado y lo que costó, que se conoce también cuando la respuesta llegó y no sirvió.</summary>
public sealed record LecturaDeTrabajadoresDePago(
    Result<IReadOnlyList<TrabajadorExtraidoDto>> Resultado, string ProveedorCodigo,
    decimal? CosteEstimado = null, string? ModeloExacto = null, string? RequestId = null);
