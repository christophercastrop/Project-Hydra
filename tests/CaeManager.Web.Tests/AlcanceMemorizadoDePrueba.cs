using CaeManager.Application.Common;
using CaeManager.Application.Plataforma;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace CaeManager.Web.Tests;

/// <summary>
/// Como el alcance del circuito: una revocación hecha desde fuera no se ve hasta que se descarta lo memoizado. Registra el
/// <see cref="AccesoDeRelecturaAutomatica"/> real sobre este doble.
/// </summary>
internal sealed class AlcanceMemorizadoDePrueba : IInvalidadorAlcance
{
    private int _invalidaciones;

    public volatile bool Revocado;
    public volatile bool Falla;

    public bool Visible { get; private set; } = true;
    public int Invalidaciones => Volatile.Read(ref _invalidaciones);

    public void Invalidar()
    {
        Interlocked.Increment(ref _invalidaciones);
        if (Falla) throw new InvalidOperationException("No se puede comprobar el acceso.");
        Visible = !Revocado;
    }

    public static AlcanceMemorizadoDePrueba Registrar(IServiceCollection servicios)
    {
        var alcance = new AlcanceMemorizadoDePrueba();
        // TryAdd: un arnés común lo registra siempre, y un caso que mira la comprobación lo pone antes.
        servicios.TryAddSingleton(new AccesoDeRelecturaAutomatica(new PuertaAccesoDatos(), alcance, new SesionPrivilegiadaAusente(), []));
        return alcance;
    }
}
