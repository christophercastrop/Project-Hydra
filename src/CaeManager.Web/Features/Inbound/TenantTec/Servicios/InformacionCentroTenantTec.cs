using CaeManager.Application.Inbound.InformacionCentro;
using MediatR;

namespace CaeManager.Web.Features.Inbound.TenantTec.Servicios;

/// <summary>El PDF de una versión de la Información del Centro, ya leído, para entregarlo al navegador.</summary>
public sealed record PdfInformacionCentro(byte[] Contenido, string Nombre);

/// <summary>El resultado de acusar: el error que enseñar, o null si el acuse quedó registrado.</summary>
public sealed record ResultadoAcuseInformacion(string? Error)
{
    public bool Exito => Error is null;
}

/// <summary>
/// La Información del Centro que el Tenant TEC activo tiene que acusar (B-29, PR 4; tarjeta 24): la versión publicada de cada
/// documento con su propio acuse, el acuse (firmado con nombre y cargo, o de lectura) y el PDF. Los errores de lectura suben a
/// la pantalla; el acuse y la descarga los devuelven como valor.
/// </summary>
public interface IInformacionCentroTenantTec
{
    Task<IReadOnlyList<InformacionCentroTecFilaDto>> ListarAsync(CancellationToken ct = default);

    Task<ResultadoAcuseInformacion> AcusarAsync(Guid versionId, string? firmanteNombre, string? firmanteCargo, CancellationToken ct = default);

    /// <summary>El PDF de la versión; null si no existe o el Tenant TEC no puede leerlo (la consulta no dice cuál).</summary>
    Task<PdfInformacionCentro?> DescargarAsync(Guid versionId, CancellationToken ct = default);
}

/// <summary>
/// Con datos reales: <see cref="ObtenerInformacionCentroTecQuery"/>, <see cref="AcusarInformacionCentroCommand"/> y
/// <see cref="DescargarInformacionCentroTecQuery"/>. Toda la autorización (ParticipanteTec y Administrador) vive en esas
/// consultas y Commands; este servicio no decide nada.
/// </summary>
public sealed class InformacionCentroTenantTecConBackend(IMediator mediator) : IInformacionCentroTenantTec
{
    public Task<IReadOnlyList<InformacionCentroTecFilaDto>> ListarAsync(CancellationToken ct = default) =>
        mediator.Send(new ObtenerInformacionCentroTecQuery(), ct);

    public async Task<ResultadoAcuseInformacion> AcusarAsync(
        Guid versionId, string? firmanteNombre, string? firmanteCargo, CancellationToken ct = default)
    {
        var resultado = await mediator.Send(new AcusarInformacionCentroCommand(versionId, firmanteNombre, firmanteCargo), ct);
        return new ResultadoAcuseInformacion(resultado.EsExitoso ? null : resultado.Error.Mensaje);
    }

    public async Task<PdfInformacionCentro?> DescargarAsync(Guid versionId, CancellationToken ct = default)
    {
        await using var archivo = await mediator.Send(new DescargarInformacionCentroTecQuery(versionId), ct);
        if (archivo is null)
            return null;

        using var memoria = new MemoryStream();
        await archivo.Contenido.CopyToAsync(memoria, ct);
        return new PdfInformacionCentro(memoria.ToArray(), archivo.NombreArchivo);
    }
}
