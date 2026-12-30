using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Documentos.Commands.ConfirmarSubidaDesdeExtension;
using CaeManager.Application.Documentos.Commands.MarcarAcreditacionSubida;
using CaeManager.Application.Documentos.PaqueteDocumental;
using CaeManager.Application.Integraciones;
using CaeManager.Application.Plantillas;
using CaeManager.Application.Proyectos;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.TiposDocumento;
using CaeManager.Application.Trabajadores;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Documentos.Queries.PrepararEntregaArchivoExtension;

/// <summary>
/// ¿Puede salir ahora el archivo de esta Acreditación hacia el formulario de esta plataforma CAE de terceros? Es la
/// autoridad del servidor antes de entregar el archivo a la extensión de navegador: la pregunta se hace al emitir el
/// ticket y otra vez al servir el contenido, y la respuesta no sale de lo que la extensión diga haber comprobado.
///
/// <para>
/// Exige, en este orden: que la Acreditación sea visible para quien pide (<see cref="AcreditacionSubible"/>: Tenant por
/// RLS, Centro en su Asignación de Cartera y Documento en su alcance), que siga pendiente de subir por un canal de
/// plataforma de un Centro con gestión CAE y con su Documento operativo (lo mismo que la lista de la extensión), que el
/// Proveedor del canal esté activo (kill switch), que <see cref="DominioPortal"/> sea uno de sus dominios y que el Documento no se
/// generara para otro Cliente empresarial ni esté pendiente de firma obligatoria. Una copia vencida para el Centro
/// requiere confirmación antes de servir los bytes. Lo que no es
/// visible o ya no está pendiente sale como «no encontrada», sin decir cuál de las dos.
/// </para>
///
/// <para>
/// El dominio lo declara el cliente: la comprobación protege frente a una extensión desactualizada o con un error, NO
/// frente a un cliente hostil con un token válido. Lo que acota a ese cliente son la cartera, el estado pendiente, el
/// límite de ritmo y el registro de acceso.
/// </para>
/// </summary>
[AreaDelEncargo("Documentos")]
public record PrepararEntregaArchivoExtensionQuery(Guid AcreditacionId, string? DominioPortal) : IRequest<Result<EntregaArchivoExtensionDto>>;

/// <param name="DocumentoId">El Documento de la Acreditación: lo que se servirá, no lo que el cliente pida.</param>
/// <param name="HostPortal">El host ya normalizado, que queda fijado en el ticket de entrega.</param>
public record EntregaArchivoExtensionDto(Guid DocumentoId, string HostPortal)
{
    public RevisionFirmas? Revision { get; init; }
    public DateOnly? CaducadaEl { get; init; }
}

public class PrepararEntregaArchivoExtensionQueryHandler(
    IAcreditacionDocumentoPlataformaRepository acreditacionRepositorio, IDocumentoRepository documentoRepositorio,
    IAlcanceDatosService alcanceDatos, IProyectosQueryContext proyectosContext, ICentrosQueryContext centrosContext,
    IProveedoresPlataformaCaeQueryContext proveedoresContext, IDocumentosQueryContext documentosContext,
    IDestinoDeEntregaEnCanal destino)
    : IRequestHandler<PrepararEntregaArchivoExtensionQuery, Result<EntregaArchivoExtensionDto>>
{
    public const string CodigoFirmaPendiente = "Acreditacion.FirmaPendiente";
    public const string CodigoHechoParaOtroCliente = "Acreditacion.HechoParaOtroCliente";

    public async Task<Result<EntregaArchivoExtensionDto>> Handle(PrepararEntregaArchivoExtensionQuery request, CancellationToken cancellationToken)
    {
        var acreditacion = await AcreditacionSubible.CargarVisibleAsync(
            request.AcreditacionId, acreditacionRepositorio, documentoRepositorio, alcanceDatos, proyectosContext, centrosContext,
            recargar: false, cancellationToken);
        if (acreditacion is null || !await SigueEntregableAsync(acreditacion, cancellationToken))
            return Result.Fallo<EntregaArchivoExtensionDto>(AcreditacionSubible.NoEncontrada);

        var canalId = acreditacion.CanalGestionDocumentalId;
        if (!await PortalDelCanalAcreditacion.ProveedorActivoAsync(canalId, centrosContext, proveedoresContext, cancellationToken))
            return Result.Fallo<EntregaArchivoExtensionDto>(Error.Crear(
                ConfirmarSubidaDesdeExtensionCommandHandler.CodigoConectorInactivo, "Este conector está desactivado temporalmente."));

        var host = ResolucionProveedorPlataformaCaeService.ExtraerHost(request.DominioPortal);
        if (host is null)
            return Result.Fallo<EntregaArchivoExtensionDto>(Error.Crear(
                ConfirmarSubidaDesdeExtensionCommandHandler.CodigoPortalNoDeclarado,
                "La extensión no indicó en qué portal va el documento. Actualiza la extensión e inténtalo de nuevo."));

        if (!await PortalDelCanalAcreditacion.HostEsDelProveedorAsync(canalId, host, centrosContext, proveedoresContext, cancellationToken))
            return Result.Fallo<EntregaArchivoExtensionDto>(Error.Crear(
                ConfirmarSubidaDesdeExtensionCommandHandler.CodigoPortalAjeno, await MensajePortalAjenoAsync(canalId, cancellationToken)));

        // Sigue en la lista hasta que alguien la marque «No requerida», aunque ya esté el de este Cliente empresarial: quien la pide lee por qué
        // este no vale y qué hacer.
        if (await destino.ComprobarAsync(canalId, acreditacion.DocumentoId, cancellationToken) is not { } salida)
            return Result.Fallo<EntregaArchivoExtensionDto>(AcreditacionSubible.NoEncontrada);
        if (salida.EsAjeno)
            return Result.Fallo<EntregaArchivoExtensionDto>(Error.Crear(
                CodigoHechoParaOtroCliente, "Este documento se generó para otro cliente o para un centro que ya no está. Genera o sube el de este centro; si ya lo tienes, marca esta acreditación como «No requerida»."));

        if (salida.FaltaFirma)
            return Result.Fallo<EntregaArchivoExtensionDto>(Error.Crear(
                CodigoFirmaPendiente, "Falta acreditar la firma obligatoria de esta copia. No se puede subir al portal."));

        return Result.Exito(new EntregaArchivoExtensionDto(acreditacion.DocumentoId, host)
        {
            Revision = salida.Revision,
            CaducadaEl = salida.Vencimiento < DiaDeNegocio.Hoy() ? salida.Vencimiento : null
        });
    }

    /// <summary>
    /// Lo que <c>ObtenerAcreditacionesPorProveedorQuery</c> pide a una fila de la lista de la extensión. Solo vale
    /// <see cref="EstadoAcreditacion.PendienteDeSubir"/>: una Acreditación Subida o Aceptada ya no necesita el archivo y
    /// una Rechazada exige antes una versión nueva, que la deja de nuevo pendiente.
    /// </summary>
    private async Task<bool> SigueEntregableAsync(AcreditacionDocumentoPlataforma acreditacion, CancellationToken cancellationToken)
    {
        if (acreditacion.Estado != EstadoAcreditacion.PendienteDeSubir)
            return false;

        var canalVigente = await (
            from canal in centrosContext.CanalesGestionDocumental
            where canal.Id == acreditacion.CanalGestionDocumentalId && canal.Tipo == TipoCanalGestion.Plataforma
            join centro in centrosContext.Centros on canal.CentroId equals centro.Id
            where centro.GestionCae != ModalidadGestionCae.SinGestionCae
            select canal.Id).AnyAsync(cancellationToken);

        return canalVigente && await documentosContext.Documentos.Operativos()
            .AnyAsync(d => d.Id == acreditacion.DocumentoId, cancellationToken);
    }

    private async Task<string> MensajePortalAjenoAsync(Guid canalGestionDocumentalId, CancellationToken cancellationToken)
    {
        var nombre = await PortalDelCanalAcreditacion.NombreProveedorAsync(
            canalGestionDocumentalId, centrosContext, proveedoresContext, cancellationToken);

        return nombre is null
            ? "Este documento es de otra Plataforma CAE: no se puede poner en este portal."
            : $"Este documento es de otra Plataforma CAE: debe subirse en la Plataforma CAE {nombre}, no se puede poner en este portal.";
    }
}

