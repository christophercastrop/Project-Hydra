using CaeManager.Application.Common.Archivos;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.ContratosAcceso.LecturaInbound;
using CaeManager.Application.Inbound.InformacionCentro;

namespace CaeManager.Infrastructure.Inbound.FileStorage;

/// <summary>
/// <see cref="IAlmacenOriginalesInbound"/> sobre el almacén del Núcleo (ADR-013, K-3; hasta M2 lo implementaba el propio
/// almacén de disco). Abre un original del Tenant de la Empresa contratista desde la petición del Tenant del Cliente
/// empresarial, con el Tenant propietario que devolvió <c>app_inbound_archivo_autorizado</c> junto con la referencia, en el
/// mismo <see cref="ArchivoInboundDto"/>. Antes de tocar el almacén, la referencia tiene que existir y ser de la carpeta de
/// ese Tenant (<see cref="OriginalesInbound.EsDelTenant"/>); si no, «no existe», igual que antes. El almacén vuelve a
/// comprobar la carpeta, resuelve la ruta dentro de ella y descifra con la clave derivada de ese Tenant, nunca con la del
/// Tenant activo. La autorización la comprobó la función; la cartera, Application.
///
/// <para>
/// También <see cref="IAlmacenInformacionCentroInbound"/> (B-29, opción (a) de Chris del 2026-12-09, «Puerta revisada
/// (a)»): el PDF de la Información del Centro del Tenant TCE desde la petición del Tenant TEC, alimentado solo con el
/// <see cref="ArchivoInformacionCentroDto"/> de <c>app_inbound_tec_archivo_informacion_centro</c>, con el Tenant propietario
/// tomado de la fila de la versión y nunca del usuario. Misma guarda de carpeta y la misma única llamada al almacén
/// (<see cref="AbrirDelTenantAsync"/>), así que la lectura entre Tenants sigue teniendo un solo consumidor y un solo punto de
/// entrada.
/// </para>
/// </summary>
public sealed class AdaptadorAlmacenOriginalesInbound(IAlmacenArchivosDelTenantPropietario almacen)
    : IAlmacenOriginalesInbound, IAlmacenInformacionCentroInbound
{
    public Task<Stream> AbrirOriginalAsync(ArchivoInboundDto archivo, CancellationToken cancellationToken = default) =>
        AbrirDelTenantAsync(archivo.ArchivoUrl, archivo.TenantPropietarioId, cancellationToken);

    Task<Stream> IAlmacenInformacionCentroInbound.AbrirAsync(ArchivoInformacionCentroDto archivo, CancellationToken cancellationToken) =>
        AbrirDelTenantAsync(archivo.ArchivoUrl, archivo.TenantPropietarioId, cancellationToken);

    internal Task<Stream> AbrirFormularioAsync(Autorizacion.LectorArchivoFormularioCentroTecEnBase.Fila fila, CancellationToken ct) =>
        AbrirDelTenantAsync(fila.ArchivoUrl, fila.TenantPropietarioId, ct, CaeManager.Application.Common.LimitesArchivoSubido.TamanoMaximoBytes);

    private async Task<Stream> AbrirDelTenantAsync(string? referencia, Guid tenantPropietarioId, CancellationToken cancellationToken, long? maximoBytes = null)
    {
        if (tenantPropietarioId == Guid.Empty || referencia is not { } identificador
            || !OriginalesInbound.EsDelTenant(identificador, tenantPropietarioId))
            throw new FileNotFoundException("No encontramos el archivo solicitado.", referencia);

        return await almacen.AbrirDelTenantPropietarioAsync(identificador, tenantPropietarioId, cancellationToken, maximoBytes);
    }
}
