using System.Security.Cryptography;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using Microsoft.Extensions.Caching.Memory;

namespace CaeManager.Web.Features.Inbound.Validacion;

/// <summary>Lo que el servidor sabe del archivo que ha pedido el visor de la pantalla de validación.</summary>
public enum EntregaAlVisor
{
    /// <summary>Acceso concedido y PDF comprobado por el servidor. El archivo sale hacia el navegador.</summary>
    Empezada,

    /// <summary>Se empieza a entregar un JPEG o PNG. El navegador debe poder decodificarlo.</summary>
    ImagenEmpezada,

    /// <summary>Respuesta completa y marco cargado. Falta la confirmación de la persona.</summary>
    Cargada,

    /// <summary>La respuesta se cortó antes de terminar.</summary>
    Cortada,

    /// <summary>Acceso concedido, pero de un tipo que no se incrusta: solo se puede descargar.</summary>
    NoSeIncrusta,
}

/// <summary>
/// La huella del último archivo que cada pantalla de validación entregó completo a su usuario, lo haya pedido el visor o el
/// enlace de descarga. Para validar o devolver un certificado se exige además la carga del visor y que la persona
/// confirme haber visto ese mismo archivo. La carga por sí sola no acredita que el lector lo haya dibujado.
/// El archivo llega por HTTP
/// (<see cref="ArchivoValidacionInboundEndpoints"/>) y el veredicto por el circuito: este recuerdo los une con el identificador
/// que la pantalla pone en el enlace. La conclusión del certificado queda ligada a la huella que había al elegirla, y
/// <c>RegistrarEvidenciaInboundCommand</c> compara esa huella con la de lo que se copia. En los demás documentos,
/// <c>RegistrarVeredictoInboundCommand</c> la compara con la del original que registra.
/// Una descarga a medias no cuenta. En el certificado, además, al empezar a entregar otro archivo se olvida el anterior; en los demás
/// se conserva, y el servidor rechaza la decisión si el original ya es otro.
/// No da autoridad ni guarda el archivo. Vive en memoria: si falta (caducó, la descarga se cortó o la sirvió otra instancia
/// durante un relevo), no se decide hasta recibirlo otra vez, y en el certificado hay que volver a elegir la conclusión. En los
/// demás documentos, <see cref="ServicioValidacionInboundConBackend"/> recuerda además la última entrega completa de su circuito.
/// También avisa al visor de qué ha pasado con su petición (<see cref="EntregaAlVisor"/>): el evento load de un iframe salta
/// igual con un 404 que con el documento, así que no dice si se ve.
/// </summary>
public sealed class AperturasValidacionInbound : IDisposable
{
    private static readonly MemoryCacheEntryOptions Opciones = new() { Size = 1, SlidingExpiration = TimeSpan.FromHours(4) };
    private readonly MemoryCache _huellas = new(new MemoryCacheOptions { SizeLimit = 50_000 });

    private event Action<Guid>? Cambio;
    private event Action<Guid, EntregaAlVisor, string?>? Entrega;

    private sealed record Clave(Guid UsuarioId, Guid Apertura, Guid ContratoAccesoId, Guid DocumentoId);

    // Las dos sin el contrato: el mismo Documento original puede estar pendiente en varios, y el archivo es el mismo.
    private sealed record ClaveEntregada(Guid UsuarioId, Guid Apertura, Guid DocumentoId);

    private sealed record ClaveVisor(Guid Visor);
    private sealed record Vista(Guid Usuario, Guid Apertura, Guid Documento, string Huella);
    private sealed record Peticion(Vista Clave, VisualizacionInbound.Entrega Entrega)
    {
        public VisualizacionInbound? Cargada { get; init; }
    }

    // El identificador del visor lo crea el circuito. La descarga nunca llama a este método.
    public Action PrepararVisor(Guid visor, Guid usuario, Guid apertura, Guid documento, string huella)
    {
        var clave = new ClaveVisor(visor);
        var peticion = new Peticion(new(usuario, apertura, documento, huella), new(usuario, documento, huella));
        _huellas.Set(clave, peticion, OpcionesVisor);
        return () => Anotar(clave, peticion, peticion.Entrega.CompletarRespuesta());
    }

    private static readonly MemoryCacheEntryOptions OpcionesVisor = new() { Size = 1, AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(1) };

    public void ConfirmarCargaDelMarco(Guid visor, string huella)
    {
        var clave = new ClaveVisor(visor);
        if (_huellas.Get<Peticion>(clave) is { } peticion && peticion.Clave.Huella == huella)
            Anotar(clave, peticion, peticion.Entrega.ConfirmarCarga());
    }

    private void Anotar(ClaveVisor clave, Peticion peticion, VisualizacionInbound? vista)
    {
        if (vista is null || !ReferenceEquals(_huellas.Get<Peticion>(clave), peticion)) return;
        // El minuto de la petición no limita el tiempo para leer el original.
        _huellas.Set(clave, peticion with { Cargada = vista }, Opciones);
        AvisarAlVisor(clave.Visor, EntregaAlVisor.Cargada, peticion.Clave.Huella);
    }

    /// <summary>Solo desde el botón del visor. La huella y la identidad proceden de su petición HTTP.</summary>
    public bool ConfirmarLectura(Guid visor, string huella)
    {
        var clave = new ClaveVisor(visor);
        if (_huellas.Get<Peticion>(clave) is not { Cargada: { } vista } peticion || peticion.Clave.Huella != huella)
            return false;
        _huellas.Remove(clave);
        _huellas.Set(peticion.Clave, vista, Opciones);
        Cambio?.Invoke(peticion.Clave.Apertura);
        return true;
    }

    public VisualizacionInbound? Visualizacion(Guid usuario, Guid apertura, Guid documento, string huella) =>
        _huellas.Get<VisualizacionInbound>(new Vista(usuario, apertura, documento, huella));

    private sealed record ClavePedida(Guid UsuarioId, Guid Apertura, Guid DocumentoId);

    private static readonly MemoryCacheEntryOptions OpcionesDelDocumento = new() { Size = 1, SlidingExpiration = TimeSpan.FromHours(24) };

    /// <summary>Antes de entregar: si es otro archivo, la conclusión de un certificado elegida con el anterior deja de valer. Devuelve la huella del que se entrega.</summary>
    public string Empezar(Guid usuarioId, Guid apertura, Guid contratoAccesoId, Guid documentoId, byte[] contenido)
    {
        var huella = Convert.ToHexString(SHA256.HashData(contenido)).ToLowerInvariant();
        var clave = new Clave(usuarioId, apertura, contratoAccesoId, documentoId);
        _huellas.Set(new ClavePedida(usuarioId, apertura, documentoId), huella, OpcionesDelDocumento);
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

    /// <summary>
    /// La del último archivo del Documento que esa pantalla recibió completo, por cualquiera de sus contratos y aunque después se
    /// empezara a entregar otro. A ella se liga el veredicto ordinario, que se compara con el original al registrarlo.
    /// </summary>
    public string? Entregada(Guid usuarioId, Guid apertura, Guid documentoId) =>
        _huellas.Get<string>(new ClaveEntregada(usuarioId, apertura, documentoId));

    /// <summary>
    /// La del último archivo del Documento que se empezó a entregar a esa pantalla, por cualquiera de sus contratos y haya terminado
    /// o no. No habilita nada: solo dice si el visor enseña otro.
    /// </summary>
    public string? HuellaPedida(Guid usuarioId, Guid apertura, Guid documentoId) =>
        _huellas.Get<string>(new ClavePedida(usuarioId, apertura, documentoId));

    public void Dispose() => _huellas.Dispose();
}
