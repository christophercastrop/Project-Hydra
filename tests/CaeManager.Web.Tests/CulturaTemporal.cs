using System.Globalization;

namespace CaeManager.Web.Tests;

/// <summary>Fija el idioma de la interfaz durante una prueba y restaura el anterior al salir.</summary>
internal sealed class CulturaTemporal : IDisposable
{
    private readonly CultureInfo _anterior = CultureInfo.CurrentUICulture;

    public CulturaTemporal(string nombre) => CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(nombre);

    public void Dispose() => CultureInfo.CurrentUICulture = _anterior;
}
