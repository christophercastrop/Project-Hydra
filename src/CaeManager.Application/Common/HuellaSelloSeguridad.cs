using System.Security.Cryptography;
using System.Text;

namespace CaeManager.Application.Common;

/// <summary>SHA-256 en hexadecimal minúsculo de un sello de seguridad de cuenta.</summary>
public static class HuellaSelloSeguridad
{
    public static string De(string sello)
    {
        ArgumentException.ThrowIfNullOrEmpty(sello);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sello))).ToLowerInvariant();
    }
}
