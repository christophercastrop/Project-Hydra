using CaeManager.Domain.Vehiculos;

namespace CaeManager.Application.Tests.Vehiculos;

/// <summary>Fake en memoria — los handlers de Application se prueban sin base de datos (ver Project-Hydra-Negocio/tecnico/CODING_STANDARDS.md).</summary>
public class VehiculoRepositorioFalso : IVehiculoRepository
{
    public List<Vehiculo> Vehiculos { get; } = [];

    public Task<Vehiculo?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        Task.FromResult(Vehiculos.FirstOrDefault(v => v.Id == id));

    public Task<bool> ExisteConMatriculaAsync(string numeroPlaca, Guid? excluirId = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(Vehiculos.Any(v =>
            !v.EstaEliminado && v.NumeroPlaca == Vehiculo.NormalizarMatricula(numeroPlaca) && v.Id != excluirId));

    /// <summary>Las matrículas por las que se ha preguntado en la papelera.</summary>
    public List<string> MatriculasConsultadasEnPapelera { get; } = [];

    /// <summary>Se ejecuta tras cada consulta de la papelera, para simular otra operación que llega antes del guardado.</summary>
    public Action? AlConsultarPapelera { get; set; }

    public Task<PertenenciaVehiculoEnPapelera?> ObtenerPertenenciaEnPapeleraAsync(string numeroPlaca, CancellationToken cancellationToken = default)
    {
        MatriculasConsultadasEnPapelera.Add(numeroPlaca);
        var pertenencia = Vehiculos
            .Where(v => v.EstaEliminado && v.NumeroPlaca == Vehiculo.NormalizarMatricula(numeroPlaca))
            .Select(v => new PertenenciaVehiculoEnPapelera(v.EmpresaId, v.SubcontrataId))
            .FirstOrDefault();
        AlConsultarPapelera?.Invoke();
        return Task.FromResult(pertenencia);
    }

    public void Agregar(Vehiculo vehiculo) => Vehiculos.Add(vehiculo);
    public void QuitarConductor(VehiculoTrabajador conductor) { }
}
