using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Common.Archivos;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.InformacionCentro;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.InformacionCentro;

/// <summary>
/// El Tenant TCE añade un documento de Información del Centro y publica su primera versión (B-29, RD 171/2004, art. 7;
/// tarjeta 15). <paramref name="ArchivoUrl"/> es la clave de un PDF ya almacenado en la carpeta del Tenant propietario del
/// Centro, y <paramref name="NombreArchivo"/> su nombre original. El plazo del acuse es de
/// <see cref="DocumentoInformacionCentro.PlazoAcuseDias"/> días (D-14).
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public record PublicarInformacionCentroCommand(
    Guid CentroId,
    string Nombre,
    TipoInformacionCentro Tipo,
    ModalidadAcuseInformacion Modalidad,
    string ArchivoUrl,
    string NombreArchivo) : ICommand<Guid>, IComandoInbound;

/// <summary>
/// El Tenant TCE publica una versión nueva de un documento: la vigente pasa a sustituida y los acuses de todas las Empresas
/// contratistas se reabren (CA-8), porque el acuse es de una versión. <paramref name="Version"/> es la del documento que se
/// vio en pantalla (<see cref="ConcurrenciaOptimista"/>).
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public record PublicarVersionInformacionCentroCommand(
    Guid DocumentoId,
    string ArchivoUrl,
    string NombreArchivo,
    string Cambio,
    Guid Version) : ICommand<Guid>, IComandoInbound;

public class PublicarInformacionCentroCommandValidator : AbstractValidator<PublicarInformacionCentroCommand>
{
    public PublicarInformacionCentroCommandValidator()
    {
        RuleFor(c => c.CentroId).NotEmpty();
        RuleFor(c => c.Nombre).NotEmpty().MaximumLength(DocumentoInformacionCentro.LongitudMaximaNombre);
        RuleFor(c => c.Tipo).IsInEnum();
        RuleFor(c => c.Modalidad).IsInEnum();
        RuleFor(c => c.ArchivoUrl).NotEmpty().MaximumLength(VersionInformacionCentro.LongitudMaximaArchivoUrl);
        RuleFor(c => c.NombreArchivo).NotEmpty().MaximumLength(VersionInformacionCentro.LongitudMaximaNombreArchivo);
    }
}

public class PublicarVersionInformacionCentroCommandValidator : AbstractValidator<PublicarVersionInformacionCentroCommand>
{
    public PublicarVersionInformacionCentroCommandValidator()
    {
        RuleFor(c => c.DocumentoId).NotEmpty();
        RuleFor(c => c.ArchivoUrl).NotEmpty().MaximumLength(VersionInformacionCentro.LongitudMaximaArchivoUrl);
        RuleFor(c => c.NombreArchivo).NotEmpty().MaximumLength(VersionInformacionCentro.LongitudMaximaNombreArchivo);
        RuleFor(c => c.Cambio).NotEmpty().MaximumLength(VersionInformacionCentro.LongitudMaximaCambio);
    }
}

