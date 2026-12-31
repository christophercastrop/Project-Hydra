using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace CaeManager.E2ETests;

public sealed partial class CarneYPorteriaInboundE2ETests
{
    [Fact]
    public Task La_emergencia_invalida_las_dos_firmas_anteriores_y_porteria_admite_el_carne_renovado() =>
        SinDatosSensiblesAsync(async () =>
        {
            await using var contextoTec = await fixture.Browser.NewContextAsync(new() { AcceptDownloads = true });
            await using var contextoPorteria = await fixture.Browser.NewContextAsync();
            await using var contextoPlataforma = await fixture.Browser.NewContextAsync();
            var tec = await EntrarAsync(contextoTec, "usuario.moncayo.inbound@caemanager.local");
            var porteria = await EntrarAsync(contextoPorteria, "porteria.deltasur.inbound@caemanager.local");
            await AbrirAsync(porteria, "inbound/control-acceso");
            var centro = await porteria.GetByRole(AriaRole.Link, new() { Name = Zaragoza, Exact = true })
                .GetAttributeAsync("href") ?? throw new InvalidOperationException();

            _paso = "Comprobar el primer PDF antes de consultar la clave activa";
            var primero = await DescargarAsync(tec, NombreInicial);
            var accionInicial = await AccionAutorizadaAsync(primero);
            var inicial = LeerFirmaDelCarne(primero);

            _paso = "Contrastar la clave de firma del primer PDF con la de Plataforma";
            var plataforma = await contextoPlataforma.NewPageAsync();
            await Ayudas.IniciarSesionAsync(plataforma, fixture.BaseUrl, Ayudas.EmailAdministrador, Ayudas.ContrasenaAdministrador);
            await fixture.ComprobarActoFundacionalAsync(plataforma);
            await AbrirAsync(plataforma, "configuracion/plataforma");
            var seccion = plataforma.Locator("section[aria-labelledby='rotacion-carnes']");
            await Expect(seccion.Locator("dl code")).ToHaveTextAsync(inicial.Kid);

            _paso = "Conservar el primer carné y comprobar otro firmado tras la rotación ordinaria";
            var ordinaria = await RotarYComprobarAuditoriaAsync(seccion, emergencia: false);
            Assert.NotEqual(inicial.Kid, ordinaria);
            var segundo = await DescargarAsync(tec, NombreInicial);
            Assert.Equal((ordinaria, inicial.Id, inicial.Serie), LeerFirmaDelCarne(segundo));
            Assert.Equal(accionInicial, await AccionAutorizadaAsync(primero));
            Assert.Equal(accionInicial, await AccionAutorizadaAsync(segundo));

            _paso = "Confirmar la emergencia y comprobar que la clave activa coincide con la auditada";
            var emergencia = await RotarYComprobarAuditoriaAsync(seccion, emergencia: true);
            Assert.NotEqual(inicial.Kid, emergencia);
            Assert.NotEqual(ordinaria, emergencia);

            _paso = "Rechazar en portería tanto la firma conservada como la que estaba activa";
            foreach (var anterior in new[] { primero, segundo })
            {
                var resultado = await LeerEnPorteriaAsync(porteria, centro, anterior);
                await Expect(resultado).ToHaveAttributeAsync("data-estado", "rojo");
                await Expect(resultado).ToContainTextAsync("Credencial no válida");
                await Expect(resultado.Locator("[data-dato=nombre], [data-dato=documento]")).ToHaveCountAsync(0);
                await Expect(AccionesDeRegistro(resultado)).ToHaveCountAsync(0);
            }

            _paso = "Volver a descargar la misma credencial sin regenerar la serie y comprobarla en portería";
            var renovado = await DescargarAsync(tec, NombreInicial);
            Assert.Equal((emergencia, inicial.Id, inicial.Serie), LeerFirmaDelCarne(renovado));
            Assert.Equal(accionInicial, await AccionAutorizadaAsync(renovado));

            static ILocator AccionesDeRegistro(ILocator resultado) =>
                resultado.Locator("[data-accion=registrar-entrada], [data-accion=registrar-salida]");

            async Task<string> AccionAutorizadaAsync(string lectura)
            {
                var resultado = await LeerEnPorteriaAsync(porteria, centro, lectura);
                await Expect(resultado).ToHaveAttributeAsync("data-estado", "verde");
                await Expect(resultado.Locator("[data-dato=nombre]")).ToHaveTextAsync(NombreInicial);
                // Otro recorrido de la colección puede haber dejado una entrada abierta en Zaragoza.
                var accion = AccionesDeRegistro(resultado);
                await Expect(accion).ToBeEnabledAsync();
                return await accion.GetAttributeAsync("data-accion") ?? throw new InvalidOperationException();
            }
        });

    private static (string Kid, string Id, string Serie) LeerFirmaDelCarne(string lectura) =>
        lectura.Split('.') is ["v1", var kid, var id, var serie, _, _]
            ? (kid, id, serie)
            : throw new InvalidOperationException();

    private static async Task<string> RotarYComprobarAuditoriaAsync(ILocator seccion, bool emergencia)
    {
        var modalidad = emergencia ? "Rotación de emergencia" : "Rotación ordinaria";
        await Boton(seccion, modalidad).ClickAsync();
        await seccion.GetByLabel("Motivo para el registro de auditoría", new() { Exact = true })
            .FillAsync($"Ensayo de portería. {modalidad}");
        if (emergencia)
        {
            await seccion.GetByRole(AriaRole.Checkbox, new()
            {
                Name = "Confirmo que es una nueva emergencia y que se invalidarán también los carnés renovados.",
                Exact = true,
            }).CheckAsync();
        }
        await Boton(seccion, emergencia ? "Rotar e invalidar todos los carnés" : "Rotar y conservar los carnés").ClickAsync();
        await Expect(seccion.Locator("p[role=status]")).ToHaveTextAsync(emergencia
            ? "Clave rotada. Todas las personas deben volver a descargar sus carnés."
            : "Clave rotada. Se conservan los carnés anteriores.", new() { Timeout = EsperaMs });
        var auditoria = seccion.Locator("dl");
        await Expect(auditoria).ToContainTextAsync(modalidad);
        await Expect(auditoria).ToContainTextAsync("Actor real");
        var claves = auditoria.Locator("code");
        await Expect(claves).ToHaveCountAsync(2);
        var kid = Assert.Single((await claves.AllTextContentsAsync()).Distinct());
        Assert.Matches("^[0-9a-f]{16}$", kid);
        return kid;
    }
}
