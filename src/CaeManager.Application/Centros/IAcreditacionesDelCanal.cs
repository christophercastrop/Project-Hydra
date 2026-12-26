namespace CaeManager.Application.Centros;

/// <summary>
/// Lo que un cambio de Plataforma CAE en un acceso hace con lo anotado en él. El contrato es de Centros y lo implementa
/// Documentos, que es quien conoce las acreditaciones: Centros no depende de ellas.
/// </summary>
public interface IAcreditacionesDelCanal
{
    /// <summary>Por acceso, cuántas acreditaciones de Documentos operativos dejarían de decir algo al cambiar de plataforma.</summary>
    Task<IReadOnlyDictionary<Guid, int>> ContarQueVolverianAPendienteAsync(IReadOnlyCollection<Guid> canalIds, CancellationToken cancellationToken);

    /// <summary>
    /// Devuelve a Pendiente de subir las acreditaciones del acceso, salvo las de Documentos sustituidos. No guarda: va en el
    /// mismo guardado que el cambio del acceso.
    /// </summary>
    Task ReiniciarPorCambioDePlataformaAsync(Guid canalId, CancellationToken cancellationToken);
}
