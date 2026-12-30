using System.Security.Cryptography;
using System.Text.Json;

namespace CaeManager.Application.Inbound.ContratosAcceso.Informes;

internal static class ConfirmacionImpacto
{
    // La previa vive en el circuito de Blazor. Tras reiniciar se pide otra. No salen identificadores
    // de Trabajadores ni un resumen que permita comprobar conjeturas sobre quién ha perdido el acceso.
    private static readonly byte[] Clave = RandomNumberGenerator.GetBytes(32);

    internal static string Sellar(ObtenerImpactoRequisitoInboundQuery consulta, Guid tenant, Guid usuario,
        DateOnly dia, IEnumerable<(Guid Centro, Guid Propietario, Guid Trabajador)> afectados)
    {
        var datos = JsonSerializer.SerializeToUtf8Bytes(new
        {
            consulta,
            tenant,
            usuario,
            dia,
            afectados = afectados.Order().Select(a => new { a.Centro, a.Propietario, a.Trabajador })
        });
        return Convert.ToHexString(HMACSHA256.HashData(Clave, datos));
    }
}
