using System.Security.Cryptography;
using System.Text.Json;
using CaeManager.Application.Common;
using CaeManager.Domain.Auditoria;

namespace CaeManager.Application.Documentos.PaqueteDocumental;

public sealed record AvisoFirma(Guid DocumentoId, string Huella, string Motivo, string? Archivo);

/// <summary>Solo las copias realmente incluidas. La referencia cambia si cambia el PDF, el documento o la duda.</summary>
public sealed class RevisionFirmas(IReadOnlyList<AvisoFirma> avisos)
{
    public IReadOnlyList<AvisoFirma> Avisos { get; } = avisos;

    public string Mensaje => "Hay firma, pero no se puede comprobar si está completa.\n" +
        string.Join("\n", Avisos.Select(a => a.Archivo is null ? a.Motivo : $"{a.Archivo} · {a.Motivo}"));

    public string Referencia => Convert.ToHexStringLower(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(Avisos.OrderBy(a => a.DocumentoId))));
}

/// <summary>Se registra la decisión incluso si el tipo no contiene datos personales. No se guardan nombres de archivo.</summary>
public sealed class RegistroConfirmacionFirma(IActorAuditoria identidad, IRegistroAccesoDatoSensibleRepository repositorio)
{
    // Identificadores estables del registro y de la confirmación HTTP, independientes del idioma de la pantalla.
    public const string ViaZipEmpresa = "ZIP de Empresa";
    public const string ViaZipVisita = "ZIP de Visita";
    public const string ViaExtension = "Extensión";
    public const string ViaPortal = "Portal";

    public Task RegistrarAsync(RevisionFirmas revision, string via, Guid destino, CancellationToken ct) =>
        RegistrarAsync(revision, via, destino, null, ct);

    public async Task RegistrarAsync(RevisionFirmas revision, string via, Guid destino, ActorAuditoria? actorDelReto, CancellationToken ct)
    {
        var actor = await identidad.ObtenerAsync();
        if (actor.ActorRealUsuarioId is not { } real || real == Guid.Empty ||
            actorDelReto is { } esperado && actor != esperado)
            throw new InvalidOperationException("No se pudo identificar a quien confirma la salida.");

        foreach (var aviso in revision.Avisos)
        {
            await repositorio.GuardarAsync(new RegistroAuditoria(
                "Documento", aviso.DocumentoId, RegistroAuditoria.AccionSalidaConfirmada,
                datosAntes: null, datosDespues: JsonSerializer.Serialize(new { via, destino, aviso.Motivo, aviso.Huella }),
                usuarioId: actor.UsuarioSimuladoId ?? real,
                tipoActor: (TipoActorAuditoria)actor.ResolverTipoActor(),
                actorRealUsuarioId: real,
                viaAcceso: (TipoViaAccesoAuditoria)actor.Via,
                viaAccesoId: actor.ViaAccesoId), ct);
        }
    }
}
