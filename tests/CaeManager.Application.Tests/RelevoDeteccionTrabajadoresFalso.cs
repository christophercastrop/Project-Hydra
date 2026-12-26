using CaeManager.Application.Trabajadores.Deteccion;
using CaeManager.Domain.Documentos;

namespace CaeManager.Application.Tests;

/// <summary>Para las pruebas de renovar que no miran la detección de personal: guarda lo que se le pidió y no hace nada.</summary>
public class RelevoDeteccionTrabajadoresFalso : IRelevoDeteccionTrabajadoresService
{
    public List<(Documento Anterior, Documento Nuevo)> Relevos { get; } = [];

    public Task AgregarAsync(Documento anterior, Documento nuevo, TipoDocumento tipo, CancellationToken cancellationToken = default)
    {
        Relevos.Add((anterior, nuevo));
        return Task.CompletedTask;
    }
}
