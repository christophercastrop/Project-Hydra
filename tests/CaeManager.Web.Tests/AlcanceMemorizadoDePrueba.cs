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

    /// <summary>Con <see cref="Falla"/>, el fallo es una cancelación que nadie ha pedido (un plazo vencido de la base).</summary>
    public volatile bool FallaCancelando;

    /// <summary>La comprobación sale bien y lo que falla es esta consulta, al leer.</summary>
    public volatile Type? ConsultaQueFalla;

    /// <summary>La lectura del hilo se queda esperando a esta tarea.</summary>
    public volatile Task<object?>? Retenida;

    public bool Visible { get; private set; } = true;
    public int Invalidaciones => Volatile.Read(ref _invalidaciones);

    public void Invalidar()
    {
        Interlocked.Increment(ref _invalidaciones);
        if (Falla && FallaCancelando) throw new OperationCanceledException();
        if (Falla) throw new InvalidOperationException("No se puede comprobar el acceso.");
        Visible = !Revocado;
    }

    public static AlcanceMemorizadoDePrueba Registrar(IServiceCollection servicios, ICoordenadaSesionPrivilegiada? coordenada = null)
    {
        var alcance = new AlcanceMemorizadoDePrueba();
        // TryAdd: un arnés común lo registra siempre, y un caso que mira la comprobación lo pone antes.
        servicios.TryAddSingleton(new AccesoDeRelecturaAutomatica(new PuertaAccesoDatos(), alcance, new SesionPrivilegiadaAusente(),
            coordenada ?? new CoordenadaSesionPrivilegiadaAusente(), []));
        return alcance;
    }
}
