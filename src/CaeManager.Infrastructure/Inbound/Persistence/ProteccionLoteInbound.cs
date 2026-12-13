using System.Security.Cryptography;
using System.Text.Json;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using Microsoft.AspNetCore.DataProtection;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public sealed class ProteccionLoteInbound(IDataProtectionProvider proveedor) : IProteccionLoteInbound
{
    private readonly IDataProtector _apertura = proveedor.CreateProtector("Inbound.Lote.Apertura.v1");
    private readonly IDataProtector _conjunto = proveedor.CreateProtector("Inbound.Lote.Deshacer.v1");

    public string Proteger(AperturaLoteInbound apertura) => _apertura.Protect(JsonSerializer.Serialize(apertura));
    public string Proteger(ConjuntoVeredictosInbound conjunto) => _conjunto.Protect(JsonSerializer.Serialize(conjunto));
    public AperturaLoteInbound? LeerApertura(string comprobante) => Leer<AperturaLoteInbound>(_apertura, comprobante);
    public ConjuntoVeredictosInbound? LeerConjunto(string comprobante) => Leer<ConjuntoVeredictosInbound>(_conjunto, comprobante);

    private static T? Leer<T>(IDataProtector protector, string comprobante) where T : class
    {
        if (string.IsNullOrEmpty(comprobante) || comprobante.Length > 4096)
            return null;
        try
        {
            return JsonSerializer.Deserialize<T>(protector.Unprotect(comprobante));
        }
        catch (Exception error) when (error is CryptographicException or JsonException or FormatException)
        {
            return null;
        }
    }
}
