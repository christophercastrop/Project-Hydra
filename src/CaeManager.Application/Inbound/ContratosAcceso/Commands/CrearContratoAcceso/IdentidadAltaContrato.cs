using System.Security.Cryptography;
using System.Text.Json;
using CaeManager.Domain.Common;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.Commands.CrearContratoAcceso;

/// <summary>La posición sigue el orden de bloqueo. La huella cubre toda la solicitud, incluidos los demás Centros.</summary>
internal readonly record struct IdentidadAltaContrato(int Posicion, string Huella)
{
    public static IdentidadAltaContrato Individual(CrearContratoAccesoCommand alta) =>
        new(0, Calcular(new { Version = 1, Individual = alta }));

    public static string HuellaDelGrupo(CrearContratosAccesoCommand grupo) =>
        Calcular(new
        {
            Version = 1,
            grupo.Primero,
            grupo.CentrosAdicionales,
            PorCentro = grupo.PorCentro.OrderBy(p => p.Key).ToArray()
        });

    private static string Calcular<T>(T datos) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(datos)));

    public static Error Conflicto => Error.Crear("ContratoAcceso.OperacionEnConflicto",
        "La clave de esta alta ya se utilizó. Revisa los contratos antes de iniciar otra alta.");

    public static bool EsColision(DbUpdateException ex) =>
        ex.InnerException is System.Data.Common.DbException { SqlState: "23505" } causa
        && causa.Data["ConstraintName"] is "UX_ContratosAcceso_OperacionAlta";
}
