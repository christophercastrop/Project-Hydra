using System.Net;
using System.Text.RegularExpressions;
using Microsoft.Playwright;

namespace CaeManager.E2ETests;

/// <summary>
/// Instancia propia con el intervalo de revalidación de sesión a 2 s
/// (<c>Sesion:IntervaloRevalidacionSegundos</c>, 60 s por defecto): el corte
/// de una sesión tras desactivar la cuenta es «como mucho un intervalo», y
/// esperar 60 s por cada comprobación no cabe en una suite E2E. También lleva el reloj adelantable de la
/// caducidad por inactividad (<see cref="ExpiracionPorInactividadE2ETests"/>). Colección
/// propia porque el test desactiva y reactiva cuentas de prueba, y el resto de
/// la suite no debe encontrárselas a medias.
/// </summary>
public sealed class WebAppFixtureConRevalidacionRapida : WebAppFixture
{
    private string _ficheroReloj = string.Empty;
    private long _desplazamientoSegundos;

    protected override Task PrepararAntesDeArrancarAsync()
    {
        _ficheroReloj = Path.Combine(Path.GetTempPath(), $"talveg-reloj-e2e-{Guid.NewGuid():N}.txt");
        File.WriteAllText(_ficheroReloj, "0");
        return Task.CompletedTask;
    }

    /// <summary>
    /// Además de la revalidación a 2 s: el reloj del servidor que adelanta <see cref="AdelantarReloj"/>
    /// (<c>Pruebas:RelojDesplazamientoFichero</c>, solo Development) y la siembra del Gestor CAE con cartera
    /// en varios Tenants (<c>DatosPrueba:GestorCaeCarteraMultiTenant</c>), que usa
    /// <see cref="ExpiracionPorInactividadE2ETests"/>. Sin adelantar, el reloj es el del sistema.
    /// </summary>
    protected override IReadOnlyDictionary<string, string> VariablesDeEntornoAdicionales() =>
        new Dictionary<string, string>
        {
            ["Sesion__IntervaloRevalidacionSegundos"] = "2",
            ["Pruebas__RelojDesplazamientoFichero"] = _ficheroReloj,
            ["DatosPrueba__GestorCaeCarteraMultiTenant"] = "true",
        };

    /// <summary>Adelanta el reloj del servidor. Vale para la lectura siguiente: el servidor lee el fichero en cada lectura de la hora.</summary>
    public void AdelantarReloj(TimeSpan tiempo) => EscribirDesplazamiento(_desplazamientoSegundos + (long)tiempo.TotalSeconds);

    /// <summary>Vuelve al reloj del sistema. Solo cuando no queda ninguna sesión viva de la que el reloj pudiera retroceder.</summary>
    public void RestablecerReloj() => EscribirDesplazamiento(0);

    private void EscribirDesplazamiento(long segundos)
    {
        _desplazamientoSegundos = segundos;
        // Escritura y renombrado: el servidor nunca lee un fichero a medio escribir.
        var temporal = _ficheroReloj + ".tmp";
        File.WriteAllText(temporal, segundos.ToString(System.Globalization.CultureInfo.InvariantCulture));
        File.Move(temporal, _ficheroReloj, overwrite: true);
    }
}

[CollectionDefinition("AppCollectionRevalidacionRapida")]
public class AppCollectionRevalidacionRapida : ICollectionFixture<WebAppFixtureConRevalidacionRapida>;

