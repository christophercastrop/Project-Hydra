using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace CaeManager.E2ETests;

[Collection("AppCollectionAccesoFisico")]
public class AltaAutonomaTecE2ETests(WebAppFixtureAccesoFisico fixture)
{
    private const int EsperaMs = 30_000;
    private const string GestoraTce = "gestora.deltasur.inbound@caemanager.local";
    private const string Empresa = "Instalaciones Prueba Teruel E2E S.L.";
    private const string CorreoAlta = "alta@montajes-prueba.example";
    private const string Centro = "Centro de cross-docking Teruel";
    private static readonly string Cif = Ayudas.GenerarCifValido(8_391_407);

    [Fact]
    public async Task Con_el_envio_cerrado_fallan_la_invitacion_y_su_reintento_y_el_registro_autonomo_independiente_guarda_la_solicitud()
    {
        await using var contextoTce = await fixture.Browser.NewContextAsync();
        var gestora = await contextoTce.NewPageAsync();
        await Ayudas.IniciarSesionAsync(gestora, fixture.BaseUrl, GestoraTce, Ayudas.ContrasenaUsuariosPrueba);
        var contrato = await DarDeAltaContratoAsync(gestora);
        await SolicitarYReintentarInvitacionAsync(gestora, contrato);

        await Ayudas.NavegarYEsperarAsync(gestora, gestora.Url);
        var vinculo = gestora.Locator("[data-pieza=vinculo-contrato]");
        await Expect(vinculo).ToContainTextAsync(Cif, new() { Timeout = EsperaMs });
        await Expect(vinculo).ToContainTextAsync("Sin vincular", new() { Timeout = EsperaMs });

        // El registro autónomo empieza en /alta, sin token de invitación y con datos de otra Empresa.
        await using var contextoAlta = await fixture.Browser.NewContextAsync();
        var solicitante = await contextoAlta.NewPageAsync();
        await VerificarCorreoAsync(solicitante);
        await GuardarDatosDeLaEmpresaAsync(solicitante);
    }

    private async Task<string> DarDeAltaContratoAsync(IPage gestora)
    {
        await Ayudas.NavegarYEsperarAsync(gestora, $"{fixture.BaseUrl}/inbound/contratos");
        await gestora.Locator("[data-keytip-contenedor=N]").GetByRole(AriaRole.Button, new() { Name = "Dar de alta", Exact = true }).ClickAsync();
        var alta = gestora.GetByRole(AriaRole.Dialog);
        await alta.GetByLabel("CIF o NIF", new() { Exact = true }).FillAsync(Cif);
        await alta.GetByLabel("Razón social", new() { Exact = true }).FillAsync(Empresa);

        // El alta de la Empresa contratista avanza directamente al paso del Centro.
        var contacto = alta.Locator("[data-pieza=contacto-contratista]");
        await contacto.GetByLabel("Nombre y apellidos").FillAsync("Elena Prueba Teruel");
        await contacto.GetByLabel("Correo").FillAsync("alta@instalaciones-teruel.example");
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
        var contrato = await fila.GetAttributeAsync("data-contrato") ?? throw new InvalidOperationException("Falta el identificador del contrato.");
        await fila.GetByRole(AriaRole.Link, new() { Name = Empresa, Exact = true }).ClickAsync();
        return contrato;
    }

    private async Task SolicitarYReintentarInvitacionAsync(IPage gestora, string contrato)
    {
        var invitacion = gestora.Locator("[data-pieza=invitacion-alta]");
        var confirmacion = gestora.GetByRole(AriaRole.Dialog);
        await IntentarAsync("Enviar invitación al alta", "1");
        await IntentarAsync("Reintentar el envío de la invitación", "2");

        async Task IntentarAsync(string accion, string intentos)
        {
            await invitacion.GetByRole(AriaRole.Button, new() { Name = accion, Exact = true }).ClickAsync();
            await Expect(confirmacion).ToContainTextAsync(Empresa, new() { Timeout = EsperaMs });
            await confirmacion.GetByRole(AriaRole.Button, new() { Name = accion, Exact = true }).ClickAsync();
            await Expect(confirmacion).ToBeHiddenAsync(new() { Timeout = EsperaMs });
            await Expect(invitacion.GetByRole(AriaRole.Status)).ToHaveTextAsync(
                "No se ha podido enviar la invitación al alta.", new() { Timeout = EsperaMs });
            // El aviso es idéntico tras ambos fallos. El contador distingue el reintento de un botón sin efecto.
            Assert.Equal(intentos, await fixture.LeerValorSqlAsync("""
                SELECT "Intentos" FROM "InvitacionesAltaTecInbound"
                WHERE "ContratoAccesoId" = CAST(@contrato AS uuid) AND "Estado" = 'Fallida'
                """, ("contrato", contrato)));
        }
    }

