using CaeManager.Domain.Documentos;

namespace CaeManager.Application.Tests.Documentos;

public class AcreditacionDocumentoPlataformaRepositorioFalso : IAcreditacionDocumentoPlataformaRepository
{
    public List<AcreditacionDocumentoPlataforma> Acreditaciones { get; } = [];

    public Task<AcreditacionDocumentoPlataforma?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        Task.FromResult(Acreditaciones.FirstOrDefault(a => a.Id == id));

    /// <summary>Cuántas veces se pidió la lectura que relee de la base (en producción, <c>ReloadAsync</c>).</summary>
    public int LecturasActualizadas { get; private set; }

    public Task<AcreditacionDocumentoPlataforma?> ObtenerPorIdActualizadoAsync(Guid id, CancellationToken cancellationToken = default)
    {
        LecturasActualizadas++;
        return ObtenerPorIdAsync(id, cancellationToken);
    }

    public Task<IReadOnlyList<AcreditacionDocumentoPlataforma>> ObtenerPorDocumentoIdAsync(
        Guid documentoId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<AcreditacionDocumentoPlataforma>>(
            Acreditaciones.Where(a => a.DocumentoId == documentoId).ToList());

    /// <summary>
    /// Lo que otra operación confirmó en la base. Solo lo ve la lectura «…Actualizadas», igual que EF, que no repone una
    /// instancia ya rastreada salvo que se relea.
    /// </summary>
    public Action<AcreditacionDocumentoPlataforma>? CambioEnLaBase { get; set; }

    public Task<IReadOnlyList<AcreditacionDocumentoPlataforma>> ObtenerPorDocumentoIdActualizadasAsync(
        Guid documentoId, CancellationToken cancellationToken = default)
    {
        foreach (var acreditacion in Acreditaciones.Where(a => a.DocumentoId == documentoId))
            CambioEnLaBase?.Invoke(acreditacion);
        return ObtenerPorDocumentoIdAsync(documentoId, cancellationToken);
    }

    public Task<IReadOnlyList<AcreditacionDocumentoPlataforma>> ObtenerVigentesPorCanalActualizadasAsync(
        Guid canalGestionDocumentalId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<AcreditacionDocumentoPlataforma>>(
            Acreditaciones.Where(a => a.CanalGestionDocumentalId == canalGestionDocumentalId).ToList());

    /// <summary>Las que el próximo guardado compara sin cambiarlas.</summary>
    public List<AcreditacionDocumentoPlataforma> SoloComparadas { get; } = [];

    public void ExigirMismaVersionAlGuardar(AcreditacionDocumentoPlataforma acreditacion) => SoloComparadas.Add(acreditacion);

    /// <summary>Lo agregado con <see cref="Agregar"/> y no marcado como guardado con <see cref="MarcarGuardadas"/>.</summary>
    public List<AcreditacionDocumentoPlataforma> SinGuardar { get; } = [];

    public IReadOnlyList<AcreditacionDocumentoPlataforma> AgregadasSinGuardar(Guid documentoId) =>
        SinGuardar.Where(a => a.DocumentoId == documentoId).ToList();

    public void Agregar(AcreditacionDocumentoPlataforma acreditacion)
    {
        Acreditaciones.Add(acreditacion);
        SinGuardar.Add(acreditacion);
    }

    /// <summary>Como un guardado: lo agregado hasta aquí ya no es del acto siguiente.</summary>
    public void MarcarGuardadas() => SinGuardar.Clear();
}
