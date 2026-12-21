namespace CaeManager.Web.Features.Inbound.Validacion;

/// <summary>
/// Las filas que la lista «Documentos por validar» tiene cargadas ahora mismo, para su Vista rápida. La publica la lista y el panel
/// solo pinta lo que haya aquí: no lee del backend, así que abrirlo no vuelve a listar la cola, no deja traza en la Empresa
/// contratista ni materializa veredictos. Vive en el circuito del usuario y se vacía cuando la lista suelta lo que tenía.
/// </summary>
public sealed class FilasPorValidarEnPantalla
{
    private IReadOnlyList<DocumentoPorValidar> _filas = [];

    /// <summary>La cola vigente de la lista, con sus filtros y su orden: la que se recorre con Anterior y Siguiente.</summary>
    public IReadOnlyList<Guid> Cola { get; private set; } = [];

    /// <summary>La lista montada ya dijo lo que tiene, aunque sea nada. Antes de eso, que una fila falte no significa nada.</summary>
    public bool Publicada { get; private set; }

    public event Action? Cambiaron;

    public DocumentoPorValidar? Fila(Guid id) => _filas.FirstOrDefault(d => d.Id == id);

    public void Publicar(IReadOnlyList<DocumentoPorValidar> filas, IReadOnlyList<Guid> cola) => Fijar(filas, cola, publicada: true);

    public void Vaciar() => Publicar([], []);

    /// <summary>La lista se desecha: la siguiente que se monte aún no ha publicado.</summary>
    public void Retirar() => Fijar([], [], publicada: false);

    private void Fijar(IReadOnlyList<DocumentoPorValidar> filas, IReadOnlyList<Guid> cola, bool publicada)
    {
        _filas = [.. filas];
        Cola = [.. cola];
        Publicada = publicada;
        Cambiaron?.Invoke();
    }
}
