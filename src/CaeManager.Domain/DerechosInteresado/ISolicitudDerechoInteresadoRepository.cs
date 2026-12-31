namespace CaeManager.Domain.DerechosInteresado;

/// <summary>
/// Solicitudes de derechos del interesado del Tenant actual (el filtro global y la RLS lo acotan; nunca se pasa el
/// Tenant como parámetro).
/// </summary>
public interface ISolicitudDerechoInteresadoRepository
{
    /// <summary>La solicitud del Tenant actual, con seguimiento, para cambiar su estado.</summary>
    Task<SolicitudDerechoInteresado?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Una página del Tenant propietario por vencimiento, fecha de registro e identificador.</summary>
    Task<PaginaSolicitudesDerecho> ListarAsync(int pagina, CancellationToken cancellationToken);

    /// <summary>Solo plazos efectivos, sin identidades ni descripciones, para los avisos del Tenant propietario.</summary>
    Task<IReadOnlyList<DateOnly>> PlazosAbiertosHastaAsync(DateOnly hasta, CancellationToken cancellationToken);

    void Agregar(SolicitudDerechoInteresado solicitud);
}

public sealed record FilaSolicitudDerecho(
    Guid Id, TipoDerechoInteresado Tipo, string NombreInteresado, EstadoSolicitudDerecho Estado, DateOnly PlazoVencimiento);

public sealed record PaginaSolicitudesDerecho(IReadOnlyList<FilaSolicitudDerecho> Filas, int Pagina, int Total)
{
    public const int Tamano = 20;
    public int TotalPaginas => CalcularPaginas(Total);
    public static int CalcularPaginas(int total) => total == 0 ? 1 : 1 + (total - 1) / Tamano;
}
