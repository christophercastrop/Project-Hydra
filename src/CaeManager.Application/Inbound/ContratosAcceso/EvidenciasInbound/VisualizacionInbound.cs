namespace CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;

/// <summary>Constancia del servidor. Nunca se enlaza desde el formulario ni se serializa con el comando.</summary>
public sealed class VisualizacionInbound
{
    private readonly Guid _autor;
    private readonly Guid _documento;
    private readonly string _huella;

    internal VisualizacionInbound(Guid autor, Guid documento, string huella) =>
        (_autor, _documento, _huella) = (autor, documento, huella);

    internal bool Corresponde(Guid autor, Guid documento, string huella) =>
        _autor == autor && _documento == documento && _huella == huella;

    /// <summary>Una instancia por petición del visor. Los dos avisos pueden llegar en cualquier orden.</summary>
    public sealed class Entrega(Guid autor, Guid documento, string huella)
    {
        private int _avisos;

        public VisualizacionInbound? CompletarRespuesta() => Anotar(1);
        public VisualizacionInbound? ConfirmarCarga() => Anotar(2);

        private VisualizacionInbound? Anotar(int aviso) =>
            Interlocked.Or(ref _avisos, aviso) == (3 ^ aviso) ? new(autor, documento, huella) : null;
    }
}
