using System.Collections.Concurrent;

namespace CaeManager.Application.Inbound.AutorizacionesLectura.Queries.ObtenerRequerimientosTec;

/// <summary>
/// Una instancia por circuito. El identificador del requerimiento permanece estable entre versiones.
/// Las relecturas internas y los refrescos no sustituyen el original observado durante una corrección.
/// </summary>
public sealed class ReferenciasCorreccionTec
{
    internal sealed record Vista(Guid? Usuario, OriginalParaCorreccionTec? Original, bool Recargar = false);
    private readonly ConcurrentDictionary<Guid, Vista> _vistas = new();

    internal void Recordar(Guid? usuario, IEnumerable<RequerimientoTecDto> filas)
    {
        foreach (var fila in filas)
        {
            var original = fila.OriginalRechazado ?? fila.PendienteDeValidacion;
            if (original is null && fila.DocumentosVigentes != 0)
            {
                if (Buscar(fila.Id) is { Recargar: true } obsoleta)
                    _vistas.TryRemove(new KeyValuePair<Guid, Vista>(fila.Id, obsoleta));
                continue;
            }
            var nueva = new Vista(usuario, original);
            _vistas.AddOrUpdate(fila.Id, nueva, (_, anterior) => anterior.Recargar ? nueva : anterior);
        }
    }

    internal Vista? Buscar(Guid clave) => _vistas.GetValueOrDefault(clave);

    internal void ExigirRecarga(Guid clave, Vista vista) =>
        _vistas.TryUpdate(clave, vista with { Recargar = true }, vista);

    internal void Confirmar(Guid clave, OriginalParaCorreccionTec? original)
    {
        if (Buscar(clave) is { } vista && vista.Original == original)
            _vistas.TryRemove(new KeyValuePair<Guid, Vista>(clave, vista));
    }
}
