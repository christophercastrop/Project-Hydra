using System.Security.Cryptography;
using Microsoft.Extensions.Caching.Memory;

namespace CaeManager.Web.Features.Inbound.Validacion;

/// <summary>Lo que el servidor sabe del archivo que ha pedido el visor de la pantalla de validación.</summary>
public enum EntregaAlVisor
{
    /// <summary>Acceso concedido y tipo que se puede incrustar: el archivo sale hacia el navegador.</summary>
    Empezada,

    /// <summary>La respuesta se cortó antes de terminar.</summary>
    Cortada,

    /// <summary>Acceso concedido, pero de un tipo que no se incrusta: solo se puede descargar.</summary>
    NoSeIncrusta,
}

/// <summary>
/// La huella del último archivo que cada pantalla de validación entregó completo a su usuario, lo haya pedido el visor o el
/// enlace de descarga. El archivo llega por HTTP
/// (<see cref="ArchivoValidacionInboundEndpoints"/>) y el veredicto por el circuito: este recuerdo los une con el identificador
/// que la pantalla pone en el enlace. La conclusión del certificado queda ligada a la huella que había al elegirla, y
/// <c>RegistrarEvidenciaInboundCommand</c> compara esa huella con la de lo que se copia.
/// Una descarga a medias no cuenta: al empezar a entregar otro archivo se olvida el anterior, y el nuevo solo se anota al terminar.
/// No da autoridad ni guarda el archivo. Vive en memoria: si falta (caducó, la descarga se cortó o la sirvió otra instancia
/// durante un relevo), el certificado no se valida hasta descargarlo otra vez y volver a elegir la conclusión.
/// También avisa al visor de qué ha pasado con su petición (<see cref="EntregaAlVisor"/>): el evento load de un iframe salta
/// igual con un 404 que con el documento, así que no dice si se ve. Ese aviso no se guarda.
/// </summary>
public sealed class AperturasValidacionInbound : IDisposable
{
    private static readonly MemoryCacheEntryOptions Opciones = new() { Size = 1, SlidingExpiration = TimeSpan.FromHours(4) };
    private readonly MemoryCache _huellas = new(new MemoryCacheOptions { SizeLimit = 50_000 });

    private event Action<Guid>? Cambio;
    private event Action<Guid, EntregaAlVisor, string?>? Entrega;

    private sealed record Clave(Guid UsuarioId, Guid Apertura, Guid ContratoAccesoId, Guid DocumentoId);

    private sealed record ClavePedida(Clave Descarga);

    /// <summary>Antes de entregar: si es otro archivo, el que se descargó antes deja de valer. Devuelve la huella del que se entrega.</summary>
    public string Empezar(Guid usuarioId, Guid apertura, Guid contratoAccesoId, Guid documentoId, byte[] contenido)
    {
        var huella = Convert.ToHexString(SHA256.HashData(contenido)).ToLowerInvariant();
        var clave = new Clave(usuarioId, apertura, contratoAccesoId, documentoId);
        _huellas.Set(new ClavePedida(clave), huella, Opciones);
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

    /// <summary>
    /// El endpoint cuenta qué ha pasado con lo que pidió ese visor. En una negativa no avisa: quien la recibe no debe distinguirla.
    /// </summary>
    /// <param name="huella">La del archivo que se le entrega, si la petición lleva apertura.</param>
    public void AvisarAlVisor(Guid visor, EntregaAlVisor entrega, string? huella = null) => Entrega?.Invoke(visor, entrega, huella);

    /// <summary>Lo que pasa con la petición de ese visor. Corre en el hilo de la petición: el aviso no puede esperar ni lanzar.</summary>
    public IDisposable AlEntregarAlVisor(Guid visor, Action<EntregaAlVisor, string?> aviso)
    {
        void Avisar(Guid avisado, EntregaAlVisor entrega, string? huella)
        {
            if (avisado == visor) aviso(entrega, huella);
        }

        Entrega += Avisar;
        return new Baja(() => Entrega -= Avisar);
    }

    private sealed class Baja(Action quitar) : IDisposable
    {
        public void Dispose() => quitar();
    }

    public string? Huella(Guid usuarioId, Guid apertura, Guid contratoAccesoId, Guid documentoId) =>
        _huellas.Get<string>(new Clave(usuarioId, apertura, contratoAccesoId, documentoId));

    /// <summary>La del último archivo que se empezó a entregar a esa pantalla, haya terminado o no. No habilita nada: solo dice si el visor enseña otro.</summary>
    public string? HuellaPedida(Guid usuarioId, Guid apertura, Guid contratoAccesoId, Guid documentoId) =>
        _huellas.Get<string>(new ClavePedida(new Clave(usuarioId, apertura, contratoAccesoId, documentoId)));

    public void Dispose() => _huellas.Dispose();
}
