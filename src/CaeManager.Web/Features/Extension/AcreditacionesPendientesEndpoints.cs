using CaeManager.Application.Documentos.Queries.ObtenerAcreditacionesPorProveedor;
using CaeManager.Domain.Documentos;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Services.Autorizacion;
using MediatR;

namespace CaeManager.Web.Features.Extension;

/// <summary>
/// Incremento 2 del MVP1 de integración con plataformas CAE externas vía
/// extensión de navegador (ver Project-Hydra-Negocio/tecnico/ARQUITECTURA-INTEGRACIONES.md § 14 en el
/// repositorio de negocio, y <see cref="ExtensionTokenEndpoints"/> para el
/// Incremento 1).
///
/// <para>
/// Reutiliza el ámbito de gestión y la agrupación de <see cref="ObtenerAcreditacionesPorProveedorQuery"/>
/// y pide excluir los rechazos vigentes. La respuesta HTTP contiene solo los datos que la extensión
/// usa para mostrar el listado (con el Centro de cada fila, y el canal si el Centro tiene varios para ese documento), distinguir la Plataforma CAE y tramitar la entrega del PDF.
/// El motivo interno de rechazo y la URL de acceso al canal quedan fuera del contrato HTTP.
/// </para>
/// </summary>
public static class AcreditacionesPendientesEndpoints
{
    public static IEndpointRouteBuilder MapAcreditacionesPendientesEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/extension/acreditaciones-pendientes", async (
            IMediator mediator, CancellationToken cancellationToken) =>
        {
            var proveedores = await mediator.Send(new ObtenerAcreditacionesPorProveedorQuery(SoloSubiblesExtension: true, IncluirDominios: true), cancellationToken);
            return Results.Ok(proveedores.Select(ProyectarProveedor).ToArray());
        })
        // Sesión interactiva o token de extensión, nunca clave de API de tenant. No
        // relaja nada — el alcance por cartera lo sigue imponiendo
        // IAlcanceDatosService dentro de la query con el rol real de quien
        // pide, que para la extensión es el del usuario que emitió el token.
        // Conserva el ámbito de gestión, también al minimizar los datos del DTO.
        .RequireAuthorization(Policies.SesionOExtension)
        // Con la sesión web y papel Inbound, se niega como las páginas de Outbound (O-1 (b)). Por el token, el papel es
        // el de la Asignación de Operación de Outbound que resuelve ContextoExtensionMiddleware, o el Tenant de origen.
        .DeOutbound();

        return endpoints;
    }

    private static ProveedorAcreditacionesExtensionDto ProyectarProveedor(ProveedorAcreditacionesDto proveedor) => new(
        proveedor.ProveedorPlataformaCaeId, proveedor.ProveedorNombre, proveedor.ProveedorActivo, proveedor.Dominios,
        proveedor.ProveedoresSolapados?.Select(otro => new ProveedorSolapadoExtensionDto(
            otro.ProveedorPlataformaCaeId, otro.Nombre, otro.Dominios)).ToArray(),
        proveedor.Clientes.Select(cliente => new ClienteEmpresarialAcreditacionesExtensionDto(
            cliente.ClienteNombre,
            cliente.Documentos.Select(documento => new AcreditacionPendienteExtensionDto(
                documento.AcreditacionId, documento.DocumentoId, documento.PropietarioNombre,
                documento.TipoDocumentoNombre, documento.Estado, documento.CentroNombre,
                TieneOtroCanalEnSuCentro(documento, cliente.Documentos) ? documento.CanalNombre : null)).ToArray())).ToArray());

    /// <summary>El mismo Documento va por dos canales del mismo Centro: el nombre del Centro no basta para distinguir las filas.</summary>
    private static bool TieneOtroCanalEnSuCentro(
        AcreditacionDrillDownDto documento, IReadOnlyList<AcreditacionDrillDownDto> delCliente) =>
        delCliente.Any(otra => otra.AcreditacionId != documento.AcreditacionId
                               && otra.DocumentoId == documento.DocumentoId && otra.CentroId == documento.CentroId);

    private sealed record ProveedorAcreditacionesExtensionDto(
        Guid ProveedorPlataformaCaeId, string ProveedorNombre, bool ProveedorActivo, IReadOnlyList<string>? Dominios,
        IReadOnlyList<ProveedorSolapadoExtensionDto>? ProveedoresSolapados,
        IReadOnlyList<ClienteEmpresarialAcreditacionesExtensionDto> Clientes);

    private sealed record ProveedorSolapadoExtensionDto(Guid ProveedorPlataformaCaeId, string Nombre, IReadOnlyList<string> Dominios);

    private sealed record ClienteEmpresarialAcreditacionesExtensionDto(
        string ClienteNombre, IReadOnlyList<AcreditacionPendienteExtensionDto> Documentos);

    private sealed record AcreditacionPendienteExtensionDto(
        Guid AcreditacionId, Guid DocumentoId, string PropietarioNombre, string TipoDocumentoNombre, EstadoAcreditacion Estado,
        string? CentroNombre, string? CanalNombre);
}
