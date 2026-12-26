using CaeManager.Domain.Common;
using CaeManager.Domain.Visitas;

namespace CaeManager.Application.Tests.Visitas;

/// <summary>Fake en memoria — los handlers de Application se prueban sin base de datos (ver Project-Hydra-Negocio/tecnico/CODING_STANDARDS.md).</summary>
public class VisitaRepositorioFalso : IVisitaRepository
{
    public List<Visita> Visitas { get; } = [];
    public List<Guid> Recargas { get; } = [];
    public Guid? EnConflicto { get; set; }
    private readonly Dictionary<Guid, Visita> _copiasCanceladas = [];

    public Visita SimularReactivacionEnOtraSesion(Visita vigente)
    {
        // El circuito conserva la versión cancelada. La otra sesión guardó la reactivación con otra versión.
        var copia = new Visita(vigente.CentroId, vigente.FechaInicio, vigente.FechaFin, vigente.Notas);
        typeof(Entity).GetProperty(nameof(Entity.Id))!.SetValue(copia, vigente.Id);
        if (vigente.ConversacionOrigenId is { } origen && vigente.FechaHoraSolicitudUtc is { } solicitud)
            copia.RegistrarOrigenSolicitud(origen, solicitud);

        var cancelacion = DateTime.UtcNow.AddMinutes(-5);
        copia.Cancelar(cancelacion, null);
        _copiasCanceladas.Add(copia.Id, copia);
        vigente.Cancelar(cancelacion, null);
        vigente.Reactivar(DateTime.UtcNow, null);
        return copia;
    }

    public Task<Visita?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        Task.FromResult(_copiasCanceladas.GetValueOrDefault(id) ?? Visitas.FirstOrDefault(v => v.Id == id));

    /// <summary>Lo que otra persona guardó y esta copia todavía no tiene: solo lo trae la lectura actualizada.</summary>
    public Action<Visita>? CambioDeOtraPersona { get; set; }

    public async Task<Visita?> ObtenerPorIdActualizadoAsync(Guid id, CancellationToken cancellationToken = default)
    {
        Recargas.Add(id);
        if (id == EnConflicto) throw new Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException();
        _copiasCanceladas.Remove(id);
        var visita = await ObtenerPorIdAsync(id, cancellationToken);
        if (visita is not null)
            CambioDeOtraPersona?.Invoke(visita);
        return visita;
    }

    public void Agregar(Visita visita) => Visitas.Add(visita);
}
