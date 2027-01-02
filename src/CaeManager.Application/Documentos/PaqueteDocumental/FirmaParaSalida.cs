using System.Security.Cryptography;
using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Plantillas;
using CaeManager.Application.Trabajadores;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Plantillas;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Documentos.PaqueteDocumental;

/// <summary>Solo una copia con acto propio puede pedir confirmación. La confirmación nunca sustituye a la firma.</summary>
public sealed record FirmaDeCopia(string Huella, string? Motivo);

public sealed record ControlSalidaDocumento(IReadOnlySet<Guid> Ajenos, IReadOnlyDictionary<Guid, FirmaDeCopia?> Firmas)
{
    public bool FaltaFirma(Guid id) => Firmas.TryGetValue(id, out var firma) && firma is null;

    public RevisionFirmas? RevisionDe(Guid id) => Firmas.GetValueOrDefault(id) is { Motivo: { } motivo } firma
        ? new RevisionFirmas([new AvisoFirma(id, firma.Huella, motivo, null)]) : null;
}

/// <summary>La renovación hereda la exigencia de la versión original, nunca sus actos de firma.</summary>
public static class FirmaParaSalida
{
    internal static async Task<Dictionary<Guid, string?>> ExigenciasAsync(
        IPlantillasQueryContext plantillas, Guid tenantId, List<Guid>? origenes, CancellationToken ct)
    {
        var requisitos = from g in plantillas.DocumentosGenerados
                         join e in plantillas.PlantillasElemento on g.PlantillaDocumentoVersionId equals e.PlantillaDocumentoVersionId
                         where g.TenantId == tenantId && e.TenantId == tenantId && e.Tipo == TipoElementoPlantilla.Firma
                         select new { g.DocumentoId, e.Obligatorio, e.RolFirmante };
        if (origenes is not null)
            requisitos = requisitos.Where(r => origenes.Contains(r.DocumentoId));

        // Una casilla opcional por sí sola no exige firma. Si coexiste con una obligatoria,
        // el acto en campo no identifica en cuál de las dos se firmó.
        return (await requisitos.ToListAsync(ct)).GroupBy(r => r.DocumentoId).Where(g => g.Any(e => e.Obligatorio))
            .ToDictionary(g => g.Key, g =>
            {
                if (g.Count(e => e.Obligatorio) > 1)
                    return "Se exigen varias firmas y no consta si están todas.";
                if (g.Any(e => !e.Obligatorio))
                    return "Hay varias casillas de firma y no consta si se firmó la obligatoria.";
                return g.First().RolFirmante switch
                {
                    RolFirmantePlantilla.Trabajador or RolFirmantePlantilla.Gestor => null,
                    RolFirmantePlantilla.ResponsableEmpresa or RolFirmantePlantilla.RepresentanteLegal =>
                        "Se exige una firma externa y no consta si corresponde a la firma registrada.",
                    _ => "No se puede determinar el rol de quien debía firmar."
                };
            });
    }

    internal static async Task<Dictionary<Guid, FirmaDeCopia?>> ComprobarAsync(
        IDocumentosQueryContext documentos, Guid tenantId, Dictionary<Guid, string?> exigidas,
        Dictionary<Guid, Guid> historial, IReadOnlySet<Guid>? ids, CancellationToken ct)
    {
        if (exigidas.Count == 0) return [];
        var motivos = new Dictionary<Guid, string?>();
        foreach (var (origen, motivo) in exigidas)
        {
            var vistos = new HashSet<Guid>();
            for (var id = origen; vistos.Add(id);)
            {
                if (ids is null || ids.Contains(id))
                    motivos[id] = motivos.GetValueOrDefault(id) ?? motivo;
                if (!historial.TryGetValue(id, out var siguiente)) break;
                id = siguiente;
            }
        }

        var comprobar = motivos.Keys.ToList();
        var firmas = await documentos.FirmasEnCampoDocumento
            .Where(f => f.TenantId == tenantId && comprobar.Contains(f.DocumentoId))
            .OrderByDescending(f => f.FirmadoEnUtc).ThenByDescending(f => f.Id)
            .Select(f => new { f.DocumentoId, f.HashSha256Pdf }).ToListAsync(ct);
        var ultimas = firmas.GroupBy(f => f.DocumentoId).ToDictionary(g => g.Key, g => g.First().HashSha256Pdf);
        var resultado = motivos.Keys.ToDictionary(id => id, id =>
            ultimas.TryGetValue(id, out var huella) ? new FirmaDeCopia(huella, motivos[id]) : null);

        // Una verificación oficial y sus firmas se reemplazan juntas. Solo la huella del original permite
        // comprobar que esa firma personal corresponde a los bytes que salen. Nunca acredita el rol.
        var sinTrazo = comprobar.Where(id => !ultimas.ContainsKey(id)).ToHashSet();
        if (sinTrazo.Count == 0) return resultado;
        var firmados = documentos.FirmasDigitalesDocumento
            .Where(f => f.TenantId == tenantId && sinTrazo.Contains(f.DocumentoId)
                && !f.EsSelloDeOrgano && f.Estado == EstadoFirmaPdf.Valida && f.CubreDocumentoCompleto)
            .Select(f => f.DocumentoId).Distinct();
        var verificaciones = await (
            from v in documentos.VerificacionesDocumentoOficial
            join id in firmados on v.DocumentoId equals id
            where v.TenantId == tenantId && v.HuellaOriginalSha256 != null
                && v.NivelConfianza != NivelConfianzaDocumental.Manipulado
            select new { v.DocumentoId, v.HuellaOriginalSha256 }).ToListAsync(ct);
        foreach (var verificacion in verificaciones)
        {
            var id = verificacion.DocumentoId;
            var motivo = motivos[id] is { } duda ? duda + " " : "";
            resultado[id] = new FirmaDeCopia(verificacion.HuellaOriginalSha256!,
                motivo + "Hay una firma digital, pero no consta qué firma de la plantilla cubre.");
        }
        return resultado;
    }

    /// <summary>Verifica el propio flujo que se va a entregar. El almacén devuelve un flujo reposicionable.</summary>
    public static async Task<bool> CoincideAsync(Stream contenido, string? huella, CancellationToken ct)
    {
        if (huella is null) return true;
        if (!contenido.CanSeek) return false;
        contenido.Position = 0;
        var hash = await SHA256.HashDataAsync(contenido, ct);
        contenido.Position = 0;
        return Convert.ToHexStringLower(hash).Equals(huella, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>Para el archivo ya autorizado del Usuario de Cliente. Se revalida la copia en el Tenant propietario.</summary>
public sealed class ConsultaFirmaPortal(
    IPlantillasQueryContext plantillas, ICentrosQueryContext centros, ITrabajadoresQueryContext trabajadores,
    IDocumentosQueryContext documentos, ITenantActual tenant)
{
    public async Task<ControlSalidaDocumento> ConsultarAsync(Guid documentoId, CancellationToken ct)
    {
        var control = await DocumentosHechosParaOtroCliente.FiltrarAsync(plantillas, centros, trabajadores, documentos,
            tenant.TenantId ?? throw new InvalidOperationException("Falta el Tenant propietario."), [documentoId], null, ct);
        // La lectura del portal ya se autorizó para los Clientes empresariales del usuario.
        // Aquí solo se revalida la firma. La clasificación de un ZIP sin destino no se aplica al portal.
        return new ControlSalidaDocumento(new HashSet<Guid>(), control.Firmas);
    }
}
