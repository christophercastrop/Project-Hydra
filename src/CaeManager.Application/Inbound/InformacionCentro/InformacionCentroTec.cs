using System.Security.Cryptography;
using CaeManager.Application.Common;
using CaeManager.Application.Common.Archivos;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Tenants;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.InformacionCentro;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.Logging;

namespace CaeManager.Application.Inbound.InformacionCentro;

/// <summary>
/// La Información del Centro que el Tenant TEC activo tiene que recibir (tarjeta 24): la versión publicada de cada
/// documento de los Centros donde hoy tiene la lectura efectiva de un contrato de acceso, con su propio acuse. Sale de la
/// lectura entre Tenants <see cref="ILectorInformacionCentroTec"/>.
///
/// <para>
/// Lado del Tenant TEC (DN-2): como las demás lecturas del Tenant TEC, solo con la capacidad ParticipanteTec y siendo
/// Administrador (su Administrador propio o el del Operador CAE externo que lo opera en Outbound); para el resto, lista
/// vacía y sin leer.
/// </para>
/// </summary>
[AreaDelEncargo("AutorizacionesLectura")]
public record ObtenerInformacionCentroTecQuery : IRequest<IReadOnlyList<InformacionCentroTecFilaDto>>;

public class ObtenerInformacionCentroTecQueryHandler(
    IAutorizacionInbound autorizacionInbound,
    ICurrentUserService currentUser,
    ILectorInformacionCentroTec lector)
    : IRequestHandler<ObtenerInformacionCentroTecQuery, IReadOnlyList<InformacionCentroTecFilaDto>>
{
    public async Task<IReadOnlyList<InformacionCentroTecFilaDto>> Handle(ObtenerInformacionCentroTecQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.ParticipanteTec, cancellationToken)
            || !await AutorizacionLecturaAutoridad.EsAdministradorAsync(currentUser))
            return [];

        return await lector.ListarAsync(cancellationToken);
    }
}

/// <summary>
/// El Tenant TEC acusa la versión vigente de un documento (CA-8): firmada, con el nombre y el cargo de quien firma
/// (duda 17), o leída, sin firmante. El acuse es del Tenant TCE, su Tenant propietario, y lo escribe la función definer con
/// el Tenant TEC, el usuario y el Tenant de origen del contexto firmado. Idempotente: acusar dos veces devuelve el primero.
///
/// <para>
/// Lado del Tenant TEC: sin <see cref="IComandoInbound"/> (con el marcador, la guarda de servicio lo negaba con papel
/// Outbound), como <c>SubirDocumentoRequerimientoTecCommand</c>; lo autoriza ParticipanteTec, que niega el papel Inbound.
/// </para>
/// </summary>
[AreaDelEncargo("AutorizacionesLectura")]
public record AcusarInformacionCentroCommand(Guid VersionId, string? FirmanteNombre, string? FirmanteCargo) : ICommand<Guid>
{
    // Leído no lleva firmante. La función comprueba la modalidad de la versión.
    internal bool FirmanteValido() =>
        (FirmanteNombre is null && FirmanteCargo is null)
        || (FirmanteNombre?.Any(char.IsLetterOrDigit) == true && FirmanteCargo?.Any(char.IsLetterOrDigit) == true);
}

public class AcusarInformacionCentroCommandValidator : AbstractValidator<AcusarInformacionCentroCommand>
{
    public AcusarInformacionCentroCommandValidator()
    {
        RuleFor(c => c.VersionId).NotEmpty();
        RuleFor(c => c).Must(c => c.FirmanteValido()).WithMessage(InformacionCentroErrores.FaltaFirmante.Mensaje);
        RuleFor(c => c.FirmanteNombre).MaximumLength(AcuseInformacionCentro.LongitudMaximaFirmante);
        RuleFor(c => c.FirmanteCargo).MaximumLength(AcuseInformacionCentro.LongitudMaximaFirmante);
    }
}

