using System.Security.Cryptography;
using System.Text;

namespace CaeManager.Application.Common.Archivos;

public static class HuellaArchivoAlmacenado
{
    /// <summary>
    /// Huella para localizar un archivo en registros: primeros 12 hexadecimales en minúsculas
    /// del SHA-256 de UTF-8("CaeManager.Archivos.Huella.v1:" + nombre en disco).
    /// El ID del Tenant propietario delimita la búsqueda si figura en la clave.
    /// </summary>
    public static string Calcular(string identificador, out Guid? tenantPropietarioId)
    {
        var partes = identificador.Split('/', 2);
        tenantPropietarioId = partes.Length == 2 && Guid.TryParseExact(partes[0], "N", out var tenantId) ? tenantId : null;
        var nombreEnDisco = Path.GetFileName(partes[^1]);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes("CaeManager.Archivos.Huella.v1:" + nombreEnDisco));
        return Convert.ToHexStringLower(hash.AsSpan(0, 6));
    }
}