/// <summary>
/// Orden: capacidad Gestionar del lado del Tenant TCE, Centro dentro del alcance de gestión (fuera, «no encontrado», como
/// en <c>EstablecerDocumentacionRequeridaCentroCommand</c>), PDF válido de la carpeta del Tenant propietario del Centro y,
/// solo entonces, el alta con la huella calculada del contenido almacenado.
/// </summary>
public class PublicarInformacionCentroCommandHandler(
    IAutorizacionInbound autorizacionInbound,
    ICurrentUserService currentUser,
    ICentrosQueryContext centrosContext,
    IAlcanceDatosService alcanceDatos,
    IVerificadorArchivoAlmacenado verificador,
    IFileStorageService almacen,
    IDocumentoInformacionCentroRepository repositorio,
    IUnitOfWork unitOfWork,
    TimeProvider reloj)
    : IRequestHandler<PublicarInformacionCentroCommand, Result<Guid>>
{
    public async Task<Result<Guid>> Handle(PublicarInformacionCentroCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return Result.Fallo<Guid>(AutorizacionInboundErrores.SinCapacidad);

        if (await currentUser.ObtenerUsuarioActualIdAsync() is not { } usuarioId)
            return Result.Fallo<Guid>(InformacionCentroErrores.CentroNoEncontrado);

        var centro = await centrosContext.Centros
            .Where(c => c.Id == request.CentroId && !c.EstaEliminado)
            .Select(c => new { c.TenantId })
            .FirstOrDefaultAsync(cancellationToken);
        if (centro is null || !await alcanceDatos.CentroParaGestionVisibleAsync(request.CentroId, cancellationToken))
            return Result.Fallo<Guid>(InformacionCentroErrores.CentroNoEncontrado);

        var huella = await ArchivosInformacionCentro.HuellaSiEsValidoAsync(
            request.ArchivoUrl, request.NombreArchivo, centro.TenantId, verificador, almacen, cancellationToken);
        if (huella is null)
            return Result.Fallo<Guid>(InformacionCentroErrores.ArchivoNoValido);

        var ahora = reloj.GetUtcNow().UtcDateTime;
        var documento = DocumentoInformacionCentro.Publicar(
            request.CentroId, request.Nombre, request.Tipo, request.Modalidad,
            new VersionInformacionCentro.ArchivoPublicado(request.ArchivoUrl, request.NombreArchivo.Trim(), huella),
            usuarioId, ahora, DiaDeNegocio.Hoy());
        repositorio.Agregar(documento);
        await unitOfWork.SaveChangesAsync(cancellationToken);
        return Result.Exito(documento.Id);
    }
}

/// <summary>
/// Mismo orden que <see cref="PublicarInformacionCentroCommandHandler"/>, con el Centro del documento; si el documento
/// cambió desde que se vio, el conflicto de <see cref="ConcurrenciaOptimista"/>. Dos publicaciones simultáneas chocan en el
/// token del documento y, en la base, en el índice de una sola versión publicada por documento.
/// </summary>
public class PublicarVersionInformacionCentroCommandHandler(
    IAutorizacionInbound autorizacionInbound,
    ICurrentUserService currentUser,
    ICentrosQueryContext centrosContext,
    IAlcanceDatosService alcanceDatos,
    IVerificadorArchivoAlmacenado verificador,
    IFileStorageService almacen,
    IDocumentoInformacionCentroRepository repositorio,
    IUnitOfWork unitOfWork,
    TimeProvider reloj)
    : IRequestHandler<PublicarVersionInformacionCentroCommand, Result<Guid>>
{
    public async Task<Result<Guid>> Handle(PublicarVersionInformacionCentroCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return Result.Fallo<Guid>(AutorizacionInboundErrores.SinCapacidad);

        if (await currentUser.ObtenerUsuarioActualIdAsync() is not { } usuarioId)
            return Result.Fallo<Guid>(InformacionCentroErrores.DocumentoNoEncontrado);

        var documento = await repositorio.ObtenerConVersionesAsync(request.DocumentoId, cancellationToken);
        if (documento is null || documento.EstaEliminado)
            return Result.Fallo<Guid>(InformacionCentroErrores.DocumentoNoEncontrado);

        var centro = await centrosContext.Centros
            .Where(c => c.Id == documento.CentroId && !c.EstaEliminado)
            .Select(c => new { c.TenantId })
            .FirstOrDefaultAsync(cancellationToken);
        if (centro is null || !await alcanceDatos.CentroParaGestionVisibleAsync(documento.CentroId, cancellationToken))
            return Result.Fallo<Guid>(InformacionCentroErrores.DocumentoNoEncontrado);

        if (ConcurrenciaOptimista.Verificar(documento, request.Version, "el documento") is { } conflicto)
            return Result.Fallo<Guid>(conflicto);

        var huella = await ArchivosInformacionCentro.HuellaSiEsValidoAsync(
            request.ArchivoUrl, request.NombreArchivo, centro.TenantId, verificador, almacen, cancellationToken);
        if (huella is null)
            return Result.Fallo<Guid>(InformacionCentroErrores.ArchivoNoValido);

        var nueva = documento.PublicarVersion(
            new VersionInformacionCentro.ArchivoPublicado(request.ArchivoUrl, request.NombreArchivo.Trim(), huella),
            request.Cambio.Trim(), usuarioId, reloj.GetUtcNow().UtcDateTime, DiaDeNegocio.Hoy());
        await unitOfWork.SaveChangesAsync(cancellationToken);
        return Result.Exito(nueva.Id);
    }
}