public interface IDestinoDeEntregaEnCanal
{
    Task<(bool EsAjeno, bool FaltaFirma, DateOnly? Vencimiento, RevisionFirmas? Revision)?> ComprobarAsync(Guid canalId, Guid documentoId, CancellationToken cancellationToken);
}

/// <summary>Contrasta el destino del documento y sus renovaciones con el Centro del canal ya autorizado.</summary>
public sealed class DestinoDeEntregaEnCanal(
    ICentrosQueryContext centrosContext, IPlantillasQueryContext plantillasContext,
    ITrabajadoresQueryContext trabajadoresContext, IDocumentosQueryContext documentosContext,
    ITiposDocumentoQueryContext tiposContext) : IDestinoDeEntregaEnCanal
{
    public async Task<(bool EsAjeno, bool FaltaFirma, DateOnly? Vencimiento, RevisionFirmas? Revision)?> ComprobarAsync(Guid canalId, Guid documentoId, CancellationToken cancellationToken)
    {
        var destino = await (
            from canal in centrosContext.CanalesGestionDocumental
            where canal.Id == canalId
            join fila in centrosContext.Centros.ConIdDeClienteEmpresarial() on canal.CentroId equals fila.Centro.Id
            select new { fila.Centro.TenantId, fila.ClienteEmpresarialId, canal.CentroId }).FirstAsync(cancellationToken);
        var control = await DocumentosHechosParaOtroCliente.FiltrarAsync(
            plantillasContext, centrosContext, trabajadoresContext, documentosContext, destino.TenantId,
            [documentoId], destino.ClienteEmpresarialId, cancellationToken);
        if (control.Ajenos.Contains(documentoId) || control.FaltaFirma(documentoId))
            return (control.Ajenos.Contains(documentoId), control.FaltaFirma(documentoId), null, null);

        var copia = await documentosContext.Documentos.Operativos().Where(d => d.Id == documentoId)
            .Select(d => new
            {
                d.EstadoVigencia,
                d.FechaVencimiento,
                d.FechaEmision,
                Meses = tiposContext.TiposDocumentoCentros
                    .Where(tc => tc.CentroId == destino.CentroId && tc.TipoDocumentoId == d.TipoDocumentoId && tc.Incluido)
                    .Select(tc => tc.PeriodicidadEspecialMeses).FirstOrDefault()
            }).SingleOrDefaultAsync(cancellationToken);
        if (copia is null) return null;
        var vigencia = VigenciaDocumento.Rehidratar(copia.EstadoVigencia, copia.FechaVencimiento);
        return (false, false, ReglaBloqueoDeAcceso.VencimientoEfectivo(new DocumentoParaAcceso(vigencia, copia.FechaEmision), copia.Meses),
            control.RevisionDe(documentoId));
    }
}