/// <summary>
/// «Desactivar» en /usuarios tiene que cortar las sesiones YA abiertas de esa
/// cuenta, no solo el inicio de sesión nuevo (auditoría de seguridad
/// 2026-09-20: antes, una cookie previa y un circuito de Blazor ya conectado
/// seguían leyendo, exportando y escribiendo indefinidamente).
///
/// <para>
/// Ejerce la aplicación entera —cookie real, circuito real, PostgreSQL real,
/// la pantalla de Usuarios real— porque la propiedad no la garantiza una sola
/// pieza: la rotación del stamp la hace la pantalla, el rechazo de la cookie el
/// <c>SecurityStampValidator</c> a través de <c>SignInManagerCuentaDesactivada</c>, y el
/// del circuito <c>ProveedorAutenticacionRevalidada</c>. Cada pieza tiene su
/// prueba en su capa (integración, arquitectura); esta demuestra que juntas
/// cortan.
/// </para>
///
/// <para>
/// Controles: la misma cookie funciona ANTES de desactivar; una segunda cuenta
/// activa sigue funcionando DESPUÉS (el corte no es genérico); y reactivar no
/// resucita la cookie antigua (eso solo lo garantiza la rotación del stamp,
/// no el rechazo por «cuenta desactivada»).
/// </para>
/// </summary>
[Collection("AppCollectionRevalidacionRapida")]
public class DesactivarCortaLaSesionTests(WebAppFixtureConRevalidacionRapida fixture)
{
    [Fact]
    public async Task Desactivar_una_cuenta_corta_su_cookie_y_su_circuito_y_reactivar_no_los_resucita()
    {
        var emailVictima = Ayudas.EmailPrueba("gestorcae", 1);
        var emailControl = Ayudas.EmailPrueba("gestorcae", 2);

        await using var contextoVictima = await fixture.Browser.NewContextAsync();
        var paginaVictima = await contextoVictima.NewPageAsync();
        await Ayudas.IniciarSesionAsync(paginaVictima, fixture.BaseUrl, emailVictima, Ayudas.ContrasenaUsuariosPrueba);
        await Ayudas.NavegarYEsperarAsync(paginaVictima, $"{fixture.BaseUrl}/clientes");

        await using var contextoControl = await fixture.Browser.NewContextAsync();
        var paginaControl = await contextoControl.NewPageAsync();
        await Ayudas.IniciarSesionAsync(paginaControl, fixture.BaseUrl, emailControl, Ayudas.ContrasenaUsuariosPrueba);
        await Ayudas.NavegarYEsperarAsync(paginaControl, $"{fixture.BaseUrl}/clientes");

        // La cookie de la víctima, guardada ANTES de desactivarla: es la que un
        // navegador abierto (o una exportación con curl) seguiría usando.
        var cookieVictima = await CabeceraCookieAsync(contextoVictima);
        var cookieControl = await CabeceraCookieAsync(contextoControl);

        // Control positivo: antes de desactivar, las dos sesiones funcionan.
        Assert.Equal(HttpStatusCode.OK, await EstadoDeClientesAsync(cookieVictima));
        Assert.Equal(HttpStatusCode.OK, await EstadoDeClientesAsync(cookieControl));

        await CambiarActivacionAsync(emailVictima, "Desactivar", "Usuario desactivado.");

        // Circuito: la página de la víctima, conectada por SignalR sin generar
        // ninguna petición, tiene que ser devuelta a la pantalla de acceso: el
        // proveedor de autenticación revalidado pasa el estado a anónimo y
        // SesionDelCircuito navega con forceLoad.
        await Ayudas.EsperarUrlAsync(paginaVictima, new Regex("/cuenta/iniciar-sesion"));

        // Cookie: la cookie de antes de desactivar ya no autentica. Sin
        // seguir redirecciones: el rechazo es el 302 hacia el acceso.
        Assert.Equal(HttpStatusCode.Redirect, await EstadoDeClientesAsync(cookieVictima));

        // Control negativo: el corte no es genérico, otra cuenta activa sigue.
        Assert.Equal(HttpStatusCode.OK, await EstadoDeClientesAsync(cookieControl));
        Assert.DoesNotContain("/cuenta/iniciar-sesion", paginaControl.Url);

        // Reactivar devuelve la posibilidad de entrar, pero NO resucita la
        // cookie antigua: solo la rotación del stamp al desactivar lo impide
        // (el rechazo por «cuenta desactivada» desaparece al reactivar).
        await CambiarActivacionAsync(emailVictima, "Reactivar", "Usuario reactivado.");
        Assert.Equal(HttpStatusCode.Redirect, await EstadoDeClientesAsync(cookieVictima));

        // Y la cuenta reactivada sí puede iniciar sesión de nuevo.
        await using var contextoNuevo = await fixture.Browser.NewContextAsync();
        var paginaNueva = await contextoNuevo.NewPageAsync();
        await Ayudas.IniciarSesionAsync(paginaNueva, fixture.BaseUrl, emailVictima, Ayudas.ContrasenaUsuariosPrueba);
        Assert.Equal(HttpStatusCode.OK, await EstadoDeClientesAsync(await CabeceraCookieAsync(contextoNuevo)));
    }

