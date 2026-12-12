using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.InformacionCentro;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CaeManager.Application.Inbound.InformacionCentro;

/// <summary>
/// El Tenant TCE añade un documento de Información del Centro y publica su primera versión (B-29, RD 171/2004, art. 7;
/// tarjeta 15). <paramref name="Contenido"/> es el PDF que se sube para esta publicación y <paramref name="NombreArchivo"/>
/// su nombre original: el handler lo guarda en una clave nueva de la carpeta del Tenant propietario del Centro, así que
/// el archivo publicado no puede ser uno ya almacenado para otro Centro u otro módulo (revisión Codex de la #435). El plazo
/// del acuse es de <see cref="DocumentoInformacionCentro.PlazoAcuseDias"/> días (D-14).
/// <para>
/// Quien envía el Command retiene <paramref name="Contenido"/> con su propia reserva del presupuesto de memoria mientras dura:
/// el handler la hace crecer hasta cubrir el cifrado (sin esperar: <see cref="PresupuestoMemoriaAgotadoException"/> si no cabe)
/// y guarda el PDF sin copiarlo ni pedir otra reserva.
/// </para>
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public record PublicarInformacionCentroCommand(
    Guid CentroId,
    string Nombre,
    TipoInformacionCentro Tipo,
    ModalidadAcuseInformacion Modalidad,
    byte[] Contenido,
    string NombreArchivo,
    ReservaMemoriaDocumentos ReservaGuardado) : ICommand<Guid>, IComandoInbound;

/// <summary>
/// El Tenant TCE publica una versión nueva de un documento: la vigente pasa a sustituida y los acuses de todas las Empresas
/// contratistas se reabren (CA-8), porque el acuse es de una versión. <paramref name="Version"/> es la del documento que se
/// vio en pantalla (<see cref="ConcurrenciaOptimista"/>), obligatoria: un token vacío no se acepta. El PDF llega, y quien
/// envía el Command lo retiene con su reserva, como en <see cref="PublicarInformacionCentroCommand"/>.
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public record PublicarVersionInformacionCentroCommand(
    Guid DocumentoId,
    byte[] Contenido,
    string NombreArchivo,
    string Cambio,
    Guid Version,
    ReservaMemoriaDocumentos ReservaGuardado) : ICommand<Guid>, IComandoInbound;

public class PublicarInformacionCentroCommandValidator : AbstractValidator<PublicarInformacionCentroCommand>
{
    public PublicarInformacionCentroCommandValidator()
    {
        RuleFor(c => c.CentroId).NotEmpty();
        RuleFor(c => c.Nombre).NotEmpty().MaximumLength(DocumentoInformacionCentro.LongitudMaximaNombre);
        RuleFor(c => c.Tipo).IsInEnum();
        RuleFor(c => c.Modalidad).IsInEnum();
        RuleFor(c => c.Contenido).NotEmpty();
        RuleFor(c => c.NombreArchivo).NotEmpty().MaximumLength(VersionInformacionCentro.LongitudMaximaNombreArchivo);
    }
}

public class PublicarVersionInformacionCentroCommandValidator : AbstractValidator<PublicarVersionInformacionCentroCommand>
{
    public PublicarVersionInformacionCentroCommandValidator()
    {
        RuleFor(c => c.DocumentoId).NotEmpty();
        RuleFor(c => c.Version).NotEmpty();
        RuleFor(c => c.Contenido).NotEmpty();
        RuleFor(c => c.NombreArchivo).NotEmpty().MaximumLength(VersionInformacionCentro.LongitudMaximaNombreArchivo);
        RuleFor(c => c.Cambio).NotEmpty().MaximumLength(VersionInformacionCentro.LongitudMaximaCambio);
    }
}

