using System.Security.Cryptography;
using Microsoft.Extensions.Caching.Memory;

namespace CaeManager.Web.Features.Inbound.Validacion;

/// <summary>
/// La huella del último archivo que cada pantalla de validación sirvió a su usuario. La descarga llega por HTTP
/// (<see cref="ArchivoValidacionInboundEndpoints"/>) y el veredicto por el circuito: este recuerdo los une con el identificador
/// que la pantalla pone en el enlace, para que <c>RegistrarEvidenciaInboundCommand</c> compare lo que se copia con lo que se abrió.
/// No da autoridad ni guarda el archivo. Vive en memoria: si falta (caducó, o la descarga la sirvió otra instancia durante un
/// relevo), el certificado no se valida hasta descargarlo otra vez.
/// </summary>
public sealed class AperturasValidacionInbound : IDisposable
{
    private static readonly MemoryCacheEntryOptions Opciones = new() { Size = 1, SlidingExpiration = TimeSpan.FromHours(4) };
    private readonly MemoryCache _huellas = new(new MemoryCacheOptions { SizeLimit = 50_000 });

    private sealed record Clave(Guid UsuarioId, Guid Apertura, Guid ContratoAccesoId, Guid DocumentoId);

    public void Anotar(Guid usuarioId, Guid apertura, Guid contratoAccesoId, Guid documentoId, byte[] contenido) =>
        _huellas.Set(new Clave(usuarioId, apertura, contratoAccesoId, documentoId),
            Convert.ToHexString(SHA256.HashData(contenido)).ToLowerInvariant(), Opciones);

    public string? Huella(Guid usuarioId, Guid apertura, Guid contratoAccesoId, Guid documentoId) =>
        _huellas.Get<string>(new Clave(usuarioId, apertura, contratoAccesoId, documentoId));

    public void Dispose() => _huellas.Dispose();
}
