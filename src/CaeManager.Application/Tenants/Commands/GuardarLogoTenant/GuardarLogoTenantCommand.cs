using System.Security.Cryptography;
using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.Tenants.Logo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Tenants;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CaeManager.Application.Tenants.Commands.GuardarLogoTenant;

/// <summary>
/// Sube o sustituye el logo del Tenant actual (contrato del selector de Tenant, lote 1). El Tenant
/// objetivo es siempre el actual, nunca un parámetro: para el Administrador es su Tenant de origen
/// (si tiene otro seleccionado, el autorizador lo deniega) y para Soporte TALVEG el objetivo de su
/// Sesión Privilegiada. Marcado <see cref="IComandoDeAprovisionamiento"/> para que Soporte TALVEG con
/// la capacidad Aprovisionamiento escriba con <c>cae_app_aprovisionamiento</c> (decisión 4), que solo
/// puede actualizar las tres columnas del logo de <c>Tenants</c>.
/// </summary>
[AreaDelEncargo("Tenants")]
public record GuardarLogoTenantCommand(byte[] ImagenOriginal) : ICommand, IComandoDeAprovisionamiento;

public class GuardarLogoTenantCommandValidator : AbstractValidator<GuardarLogoTenantCommand>
{
    public const int TamanoMaximoBytes = 5 * 1024 * 1024;

    public GuardarLogoTenantCommandValidator()
    {
        RuleFor(c => c.ImagenOriginal).NotEmpty();
        RuleFor(c => c.ImagenOriginal.Length).LessThanOrEqualTo(TamanoMaximoBytes)
            .WithMessage("Máximo 5 MB.");
    }
}

public class GuardarLogoTenantCommandHandler(
    ITenantActual tenantActual,
    IAutorizacionLogoTenant autorizacion,
    IConversorLogoTenantService conversor,
    ITenantRepository tenantRepository,
    IFileStorageService almacenamiento,
    IUnitOfWork unitOfWork,
    IDescarteCambiosPendientes descarteCambios,
    ILogger<GuardarLogoTenantCommandHandler> logger)
    : IRequestHandler<GuardarLogoTenantCommand, Result>
{
    public async Task<Result> Handle(GuardarLogoTenantCommand request, CancellationToken cancellationToken)
    {
        // Autorización antes de gastar CPU en decodificar nada.
        if (tenantActual.TenantId is not { } tenantId
            || !await autorizacion.PuedeEscribirAsync(tenantId, cancellationToken))
            return Result.Fallo(ErroresLogoTenant.NoAutorizado);

        byte[] png;
        try
        {
            png = conversor.ConvertirAPng(request.ImagenOriginal);
        }
        catch (LogoTenantNoAdmitidoException ex)
        {
            return Result.Fallo(Error.Crear("LogoTenant.ImagenNoAdmitida", ex.Message));
        }

        var tenant = await tenantRepository.ObtenerPorIdAsync(tenantId, cancellationToken);
        if (tenant is null)
            return Result.Fallo(ErroresLogoTenant.NoAutorizado);

        var claveAnterior = tenant.LogoArchivoClave;

        // Orden normativo (revisión Codex C9): blob nuevo → SaveChanges con LogoVersion como token de
        // concurrencia → borrado del anterior en mejor esfuerzo. Un fallo entre el blob y el guardado
        // deja, como mucho, un blob huérfano del propio Tenant que ninguna columna referencia y que por
        // tanto nunca se sirve.
        string claveNueva;
        using (var flujo = new MemoryStream(png))
            claveNueva = await almacenamiento.GuardarAsync(flujo, "logo.png", cancellationToken);

        // La versión incluye la clave del blob nuevo (única por subida): así cambia en CADA sustitución
        // aunque el contenido sea idéntico y el token de concurrencia detecta a la subida perdedora
        // (revisión Codex ronda 1).
        var version = VersionDe(png, claveNueva);
        var versionAnterior = tenant.LogoVersion;
        var actualizadoAnterior = tenant.LogoActualizadoEnUtc;

        try
        {
            tenant.EstablecerLogo(claveNueva, version, DateTime.UtcNow);
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            // Conflicto de concurrencia (otra subida ganó) o cualquier otro fallo. ConcurrenciaBehavior traduce el
            // conflicto a resultado.
            // La entidad sigue rastreada: sin restaurar, otro guardado del mismo contexto persistiría una
            // referencia al blob que se acaba de borrar (revisión Codex ronda 1).
            tenant.RestaurarLogo(claveAnterior, versionAnterior, actualizadoAnterior);
            // Además de restaurar la instancia: tras un conflicto de concurrencia el token original quedó
            // obsoleto y el contexto (vive lo que el circuito) seguiría fallando en todo guardado posterior,
            // con los registros de auditoría añadidos aún pendientes (revisión Codex ronda 2).
            descarteCambios.DescartarCambiosPendientes();
            // Solo se borra el blob recién escrito si la base rechazó el guardado. Cualquier otro fallo puede llegar con el
            // COMMIT ya confirmado, y entonces ese blob es el logo del Tenant.
            if (ex is DbUpdateException)
                await BorrarSiNoEsElLogoAsync(claveNueva, tenantId);
            throw;
        }

        if (claveAnterior is not null && claveAnterior != claveNueva)
            await BorrarEnMejorEsfuerzoAsync(claveAnterior, tenantId);

        return Result.Exito();
    }

    /// <summary>
    /// Hash corto del PNG servido y de la clave de su blob: rompe la caché de la URL y es el token de
    /// concurrencia. Cambia en cada sustitución. No es autoridad de nada (C10), así que 64 bits de
    /// SHA-256 bastan.
    /// </summary>
    internal static string VersionDe(byte[] png, string claveBlob) =>
        Convert.ToHexStringLower(SHA256.HashData([.. png, .. System.Text.Encoding.UTF8.GetBytes(claveBlob)]))[..Tenant.LongitudLogoVersion];

    /// <summary>
    /// Un COMMIT confirmado cuya respuesta se pierde se reintenta y choca con su propia versión: antes de borrar se pregunta
    /// a la base si el logo guardado es este. Si lo es, o no se puede comprobar, se conserva.
    /// </summary>
    private async Task BorrarSiNoEsElLogoAsync(string clave, Guid tenantId)
    {
        try
        {
            if (await tenantRepository.PodriaUsarLogoAsync(tenantId, clave, CancellationToken.None))
            {
                logger.LogWarning(
                    "El guardado del logo del Tenant {TenantId} falló, pero puede estar guardado: su archivo se conserva.", tenantId);
                return;
            }
        }
        catch (Exception ex)
        {
            logger.LogError("No se pudo comprobar el logo guardado del Tenant {TenantId} ({TipoExcepcion}): su archivo se conserva.",
                tenantId, ex.GetType().Name);
            return;
        }

        await BorrarEnMejorEsfuerzoAsync(clave, tenantId);
    }

    private async Task BorrarEnMejorEsfuerzoAsync(string clave, Guid tenantId)
    {
        try
        {
            await almacenamiento.EliminarAsync(clave, CancellationToken.None);
        }
        catch (Exception ex)
        {
            // Sin la clave del fichero ni el mensaje de la excepción (suele repetirla): Id y tipo.
            logger.LogError("No se pudo borrar el blob del logo del Tenant {TenantId} ({TipoExcepcion}).", tenantId, ex.GetType().Name);
        }
    }
}
