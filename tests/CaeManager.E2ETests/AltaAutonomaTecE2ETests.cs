using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace CaeManager.E2ETests;

[Collection("AppCollectionAccesoFisico")]
public class AltaAutonomaTecE2ETests(WebAppFixtureAccesoFisico fixture)
{
    private const int EsperaMs = 30_000;
    private const string GestoraTce = "gestora.deltasur.inbound@caemanager.local";
    private const string Empresa = "Instalaciones Prueba Teruel E2E S.L.";
    private const string Correo = "alta@instalaciones-teruel.example";
    private const string Centro = "Centro de cross-docking Teruel";
    private static readonly string Cif = Ayudas.GenerarCifValido(8_391_407);

    [Fact]
    public async Task Con_el_envio_cerrado_la_invitacion_se_puede_reintentar_y_el_alta_publica_guarda_los_datos_de_la_Empresa_sin_Tenant()
    {
        await using var contextoTce = await fixture.Browser.NewContextAsync();
        var gestora = await contextoTce.NewPageAsync();
        await Ayudas.IniciarSesionAsync(gestora, fixture.BaseUrl, GestoraTce, Ayudas.ContrasenaUsuariosPrueba);
        await DarDeAltaContratoAsync(gestora);
        await SolicitarInvitacionAsync(gestora);

        // B-08 usa el canal general de correo. Su enlace público es /alta, sin token de invitación.
        await using var contextoInvitada = await fixture.Browser.NewContextAsync();
        var invitada = await contextoInvitada.NewPageAsync();
        await VerificarCorreoAsync(invitada);
        await GuardarDatosDeLaEmpresaAsync(invitada);

        await Ayudas.NavegarYEsperarAsync(gestora, gestora.Url);
        var vinculo = gestora.Locator("[data-pieza=vinculo-contrato]");
        await Expect(vinculo).ToContainTextAsync(Cif, new() { Timeout = EsperaMs });
        await Expect(vinculo).ToContainTextAsync("Sin vincular", new() { Timeout = EsperaMs });
    }

    private async Task DarDeAltaContratoAsync(IPage gestora)
    {
        await Ayudas.NavegarYEsperarAsync(gestora, $"{fixture.BaseUrl}/inbound/contratos");
        await gestora.Locator("[data-keytip-contenedor=N]").GetByRole(AriaRole.Button, new() { Name = "Dar de alta", Exact = true }).ClickAsync();
        var alta = gestora.GetByRole(AriaRole.Dialog);
        await alta.GetByLabel("CIF o NIF", new() { Exact = true }).FillAsync(Cif);
        await alta.GetByLabel("Razón social", new() { Exact = true }).FillAsync(Empresa);

        // El alta de la Empresa contratista avanza directamente al paso del Centro.
        var contacto = alta.Locator("[data-pieza=contacto-contratista]");
        await contacto.GetByLabel("Nombre y apellidos").FillAsync("Elena Prueba Teruel");
        await contacto.GetByLabel("Correo").FillAsync(Correo);
        await alta.GetByRole(AriaRole.Button, new() { Name = "Dar de alta Empresa contratista", Exact = true }).ClickAsync();
        await alta.GetByLabel("Centro", new() { Exact = true }).SelectOptionAsync(
            new SelectOptionValue { Label = $"{Centro} · Logística Delta Sur S.A." });
        var hoy = Ayudas.HoyDeNegocio();
        await Ayudas.RellenarFechaAsync(alta.GetByLabel("Inicio", new() { Exact = true }), hoy);
        await Ayudas.RellenarFechaAsync(alta.GetByLabel("Fin", new() { Exact = true }), hoy.AddMonths(6));
        await alta.GetByRole(AriaRole.Button, new() { Name = "Continuar", Exact = true }).ClickAsync();
        await alta.GetByRole(AriaRole.Button, new() { Name = "Dar de alta contrato de acceso", Exact = true }).ClickAsync();
        await Expect(alta).ToBeHiddenAsync(new() { Timeout = EsperaMs });

        var fila = gestora.GetByRole(AriaRole.Row, new() { Name = Empresa });
        await Expect(fila).ToContainTextAsync(Cif, new() { Timeout = EsperaMs });
        await Expect(fila).ToContainTextAsync(Centro, new() { Timeout = EsperaMs });
        await Expect(fila.GetByRole(AriaRole.Cell, new() { Name = "Activo", Exact = true })).ToBeVisibleAsync(new() { Timeout = EsperaMs });
        await fila.GetByRole(AriaRole.Link, new() { Name = Empresa, Exact = true }).ClickAsync();
    }

