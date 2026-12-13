using CaeManager.Application.Common;

namespace CaeManager.Web.Components.Layout;

public interface IContadorAsignacionesPendientesMenu
{
    Task<int?> ObtenerAsync(CancellationToken cancellationToken);
}

/// <summary>Una lectura por refresco del circuito para el menú lateral y el cajón móvil.</summary>
public sealed class RefrescoContadoresMenu(IContadorAsignacionesPendientesMenu contador, ILogger<RefrescoContadoresMenu> logger)
{
    private static readonly TimeSpan EsperaMaxima = TimeSpan.FromSeconds(10);

    public event Action<int?>? Actualizado;

    private bool _leyendo;
    private bool _repetir;

    public void Solicitar()
    {
        if (Actualizado is null) return;
        if (_leyendo)
        {
            _repetir = true;
            return;
        }
        _ = CargarAsync();
    }

    private async Task CargarAsync()
    {
        _leyendo = true;
        try
        {
            do
            {
                _repetir = false;
                int? total = null;
                try
                {
                    using var tope = new CancellationTokenSource(EsperaMaxima);
                    total = await contador.ObtenerAsync(tope.Token);
                }
                catch (Exception ex)
                {
                    // Una lectura fallida también retira la cifra anterior.
                    logger.LogWarning("Se descartó el contador de asignaciones pendientes. {Diagnostico}", DiagnosticoExcepcion.Describir(ex));
                }

                if (!_repetir)
                    Actualizado?.Invoke(total);
            } while (_repetir && Actualizado is not null);
        }
        finally
        {
            _leyendo = false;
        }
    }
}
