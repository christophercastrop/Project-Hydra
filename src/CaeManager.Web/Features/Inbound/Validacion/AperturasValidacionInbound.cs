using System.Security.Cryptography;
using Microsoft.Extensions.Caching.Memory;

namespace CaeManager.Web.Features.Inbound.Validacion;

/// <summary>
/// La huella del último archivo que cada pantalla de validación entregó completo a su usuario. La descarga llega por HTTP
/// (<see cref="ArchivoValidacionInboundEndpoints"/>) y el veredicto por el circuito: este recuerdo los une con el identificador
/// que la pantalla pone en el enlace. La conclusión del certificado queda ligada a la huella que había al elegirla, y
/// <c>RegistrarEvidenciaInboundCommand</c> compara esa huella con la de lo que se copia. En los demás documentos,
/// <c>RegistrarVeredictoInboundCommand</c> la compara con la del original que registra.
/// Una descarga a medias no cuenta: al empezar a entregar otro archivo se olvida el anterior, y el nuevo solo se anota al terminar.
/// No da autoridad ni guarda el archivo. Vive en memoria: si falta (caducó, la descarga se cortó o la sirvió otra instancia
/// durante un relevo), el certificado no se valida hasta descargarlo otra vez y volver a elegir la conclusión. En los demás
/// documentos, <see cref="ServicioValidacionInboundConBackend"/> recuerda además la última entrega completa de su circuito, y aquí
/// consta que el usuario pidió el archivo aunque la pantalla sea otra.
/// </summary>
public sealed class AperturasValidacionInbound : IDisposable
{
    private static readonly MemoryCacheEntryOptions Opciones = new() { Size = 1, SlidingExpiration = TimeSpan.FromHours(4) };
    private readonly MemoryCache _huellas = new(new MemoryCacheOptions { SizeLimit = 50_000 });

    private event Action<Guid>? Cambio;

    private sealed record Clave(Guid UsuarioId, Guid Apertura, Guid ContratoAccesoId, Guid DocumentoId);

    // Las dos sin el contrato: el mismo Documento original puede estar pendiente en varios, y el archivo es el mismo.
    private sealed record ClaveEntregada(Guid UsuarioId, Guid Apertura, Guid DocumentoId);

    // Sin la apertura: vale también para la pantalla que venga después (otra pestaña, una recarga o un circuito nuevo).
    private sealed record ClavePedida(Guid UsuarioId, Guid DocumentoId);

    private static readonly MemoryCacheEntryOptions OpcionesDelDocumento = new() { Size = 1, SlidingExpiration = TimeSpan.FromHours(24) };

    /// <summary>Antes de entregar: si es otro archivo, el que se descargó antes deja de valer. Devuelve la huella del que se entrega.</summary>
    public string Empezar(Guid usuarioId, Guid apertura, Guid contratoAccesoId, Guid documentoId, byte[] contenido)
    {
        var huella = Convert.ToHexString(SHA256.HashData(contenido)).ToLowerInvariant();
        var clave = new Clave(usuarioId, apertura, contratoAccesoId, documentoId);
        AnotarPedida(usuarioId, documentoId);
        if (Huella(usuarioId, apertura, contratoAccesoId, documentoId) != huella)
        {
            _huellas.Remove(clave);
            Cambio?.Invoke(apertura);
        }

        return huella;
    }

    /// <summary>Después de entregarlo completo.</summary>
    public void Terminar(Guid usuarioId, Guid apertura, Guid contratoAccesoId, Guid documentoId, string huella)
    {
        _huellas.Set(new Clave(usuarioId, apertura, contratoAccesoId, documentoId), huella, Opciones);
        _huellas.Set(new ClaveEntregada(usuarioId, apertura, documentoId), huella, OpcionesDelDocumento);
        Cambio?.Invoke(apertura);
    }

    /// <summary>
    /// Avisa a la pantalla de esa apertura cuando puede haber cambiado lo que tiene descargado. Corre en el hilo de la descarga:
    /// el aviso no puede esperar ni lanzar.
    /// </summary>
    public IDisposable AlCambiar(Guid apertura, Action aviso)
    {
        void Avisar(Guid cambiada)
        {
            if (cambiada == apertura) aviso();
        }

        Cambio += Avisar;
        return new Baja(() => Cambio -= Avisar);
    }

    private sealed class Baja(Action quitar) : IDisposable
    {
        public void Dispose() => quitar();
    }

    public string? Huella(Guid usuarioId, Guid apertura, Guid contratoAccesoId, Guid documentoId) =>
        _huellas.Get<string>(new Clave(usuarioId, apertura, contratoAccesoId, documentoId));

    /// <summary>
    /// La del último archivo del Documento que esa pantalla recibió completo, por cualquiera de sus contratos y aunque después se
    /// empezara a entregar otro. A ella se liga el veredicto ordinario, que se compara con el original al registrarlo.
    /// </summary>
    public string? Entregada(Guid usuarioId, Guid apertura, Guid documentoId) =>
        _huellas.Get<string>(new ClaveEntregada(usuarioId, apertura, documentoId));

    /// <summary>
    /// El usuario ha pedido el archivo del Documento, desde esta pantalla o desde otra, llegara entero o no. No habilita nada: impide decidir como
    /// si no se hubiera pedido. Tampoco sobrevive al proceso.
    /// </summary>
    public bool Pedida(Guid usuarioId, Guid documentoId) => _huellas.TryGetValue(new ClavePedida(usuarioId, documentoId), out _);

    public void AnotarPedida(Guid usuarioId, Guid documentoId) =>
        _huellas.Set(new ClavePedida(usuarioId, documentoId), true, OpcionesDelDocumento);

    public void Dispose() => _huellas.Dispose();
}