    private static async Task SolicitarInvitacionAsync(IPage gestora)
    {
        const string enviar = "Enviar invitación al alta";
        var invitacion = gestora.Locator("[data-pieza=invitacion-alta]");
        await invitacion.GetByRole(AriaRole.Button, new() { Name = enviar, Exact = true }).ClickAsync();
        var confirmacion = gestora.GetByRole(AriaRole.Dialog);
        await Expect(confirmacion).ToContainTextAsync(Empresa, new() { Timeout = EsperaMs });
        await confirmacion.GetByRole(AriaRole.Button, new() { Name = enviar, Exact = true }).ClickAsync();
        await Expect(invitacion.GetByRole(AriaRole.Status)).ToHaveTextAsync(
            "No se ha podido enviar la invitación al alta.", new() { Timeout = EsperaMs });
        await Expect(invitacion.GetByRole(AriaRole.Button, new() { Name = "Reintentar el envío de la invitación" }))
            .ToBeEnabledAsync(new() { Timeout = EsperaMs });
    }

    private async Task VerificarCorreoAsync(IPage invitada)
    {
        await invitada.GotoAsync($"{fixture.BaseUrl}/alta");
        await invitada.GetByLabel("Correo profesional").FillAsync(Correo);
        await invitada.GetByLabel("Contraseña").FillAsync(Ayudas.ContrasenaUsuariosPrueba);
        await Expect(invitada.Locator("[data-reto-estado]")).ToHaveTextAsync("Comprobación completada.", new() { Timeout = EsperaMs });

        var html = await SolicitarYRecibirCorreoAsync(invitada);
        Assert.True(html.Contains($"<!-- Para: {Correo} -->", StringComparison.Ordinal), "El correo no va dirigido a la persona invitada.");
        await invitada.SetContentAsync(html);
        var enlace = invitada.GetByRole(AriaRole.Link, new() { Name = "Confirmar mi correo", Exact = true });
        var destino = await enlace.GetAttributeAsync("href");
        Assert.True(destino?.StartsWith($"{fixture.BaseUrl}/alta/verificar?token=", StringComparison.Ordinal),
            "El enlace de verificación debe apuntar a la aplicación local.");
        await enlace.ClickAsync();
        await invitada.GetByLabel("Contraseña").FillAsync(Ayudas.ContrasenaUsuariosPrueba);
        await invitada.GetByRole(AriaRole.Button, new() { Name = "Confirmar mi correo" }).ClickAsync();
        await Expect(invitada).ToHaveURLAsync($"{fixture.BaseUrl}/alta/organizacion", new() { Timeout = EsperaMs });
    }

    private async Task<string> SolicitarYRecibirCorreoAsync(IPage invitada)
    {
        // La cola escribe el correo en segundo plano. Se observa el buzón antes del POST para no perder la entrega.
        var buzon = Directory.CreateDirectory(fixture.BuzonAlta);
        try
        {
            using var observador = new FileSystemWatcher(buzon.FullName, "*.html") { NotifyFilter = NotifyFilters.LastWrite };
            var escrito = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            observador.Changed += (_, cambio) => escrito.TrySetResult(cambio.FullPath);
            observador.EnableRaisingEvents = true;
            await invitada.GetByRole(AriaRole.Button, new() { Name = "Crear cuenta", Exact = true }).ClickAsync();
            await Expect(invitada.GetByRole(AriaRole.Heading, new() { Name = "Revisa tu correo" })).ToBeVisibleAsync(new() { Timeout = EsperaMs });
            var ruta = await escrito.Task.WaitAsync(TimeSpan.FromMilliseconds(EsperaMs));
            return await File.ReadAllTextAsync(ruta);
        }
        finally
        {
            foreach (var correo in buzon.EnumerateFiles("*.html"))
                correo.Delete();
            buzon.Delete();
        }
    }

    private async Task GuardarDatosDeLaEmpresaAsync(IPage invitada)
    {
        await invitada.GetByLabel("Razón social").FillAsync(Empresa);
        await invitada.GetByLabel("CIF o NIF").FillAsync(Cif);
        await invitada.GetByLabel("Domicilio fiscal").FillAsync("Calle de Prueba 14, Teruel");
        await invitada.GetByLabel("Trabajadores activos").SelectOptionAsync(new SelectOptionValue { Label = "De 1 a 10" });
        await invitada.GetByRole(AriaRole.Checkbox, new() { Name = "Declaro que represento a esta organización" }).CheckAsync();
        await invitada.GetByRole(AriaRole.Button, new() { Name = "Continuar" }).ClickAsync();

        // El último paso disponible deja la Solicitud de alta en DatosCompletos. Todavía no hay cuenta activa.
        var guardados = invitada.GetByRole(AriaRole.Heading, new() { Name = "Datos guardados", Exact = true });
        await Expect(guardados).ToBeVisibleAsync(new() { Timeout = EsperaMs });
        await invitada.GotoAsync($"{fixture.BaseUrl}/alta/organizacion");
        await Expect(guardados).ToBeVisibleAsync(new() { Timeout = EsperaMs });
    }
}
