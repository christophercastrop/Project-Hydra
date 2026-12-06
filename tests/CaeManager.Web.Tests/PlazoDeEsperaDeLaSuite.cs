using System.Runtime.CompilerServices;
using Bunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// Plazo por defecto de los WaitFor* de bUnit para toda la suite: 10 s, para que un runner cargado no dé falsos rojos.
/// Es también el plazo de las invocaciones JS sin resultado configurado, que bUnit corta al vencer: un test que deja una
/// llamada pendiente a propósito (p. ej. la descarga de HerramientasPdf) debe esperar el corte de la pantalla con un tope
/// propio menor que este plazo, o el de bUnit lo enmascara.
/// </summary>
internal static class PlazoDeEsperaDeLaSuite
{
#pragma warning disable CA2255 // Es un ensamblado de tests, no una biblioteca: el inicializador es justo lo que se quiere.
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Fijar() => BunitContext.DefaultWaitTimeout = TimeSpan.FromSeconds(10);
}
