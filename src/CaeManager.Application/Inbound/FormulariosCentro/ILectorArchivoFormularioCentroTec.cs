namespace CaeManager.Application.Inbound.FormulariosCentro;

/// <summary>X-7. La apertura se crea exclusivamente con el Tenant propietario y la referencia de la fila autorizada.</summary>
public interface ILectorArchivoFormularioCentroTec
{
    Task<T?> EnLecturaIndependienteAsync<T>(Func<CancellationToken, Task<T?>> lectura, CancellationToken ct) where T : class;
    Task<ArchivoFormularioCentroTec?> ResolverAsync(Guid contratoId, Guid publicacionId, string idioma, CancellationToken ct);
}

public sealed record ArchivoFormularioCentroTec(EdicionFormularioCentroTec Edicion, Func<CancellationToken, Task<Stream>> AbrirAsync)
{
    public override string ToString() => nameof(ArchivoFormularioCentroTec);
}

public sealed record EdicionFormularioCentroTec(Guid TenantPropietarioId, Guid ContratoAccesoId, Guid RequisitoId,
    Guid TipoDocumentoId, string Entidad, Guid PublicacionId, string Idioma, Guid VersionId, int NumeroVersion,
    string HuellaSha256, string Formato, int? FilasPorPagina, double? Paso, DateOnly FechaInicio, DateOnly? FechaFin,
    string? Direccion, string Elementos)
{
    public override string ToString() => nameof(EdicionFormularioCentroTec);
}
