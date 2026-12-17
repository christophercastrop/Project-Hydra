namespace CaeManager.Application.Inbound.AutorizacionesLectura.Queries.ObtenerRequerimientosTec;

/// <summary>Una opción publicada, sin identificador del archivo, rutas ni información del usuario que publicó.</summary>
public sealed record OpcionFormularioCentroTec(Guid PublicacionId, Guid RequisitoId, string Idioma, bool Colectivo);

public sealed record FormularioDisponibleTec(Guid ContratoAccesoId, Guid TipoDocumentoId, string Entidad,
    OpcionFormularioCentroTec Opcion);

public interface ILectorFormulariosCentroTec
{
    Task<T> EnInstantaneaAsync<T>(Func<CancellationToken, Task<T>> lectura, CancellationToken ct);
    Task<IReadOnlyList<FormularioDisponibleTec>> DisponiblesAsync(Guid contratoId, CancellationToken ct);
}
