using System.Reflection;
using CaeManager.Application.Reclamaciones;

namespace CaeManager.Application.Tests.Reclamaciones;

/// <summary>
/// El servicio real de pendientes con otra persona guardando justo después de leer los plazos de Centro y antes de leer las filas del envío.
/// </summary>
public class CorreccionTrasLeerLosPlazos : DispatchProxy
{
    private IPendientesDeReclamacionService _real = null!;
    private Action _guardar = null!;

    public static IPendientesDeReclamacionService Crear(IPendientesDeReclamacionService real, Action guardar)
    {
        var doble = Create<IPendientesDeReclamacionService, CorreccionTrasLeerLosPlazos>();
        ((CorreccionTrasLeerLosPlazos)(object)doble)._real = real;
        ((CorreccionTrasLeerLosPlazos)(object)doble)._guardar = guardar;
        return doble;
    }

    protected override object? Invoke(MethodInfo? metodo, object?[]? argumentos)
    {
        var respuesta = metodo!.Invoke(_real, argumentos);
        // Los dobles de contexto responden al momento: la tarea ya ha terminado.
        if (metodo.Name == nameof(IPendientesDeReclamacionService.LeerAdelantosAsync) && respuesta is Task { IsCompletedSuccessfully: true })
            _guardar();
        return respuesta;
    }
}