    /// <summary>
    /// La orden de volver al acceso (<c>SesionDelCircuito</c>) la ejecuta el
    /// navegador, y un cliente hostil puede ignorarla y seguir hablando con su
    /// circuito. Aquí el navegador la ignora (se aborta la navegación al
    /// acceso): el corte tiene que ser del servidor, y la lista de clientes
    /// que se vuelve a pedir tras desactivar no puede servir datos. Medido al
    /// escribirlo: sin <c>ISesionDeCircuitoInvalidable</c>, <c>TenantActual</c>
    /// caía al <c>HttpContext</c> de la petición que abrió el circuito
    /// (presente, autenticado, con el usuario de entonces) y la lista seguía
    /// llegando.
    /// </summary>
    [Fact]
    public async Task Un_circuito_que_ignora_la_orden_de_salir_tampoco_recibe_datos()
    {
        var emailVictima = Ayudas.EmailPrueba("gestorcae", 1);

        await using var contextoVictima = await fixture.Browser.NewContextAsync();
        var paginaVictima = await contextoVictima.NewPageAsync();
        await Ayudas.IniciarSesionAsync(paginaVictima, fixture.BaseUrl, emailVictima, Ayudas.ContrasenaUsuariosPrueba);
        await Ayudas.NavegarYEsperarAsync(paginaVictima, $"{fixture.BaseUrl}/clientes");

        // Control positivo: antes de desactivar, la lista trae datos.
        var principal = paginaVictima.Locator("main");
        await Assertions.Expect(principal).ToContainTextAsync("Acme");

        // El navegador «ignora» la orden de salir: sin esto SesionDelCircuito
        // llevaría a la víctima al acceso y no habría circuito que interrogar.
        // Un 204 deja el documento actual donde está (abortar la petición lo
        // sustituiría por la página de error del navegador y cerraría el circuito).
        await paginaVictima.RouteAsync("**/cuenta/iniciar-sesion**",
            ruta => ruta.FulfillAsync(new RouteFulfillOptions { Status = 204 }));

        await CambiarActivacionAsync(emailVictima, "Desactivar", "Usuario desactivado.");
        await Task.Delay(TimeSpan.FromSeconds(6)); // varios ciclos de 2 s

        try
        {
            // Pide la lista otra vez por el circuito: ordenar por una columna vuelve a llamar al
            // proveedor de filas de QuickGrid (mismo camino que un cambio de filtro o de página)
            // sin quitar a Acme de la lista si el circuito siguiera sirviendo datos. Antes se
            // cambiaba el tamaño de página, pero desde el rediseño de listados (fase 1) el
            // pie actual muestra «Mostrando N de M» también en una sola página; la siembra tiene 9 Clientes empresariales.
            await paginaVictima.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "Cliente", Exact = true })
                .ClickAsync();

            await Assertions.Expect(principal).Not.ToContainTextAsync("Acme",
                new LocatorAssertionsToContainTextOptions { Timeout = 10_000 });
        }
        finally
        {
            // Deja la cuenta como estaba: el resto de la suite comparte la BD.
            await CambiarActivacionAsync(emailVictima, "Reactivar", "Usuario reactivado.");
        }
    }

    private async Task CambiarActivacionAsync(string emailUsuario, string accion, string textoToast)
    {
        await using var contextoAdmin = await fixture.Browser.NewContextAsync();
        var paginaAdmin = await contextoAdmin.NewPageAsync();
        // Dirección CAE del mismo tenant que las cuentas de prueba: el
        // Administrador inicial (admin@caemanager.local) vive en otra
        // organización y no las ve en su lista de usuarios.
        await Ayudas.IniciarSesionAsync(
            paginaAdmin, fixture.BaseUrl, Ayudas.EmailPrueba("direccioncae", 1), Ayudas.ContrasenaUsuariosPrueba);
        await Ayudas.NavegarYEsperarAsync(paginaAdmin, $"{fixture.BaseUrl}/usuarios");

        // La lista pagina de 20 en 20 y las cuentas de siembra ya no caben en la primera página (las del rol «Control de acceso»,
        // AF-01, se suman a las demás): se filtra por el correo, como haría una persona, para que la fila esté siempre.
        await paginaAdmin.GetByPlaceholder("Filtrar esta pantalla: nombre o correo").FillAsync(emailUsuario);
        var fila = paginaAdmin.Locator("tr").Filter(new LocatorFilterOptions { HasText = emailUsuario });
        await Ayudas.PulsarAccionDeMenuAsync(fila.Locator(".menu-acciones-disparador"), accion);

        // FS-25: desactivar pide confirmación en un diálogo (reactivar no). Sin elegir a
        // quién pasar la cartera, no se reasigna nada.
        if (accion == "Desactivar")
            await paginaAdmin.GetByRole(AriaRole.Dialog)
                .GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Desactivar", Exact = true })
                .ClickAsync();

        await Assertions.Expect(paginaAdmin.Locator(".toast").Filter(new LocatorFilterOptions { HasText = textoToast }))
            .ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 15_000 });
    }

    private static async Task<string> CabeceraCookieAsync(IBrowserContext contexto) =>
        string.Join("; ", (await contexto.CookiesAsync()).Select(c => $"{c.Name}={c.Value}"));

    /// <summary>
    /// GET /clientes con esa cookie y nada más (sin cookie jar, sin seguir
    /// redirecciones): 200 = sesión válida, 302 = rechazada hacia el acceso.
    /// </summary>
    private async Task<HttpStatusCode> EstadoDeClientesAsync(string cabeceraCookie)
    {
        using var manejador = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false };
        using var cliente = new HttpClient(manejador) { BaseAddress = new Uri(fixture.BaseUrl) };
        using var peticion = new HttpRequestMessage(HttpMethod.Get, "/clientes");
        peticion.Headers.Add("Cookie", cabeceraCookie);
        using var respuesta = await cliente.SendAsync(peticion);
        return respuesta.StatusCode;
    }
}
