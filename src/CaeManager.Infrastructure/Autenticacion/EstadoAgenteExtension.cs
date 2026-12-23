using System.Security.Cryptography;
using System.Text.Json;
using CaeManager.Application.Documentos.AgenteExtension;
using Microsoft.AspNetCore.DataProtection;

namespace CaeManager.Infrastructure.Autenticacion;

/// <summary>
/// El <c>estado</c> opaco de una tarea del agente de la extensión: cifrado con Data Protection, con caducidad propia y ligado
/// al usuario, al Tenant, a la Asignación de Operación y a la tarea. Identifica la tarea; no autoriza nada por sí mismo.
/// </summary>
public static class EstadoAgenteExtension
{
    private const string PropositoProtector = "CaeManager.Extension.Agente.Estado.v1";

    public static readonly TimeSpan Vigencia = TimeSpan.FromMinutes(30);

    public static string Proteger(IDataProtectionProvider dataProtectionProvider, EstadoTareaAgente estado) =>
        CrearProtector(dataProtectionProvider).Protect(JsonSerializer.Serialize(estado), Vigencia);

    /// <summary>Null si es ilegible, ha caducado o no es de esta tarea, este usuario, este Tenant y esta Asignación de Operación.</summary>
    public static EstadoTareaAgente? Leer(
        IDataProtectionProvider dataProtectionProvider, string? estado,
        Guid tareaId, Guid usuarioId, Guid tenantId, Guid? asignacionOperacionId)
    {
        if (string.IsNullOrWhiteSpace(estado))
            return null;

        try
        {
            var leido = JsonSerializer.Deserialize<EstadoTareaAgente>(CrearProtector(dataProtectionProvider).Unprotect(estado));
            return leido is not null
                && leido.TareaId == tareaId
                && leido.UsuarioId == usuarioId
                && leido.TenantId == tenantId
                && leido.AsignacionOperacionId == asignacionOperacionId
                ? leido
                : null;
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException)
        {
            return null; // también la caducidad, como en TicketEntregaExtension.Leer.
        }
    }

    private static ITimeLimitedDataProtector CrearProtector(IDataProtectionProvider dataProtectionProvider) =>
        dataProtectionProvider.CreateProtector(PropositoProtector).ToTimeLimitedDataProtector();
}