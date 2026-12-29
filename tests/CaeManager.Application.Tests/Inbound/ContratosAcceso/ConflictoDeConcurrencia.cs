using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

/// <summary>
/// Un conflicto de concurrencia que dice de qué fila es, como el de EF. Este proyecto no tiene proveedor de base con el que
/// obtener una entrada real: solo se sustituye la entidad que la entrada devuelve.
/// </summary>
internal sealed class ConflictoDeConcurrencia(object fila) : DbUpdateConcurrencyException("la fila cambió")
{
    public override IReadOnlyList<EntityEntry> Entries { get; } = [new EntradaDe(fila)];

#pragma warning disable EF1001 // Constructor de uso interno de EF: la entrada no llega a usar lo que recibe.
    private sealed class EntradaDe(object fila) : EntityEntry(null!)
    {
        public override object Entity => fila;
    }
#pragma warning restore EF1001
}