    private async Task VerificarCorreoAsync(IPage solicitante)
    {
        await solicitante.GotoAsync($"{fixture.BaseUrl}/alta");
        await solicitante.GetByLabel("Correo profesional").FillAsync(CorreoAlta);
        await solicitante.GetByLabel("Contraseña").FillAsync(Ayudas.ContrasenaUsuariosPrueba);
        await Expect(solicitante.Locator("[data-reto-estado]")).ToHaveTextAsync("Comprobación completada.", new() { Timeout = EsperaMs });

        var html = await SolicitarYRecibirCorreoAsync(solicitante);
        Assert.True(html.Contains($"<!-- Para: {CorreoAlta} -->", StringComparison.Ordinal), "El correo no va dirigido a la solicitante.");
        await solicitante.SetContentAsync(html);
        var enlace = solicitante.GetByRole(AriaRole.Link, new() { Name = "Confirmar mi correo", Exact = true });
        var destino = await enlace.GetAttributeAsync("href");
        Assert.True(destino?.StartsWith($"{fixture.BaseUrl}/alta/verificar?token=", StringComparison.Ordinal),
            "El enlace de verificación debe apuntar a la aplicación local.");
        await enlace.ClickAsync();
        await solicitante.GetByLabel("Contraseña").FillAsync(Ayudas.ContrasenaUsuariosPrueba);
        await solicitante.GetByRole(AriaRole.Button, new() { Name = "Confirmar mi correo" }).ClickAsync();
        await Expect(solicitante).ToHaveURLAsync($"{fixture.BaseUrl}/alta/organizacion", new() { Timeout = EsperaMs });
    }

    private async Task<string> SolicitarYRecibirCorreoAsync(IPage solicitante)
    {
        var buzon = Directory.CreateDirectory(fixture.BuzonAlta);
        using var plazo = new CancellationTokenSource();
        try
        {
            await solicitante.GetByRole(AriaRole.Button, new() { Name = "Crear cuenta", Exact = true }).ClickAsync();
            await Expect(solicitante.GetByRole(AriaRole.Heading, new() { Name = "Revisa tu correo" })).ToBeVisibleAsync(new() { Timeout = EsperaMs });

            // El remitente de desarrollo escribe directamente en el .html. Puede aparecer antes de cerrarse.
            plazo.CancelAfter(EsperaMs);
            using var sondeo = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
            while (true)
            {
                await sondeo.WaitForNextTickAsync(plazo.Token);
                foreach (var correo in buzon.EnumerateFiles("*.html"))
                {
                    try
                    {
                        using var lector = new StreamReader(correo.Open(FileMode.Open, FileAccess.Read, FileShare.None));
                        var html = await lector.ReadToEndAsync(plazo.Token);
                        if (html.Contains("Confirmar mi correo</a>", StringComparison.Ordinal)
                            && html.EndsWith("no se crea nada.</p>", StringComparison.Ordinal))
                            return html;
                    }
                    catch (IOException)
                    {
                        // El escritor aún puede tener abierto el fichero.
                    }
                }
            }
        }
        catch (OperationCanceledException ex) when (plazo.IsCancellationRequested)
        {
            throw new TimeoutException("No se recibió el correo de verificación completo.", ex);
        }
        finally
        {
            foreach (var correo in buzon.EnumerateFiles("*.html"))
                correo.Delete();
            buzon.Delete();
        }
    }

    private async Task GuardarDatosDeLaEmpresaAsync(IPage solicitante)
    {
        const string razonSocial = "Montajes Prueba E2E S.L.";
        const string domicilio = "Calle de Prueba 14, Teruel";
        var cifAlta = Ayudas.GenerarCifValido(8_391_408);
        await solicitante.GetByLabel("Razón social").FillAsync(razonSocial);
        await solicitante.GetByLabel("CIF o NIF").FillAsync(cifAlta);
        await solicitante.GetByLabel("Domicilio fiscal").FillAsync(domicilio);
        await solicitante.GetByLabel("Trabajadores activos").SelectOptionAsync(new SelectOptionValue { Label = "De 1 a 10" });
        await solicitante.GetByRole(AriaRole.Checkbox, new() { Name = "Declaro que represento a esta organización" }).CheckAsync();
        await solicitante.GetByRole(AriaRole.Button, new() { Name = "Continuar" }).ClickAsync();

        // El último paso disponible deja la Solicitud de alta en DatosCompletos. Todavía no hay cuenta activa.
        var guardados = solicitante.GetByRole(AriaRole.Heading, new() { Name = "Datos guardados", Exact = true });
        await Expect(guardados).ToBeVisibleAsync(new() { Timeout = EsperaMs });
        await solicitante.GotoAsync($"{fixture.BaseUrl}/alta/organizacion");
        await Expect(guardados).ToBeVisibleAsync(new() { Timeout = EsperaMs });

        // Al volver solo se muestra el estado. Los valores de la Solicitud de alta no se muestran en la ficha del contrato.
        Assert.Equal("1", await fixture.LeerValorSqlAsync("""
            SELECT count(*) FROM "SolicitudesAlta"
            WHERE "Correo" = @correo AND "Estado" = 'DatosCompletos' AND "TenantIdCreado" IS NULL
              AND "RazonSocial" = @razon AND "CifNif" = @cif AND "DomicilioFiscal" = @domicilio AND "Tramo" = 'De1A10'
            """, ("correo", CorreoAlta), ("razon", razonSocial), ("cif", cifAlta), ("domicilio", domicilio)));
    }
}