/// <summary>
/// Orden: capacidad Gestionar del lado del Tenant TCE, Centro dentro del alcance de gestión (fuera, «no encontrado», como
/// en <c>EstablecerDocumentacionRequeridaCentroCommand</c>), PDF válido por su contenido y, solo entonces, el guardado del
/// PDF en una clave nueva de la carpeta del Tenant propietario del Centro y el alta con la huella de ese contenido. Si el
/// alta no se confirma, el PDF guardado se borra (<see cref="ArchivosInformacionCentro.GuardarOBorrarAsync"/>).
/// </summary>
public class PublicarInformacionCentroCommandHandler(
    IAutorizacionInbound autorizacionInbound,
    ICurrentUserService currentUser,
    ICentrosQueryContext centrosContext,
    IAlcanceDatosService alcanceDatos,
    IFileStorageService almacen,
    IDocumentoInformacionCentroRepository repositorio,
    IUnitOfWork unitOfWork,
    TimeProvider reloj,
    ILogger<PublicarInformacionCentroCommandHandler> logger)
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

        if (await ArchivosInformacionCentro.GuardarSiEsValidoAsync(
                request.Contenido, request.NombreArchivo, centro.TenantId, almacen, request.ReservaGuardado, cancellationToken) is not { } archivo)
            return Result.Fallo<Guid>(InformacionCentroErrores.ArchivoNoValido);

        var documento = DocumentoInformacionCentro.Publicar(
            request.CentroId, request.Nombre, request.Tipo, request.Modalidad, archivo,
            usuarioId, reloj.GetUtcNow().UtcDateTime, DiaDeNegocio.Hoy());
        repositorio.Agregar(documento);
        await ArchivosInformacionCentro.GuardarOBorrarAsync(
            unitOfWork, repositorio, documento.VersionVigente.Id, request.CentroId, almacen, archivo, logger, cancellationToken);
        return Result.Exito(documento.Id);
    }
}

/// <summary>
/// Mismo orden que <see cref="PublicarInformacionCentroCommandHandler"/>, con el Centro del documento; si el documento
/// cambió desde que se vio, el conflicto de <see cref="ConcurrenciaOptimista"/>. Dos publicaciones simultáneas que leyeron el
/// mismo token chocan al guardar: en el lote de la perdedora, el UPDATE del documento con el token viejo no afecta a ninguna
/// fila y el de la versión ya sustituida lo rechaza el disparador de sustitución irreversible, que el contexto traduce también a
/// <see cref="Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException"/>; <c>ConcurrenciaBehavior</c> lo devuelve como el
/// mismo conflicto y <see cref="ArchivosInformacionCentro.GuardarOBorrarAsync"/> borra antes el PDF de la perdedora, cuya
/// versión no está guardada. El repositorio relee el agregado que el circuito ya tenía rastreado; si aun así no tiene una
/// sola versión publicada, es el mismo conflicto y se responde sin guardar el PDF.
/// </summary>
public class PublicarVersionInformacionCentroCommandHandler(
    IAutorizacionInbound autorizacionInbound,
    ICurrentUserService currentUser,
    ICentrosQueryContext centrosContext,
    IAlcanceDatosService alcanceDatos,
    IFileStorageService almacen,
    IDocumentoInformacionCentroRepository repositorio,
    IUnitOfWork unitOfWork,
    TimeProvider reloj,
    ILogger<PublicarVersionInformacionCentroCommandHandler> logger)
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

        // El agregado leído no tiene una sola versión publicada: lo cambió otra publicación entre lecturas. Es el mismo
        // conflicto, y se responde antes de guardar el PDF, que así no queda huérfano (revisión Codex de la #543).
        if (documento.Versiones.Count(v => v.Estado == EstadoVersionInformacionCentro.Publicada) != 1)
            return Result.Fallo<Guid>(ConcurrenciaOptimista.Conflicto("el documento"));

        if (await ArchivosInformacionCentro.GuardarSiEsValidoAsync(
                request.Contenido, request.NombreArchivo, centro.TenantId, almacen, request.ReservaGuardado, cancellationToken) is not { } archivo)
            return Result.Fallo<Guid>(InformacionCentroErrores.ArchivoNoValido);

        VersionInformacionCentro nueva;
        try
        {
            nueva = documento.PublicarVersion(
                archivo, request.Cambio.Trim(), usuarioId, reloj.GetUtcNow().UtcDateTime, DiaDeNegocio.Hoy());
        }
        catch (Exception rechazo)
        {
            // El dominio rechazó la versión después de guardar el PDF y antes de cualquier escritura en la base.
            await ArchivosInformacionCentro.BorrarSinAltaAsync(almacen, archivo, logger, rechazo.GetType().Name);
            throw;
        }

        await ArchivosInformacionCentro.GuardarOBorrarAsync(
            unitOfWork, repositorio, nueva.Id, documento.CentroId, almacen, archivo, logger, cancellationToken);
        return Result.Exito(nueva.Id);
    }
}