public class AcusarInformacionCentroCommandHandler(
    IAutorizacionInbound autorizacionInbound,
    ICurrentUserService currentUser,
    ILectorInformacionCentroTec lector)
    : IRequestHandler<AcusarInformacionCentroCommand, Result<Guid>>
{
    public async Task<Result<Guid>> Handle(AcusarInformacionCentroCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.ParticipanteTec, cancellationToken))
            return Result.Fallo<Guid>(AutorizacionInboundErrores.SinCapacidad);

        if (!await AutorizacionLecturaAutoridad.EsAdministradorAsync(currentUser))
            return Result.Fallo<Guid>(AutorizacionLecturaAutoridad.SoloAdministrador);

        if (!request.FirmanteValido())
            return Result.Fallo<Guid>(InformacionCentroErrores.FaltaFirmante);

        // El lector comprueba la cuenta en el Tenant de origen bajo la misma RLS que el acuse.
        // La operación Outbound sigue siendo necesaria cuando el Tenant TEC no es el de origen.
        if (lector is not IAdministradorDelTenantPropietario cuentas
            || await currentUser.ObtenerUsuarioActualIdAsync() is not { } actor
            || await currentUser.ObtenerTenantOrigenIdAsync() is not { } origen
            || !await AutorizacionLecturaAutoridad.SigueSiendoAdministradorAsync(currentUser, cuentas, actor, origen, cancellationToken)
            || !await autorizacionInbound.TieneAsync(CapacidadInbound.ParticipanteTec, cancellationToken))
            return Result.Fallo<Guid>(AutorizacionInboundErrores.SinCapacidad);

        return await lector.AcusarAsync(request.VersionId, request.FirmanteNombre, request.FirmanteCargo, cancellationToken);
    }
}

/// <summary>
/// El PDF de la versión vigente de un documento, para el Tenant TEC (opción (a) de Chris del 2026-12-09, «Puerta revisada
/// (a)»). Orden: ParticipanteTec y Administrador, como la lista; la referencia y el Tenant propietario los da la función
/// definer (<see cref="ILectorInformacionCentroTec.ArchivoAsync"/>), que exige hoy la lectura efectiva del Tenant TEC en un
/// contrato de acceso del Centro; el almacén se abre solo con ese DTO (<see cref="IAlmacenInformacionCentroInbound"/>), que
/// rechaza una referencia fuera de la carpeta del Tenant propietario; y el contenido se sirve solo si su SHA-256 es la
/// huella publicada, la misma que el Tenant TEC acusa. Cualquier fallo responde null («no encontrado»), sin decir cuál.
/// </summary>
[AreaDelEncargo("AutorizacionesLectura")]
public record DescargarInformacionCentroTecQuery(Guid VersionId) : IRequest<ArchivoInformacionCentroDescargado?>;

public class DescargarInformacionCentroTecQueryHandler(
    IAutorizacionInbound autorizacionInbound,
    ICurrentUserService currentUser,
    ILectorInformacionCentroTec lector,
    IAlmacenInformacionCentroInbound almacen,
    ILogger<DescargarInformacionCentroTecQueryHandler> logger)
    : IRequestHandler<DescargarInformacionCentroTecQuery, ArchivoInformacionCentroDescargado?>
{
    public async Task<ArchivoInformacionCentroDescargado?> Handle(DescargarInformacionCentroTecQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.ParticipanteTec, cancellationToken)
            || !await AutorizacionLecturaAutoridad.EsAdministradorAsync(currentUser))
            return null;

        if (await lector.ArchivoAsync(request.VersionId, cancellationToken) is not { } archivo)
            return null;

        Stream flujo;
        try
        {
            flujo = await almacen.AbrirAsync(archivo, cancellationToken);
        }
        catch (Exception error) when (AperturaDeArchivo.NoLlegoAAbrirse(error))
        {
            return null;
        }

        // La huella se comprueba sobre el mismo flujo que se sirve, sin copiarlo: el flujo del almacén lleva la reserva del
        // presupuesto de memoria y la devuelve al cerrarse. Si no se sirve, se cierra aquí.
        try
        {
            if (!flujo.CanSeek)
            {
                logger.LogWarning(
                    "El almacén devolvió un flujo sin posicionamiento para la versión {VersionId} de la Información del Centro; no se sirve.",
                    request.VersionId);
                await flujo.DisposeAsync();
                return null;
            }

            var huella = Convert.ToHexString(await SHA256.HashDataAsync(flujo, cancellationToken)).ToLowerInvariant();
            if (!string.Equals(huella, archivo.HuellaSha256, StringComparison.Ordinal))
            {
                // El contenido no es el que se publicó (y se acusa): no se sirve. Solo ids, sin datos personales.
                logger.LogWarning(
                    "La huella del PDF de la versión {VersionId} de la Información del Centro no coincide con la publicada; no se sirve.",
                    request.VersionId);
                await flujo.DisposeAsync();
                return null;
            }

            flujo.Position = 0;
            return new ArchivoInformacionCentroDescargado(flujo, archivo.NombreArchivo, ArchivosInformacionCentro.TipoMime);
        }
        catch
        {
            await flujo.DisposeAsync();
            throw;
        }
    }
}
