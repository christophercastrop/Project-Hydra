using System.Runtime.CompilerServices;
using Bunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// Espera por defecto de los WaitFor* de bUnit en toda la suite: 10 s en vez del segundo que trae
/// bUnit 2.11.3 (<see cref="BunitContext.DefaultWaitTimeout"/>, estático). Es una guarda de liveness,
/// no una medida de rapidez: un WaitForAssertion termina en cuanto su aserción se cumple, así que
/// el plazo solo cuenta cuando el test va a fallar de todos modos. Con 1 s, varios preflights a la
/// vez en la misma máquina dejaban tests sin una sola comprobación («Check count: 0») porque el
/// primer intento esperaba hilo más de un segundo. Las llamadas que pasan un timeout explícito
/// lo conservan. Se fija aquí una sola vez, como la cultura (ver <see cref="CulturaDeLaSuite"/>).
/// </summary>
internal static class EsperaPorDefectoDeLaSuite
{
    internal static readonly TimeSpan Espera = TimeSpan.FromSeconds(10);

#pragma warning disable CA2255 // Es un ensamblado de tests, no una biblioteca: el inicializador es justo lo que se quiere.
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void FijarEspera() => BunitContext.DefaultWaitTimeout = Espera;
}
