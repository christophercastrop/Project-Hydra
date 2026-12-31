using System.Text.RegularExpressions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace CaeManager.E2ETests;

/// <summary>
/// Instancia propia con la siembra del control de acceso físico de Inbound (plan de control de acceso físico, AF-09): el Tenant
/// TCE «Logística Delta Sur», los Tenants TEC de sus Empresas contratistas, la portería del Centro de Zaragoza y la credencial
/// emitida del primer Trabajador de Montajes Moncayo, con las evidencias de sus cuatro requisitos que bloquean (ver
/// AccesoFisicoDemoSeeder). En su colección: el recorrido registra entradas y hace vencer una evidencia, y el resto de la suite no
/// debe ver cuatro Tenants más en ningún selector.
/// </summary>
[CollectionDefinition("AppCollectionAccesoFisico")]
public class AppCollectionAccesoFisico : ICollectionFixture<WebAppFixtureAccesoFisico>;

public sealed class WebAppFixtureAccesoFisico : WebAppFixture, IAsyncLifetime
{
    // La emergencia retira todas las claves de firma. Nunca compartir el llavero con otra colección.
    private readonly DirectoryInfo _claves = Directory.CreateTempSubdirectory("talveg-acceso-fisico-");
    private bool _actoFundacionalCompletado;

    // Los recorridos de esta colección se ejecutan en serie. El primero debe poder realizar el acto
    // en la base recién sembrada. Solo después de comprobarlo podemos aceptar que ya esté consumido.
    internal async Task ComprobarActoFundacionalAsync(IPage pagina)
    {
        await Ayudas.NavegarYEsperarAsync(pagina, $"{BaseUrl}/configuracion/plataforma");
        var iniciar = pagina.GetByRole(AriaRole.Button, new() { Name = "Inicializar administración global", Exact = true });
        if (!_actoFundacionalCompletado)
        {
            await iniciar.ClickAsync();
            var confirmacion = pagina.GetByRole(AriaRole.Dialog, new() { Name = "Confirmar el acto fundacional" });
            await confirmacion.GetByLabel("Entiendo que este paso se ejecuta una sola vez y no vuelve a estar disponible.").CheckAsync();
            await confirmacion.GetByRole(AriaRole.Button, new() { Name = "Sí, inicializar", Exact = true }).ClickAsync();
        }

        await Expect(pagina.GetByRole(AriaRole.Heading, new() { Name = "No hay nada que inicializar aquí", Exact = true }))
            .ToBeVisibleAsync(new() { Timeout = 30_000 });
        await Expect(iniciar).ToHaveCountAsync(0);
        _actoFundacionalCompletado = true;
    }

    /// <summary>
    /// La clave del segundo factor del segundo Actor de Plataforma TALVEG. El acto fundacional solo se puede hacer una vez por
    /// base de datos: lo hace el primer recorrido que lo necesita, y los demás entran con esta misma cuenta.
    /// </summary>
    public string? ClaveSegundoActor { get; set; }

    public string BuzonAlta { get; } = Path.Combine(Path.GetTempPath(), $"alta-tec-{Guid.NewGuid():N}");

    protected override IReadOnlyDictionary<string, string> VariablesDeEntornoAdicionales() =>
        new Dictionary<string, string>
        {
            ["DataProtection__RutaClaves"] = _claves.FullName,
            ["DatosPrueba__Inbound__Activo"] = "true",
            ["DatosPrueba__Inbound__AccesoFisico"] = "true",
            ["Inbound__Validacion__Habilitado"] = "true",
            ["Inbound__AutorizacionUnica__Habilitada"] = "true",
            ["AltaAutonoma__Habilitada"] = "true",
            ["AltaAutonoma__DirectorioCorreoDesarrollo"] = BuzonAlta,
            ["Inbound__InvitacionAltaTec__Habilitada"] = "true",
            ["Smtp__UrlBasePublica"] = BaseUrl,
            ["EnvioCorreo__Modo"] = "Cerrado",
        };

    async Task IAsyncLifetime.DisposeAsync()
    {
        await base.DisposeAsync();
        _claves.Delete(recursive: true);
    }
}

/// <summary>
/// Primer recorrido E2E del control de acceso físico de Inbound (AF-09), con las cuentas de la siembra y la interfaz real:
/// <list type="number">
/// <item>El Usuario del Tenant TEC descarga el carné de su Trabajador, la portería del Centro lee el código del QR del PDF
/// (como lo haría el lector USB: escribe el código y termina con Intro), ve verde y registra la entrada, y la Gestora CAE del
/// Tenant TCE la ve en la bitácora de ingresos.</item>
/// <item>Tras vencer un documento que el Centro exige (el seguro de responsabilidad civil de la Empresa contratista, que no tiene
/// tolerancia), la misma credencial da rojo en la portería y no ofrece registrar la entrada.</item>
/// </list>
/// El token firmado solo viaja dentro del QR vectorial del PDF: el recorrido lo recupera de ahí (LectorQrDeCarnePdf), sin
/// conocer la clave de firma ni tocar el código de producción. La prueba de Zaragoza restaura el vencimiento del seguro.
/// El recorrido de Teruel retira el Centro de la portería y deja la plantilla con Altura, a Inés Valero Gil, su carné y
/// su visita, y el contrato vinculado y finalizado con sus evidencias validadas. Solo ese recorrido usa esa plantilla y
/// esa Trabajadora. Distingue el contrato por Centro, Empresa contratista y fecha de fin, aunque el alta de Instalaciones
/// Prueba Teruel ya haya creado otro contrato en el mismo Centro con la misma fecha de fin.
/// La búsqueda por CIF y razón social deja en Teruel otro contrato de Montajes Moncayo en estado Finalizado,
/// con fecha de fin cinco meses después del alta.
/// En el recorrido de Teruel, la subida del seguro sustituye el original sembrado que respalda la evidencia de Zaragoza.
/// El certificado original de la Seguridad Social queda vencido y se añade un segundo certificado.
/// En Teruel queda publicada y firmada la instrucción «Normas de acceso».
/// </summary>
[Collection("AppCollectionAccesoFisico")]
public partial class AccesoFisicoRecorridoE2ETests(WebAppFixtureAccesoFisico fixture)
{
    private const string EmailUsuarioMoncayo = "usuario.moncayo.inbound@caemanager.local";
    private const string EmailGestoraTce = "gestora.deltasur.inbound@caemanager.local";
    private const string EmailPorteriaTce = "porteria.deltasur.inbound@caemanager.local";
    private const string Trabajador = "Laura Gimeno Royo";
    private const string EmpresaContratista = "Montajes Moncayo S.L.";
    private const string CentroZaragoza = "Plataforma logística Zaragoza Norte";
    private const string SeguroResponsabilidadCivil = "Seguro de Responsabilidad Civil";
    private const int EsperaMs = 30_000;

    [Fact]
    public async Task El_Tenant_TEC_descarga_el_carne_la_porteria_registra_la_entrada_y_la_Gestora_CAE_la_ve_en_la_bitacora()
    {
        var token = await DescargarCarneYLeerTokenAsync();

        await using var contextoPorteria = await fixture.Browser.NewContextAsync();
        var porteria = await contextoPorteria.NewPageAsync();
        var resultado = await ComprobarEnLaPorteriaAsync(porteria, token);

        await Expect(resultado).ToHaveAttributeAsync("data-estado", "verde");
        await Expect(resultado.Locator("[data-dato=\"nombre\"]")).ToHaveTextAsync(Trabajador);
        await Expect(resultado.Locator("[data-dato=\"empresa\"]")).ToContainTextAsync(EmpresaContratista);

        await porteria.Locator("[data-accion=\"registrar-entrada\"]").ClickAsync();
        await Expect(porteria.Locator("[data-pieza=\"porteria-confirmacion\"]")).ToBeVisibleAsync(new() { Timeout = EsperaMs });

        await using var contextoGestora = await fixture.Browser.NewContextAsync();
        var gestora = await contextoGestora.NewPageAsync();
        await Ayudas.IniciarSesionAsync(gestora, fixture.BaseUrl, EmailGestoraTce, Ayudas.ContrasenaUsuariosPrueba);
        await Ayudas.NavegarYEsperarAsync(gestora, $"{fixture.BaseUrl}/inbound/bitacora");

        // Una fila de la bitácora lleva a la vez el Trabajador, la Empresa y el Centro: se exige en una sola expresión sobre el
        // texto de la fila (sin localizar la fila por su texto), en cualquier orden.
        var filaDelIngreso = new Regex(
            $@"^(?=[\s\S]*{Regex.Escape(Trabajador)})(?=[\s\S]*{Regex.Escape(EmpresaContratista)})(?=[\s\S]*{Regex.Escape(CentroZaragoza)})");
        await Expect(gestora.Locator("tr[data-ingreso]")).ToContainTextAsync(new[] { filaDelIngreso }, new() { Timeout = EsperaMs });
    }

    [Fact]
    public async Task Tras_vencer_un_documento_exigido_la_misma_credencial_da_rojo_en_la_porteria()
    {
        var token = await DescargarCarneYLeerTokenAsync();

        // El seguro es de la Empresa contratista y su requisito no admite tolerancia: vencido hace tres días, el Trabajador deja de estar
        // acreditado. La interfaz no puede fabricar este estado (el rol de la aplicación no actualiza la fecha de una evidencia),
        // como el paso del tiempo: se pone por SQL con la cadena propietaria de la fixture, y se restaura en el finally.
        // La misma colección también valida el seguro para otro contrato en Huesca.
        const string cambiarVencimiento =
            """
            UPDATE "EvidenciasInbound" SET "FechaVencimiento" = CAST(@fecha AS date)
             WHERE "TipoDocumentoId" IN (SELECT "Id" FROM "TiposDocumento" WHERE "Nombre" = @tipo)
               AND "TrabajadorOrigenId" IS NULL
               AND "ContratoAccesoId" IN (SELECT "Id" FROM "ContratosAcceso" WHERE "CentroId" IN
                   (SELECT "Id" FROM "Centros" WHERE "Nombre" = @centro))
            """;
        Task<int> CambiarAsync(DateOnly fecha) => fixture.EjecutarSqlAsync(cambiarVencimiento,
            ("tipo", SeguroResponsabilidadCivil), ("centro", CentroZaragoza), ("fecha", fecha.ToString("yyyy-MM-dd")));
        var hoy = Ayudas.HoyDeNegocio();
        var filas = await CambiarAsync(hoy.AddDays(-3));
        Assert.Equal(1, filas);
        try
        {
            await using var contextoPorteria = await fixture.Browser.NewContextAsync();
            var porteria = await contextoPorteria.NewPageAsync();
            var resultado = await ComprobarEnLaPorteriaAsync(porteria, token);

            await Expect(resultado).ToHaveAttributeAsync("data-estado", "rojo");
            await Expect(resultado.Locator("[data-pieza=\"porteria-pendientes\"]")).ToContainTextAsync(SeguroResponsabilidadCivil);
            await Expect(porteria.Locator("[data-accion=\"registrar-entrada\"]")).ToHaveCountAsync(0);
        }
        finally
        {
            Assert.Equal(1, await CambiarAsync(hoy.AddDays(270)));
        }
    }

    /// <summary>
    /// El Usuario del Tenant TEC abre «Credenciales», descarga el carné del Trabajador y se devuelve el código que firma su QR.
    /// Esperas por estado: la fila del carné solo existe cuando la página ya cargó sus datos en el circuito, y la descarga es el
    /// evento del navegador, no un plazo.
    /// </summary>
    private async Task<string> DescargarCarneYLeerTokenAsync()
    {
        await using var contexto = await fixture.Browser.NewContextAsync(new BrowserNewContextOptions { AcceptDownloads = true });
        var page = await contexto.NewPageAsync();
        await Ayudas.IniciarSesionAsync(page, fixture.BaseUrl, EmailUsuarioMoncayo, Ayudas.ContrasenaUsuariosPrueba);
        await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}/inbound/credenciales");

        var fila = page.Locator("tr[data-credencial]").Filter(new() { Has = page.GetByRole(AriaRole.Cell, new() { Name = CentroZaragoza }) });
        await Expect(fila).ToHaveCountAsync(1, new() { Timeout = EsperaMs });
        await Expect(fila).ToContainTextAsync(Trabajador);
        return await LeerQrAsync(page, fila);
    }

    private static async Task<string> LeerQrAsync(IPage page, ILocator fila)
    {
        var descargar = fila.GetByRole(AriaRole.Button);
        await Expect(descargar).ToBeEnabledAsync(new() { Timeout = EsperaMs });

        var descarga = await page.RunAndWaitForDownloadAsync(
            async () => await descargar.ClickAsync(), new PageRunAndWaitForDownloadOptions { Timeout = EsperaMs });
        var ruta = await descarga.PathAsync() ?? throw new InvalidOperationException("La descarga del carné no dejó fichero.");
        return LectorQrDeCarnePdf.LeerToken(await File.ReadAllBytesAsync(ruta));
    }

    /// <summary>
    /// La portería entra con su cuenta, abre el Centro de Zaragoza, escribe el código y lo envía con Intro, como el lector USB, y
    /// se devuelve el cuadro del resultado una vez pintado.
    /// </summary>
    private async Task<ILocator> ComprobarEnLaPorteriaAsync(IPage page, string token)
    {
        await Ayudas.IniciarSesionAsync(page, fixture.BaseUrl, EmailPorteriaTce, Ayudas.ContrasenaUsuariosPrueba);
        var centroId = await fixture.LeerValorSqlAsync(
            """SELECT "Id"::text FROM "Centros" WHERE "Nombre" = @nombre""", ("nombre", CentroZaragoza));
        return await LeerEnPorteriaAsync(page, centroId, token);
    }

    private async Task<ILocator> LeerEnPorteriaAsync(IPage page, string centroId, string token)
    {
        await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}/inbound/porteria/{centroId}");

        // El bloque de lectura solo se pinta cuando la página terminó de cargar en el circuito: con él, el campo ya recibe eventos.
        await Expect(page.Locator("[data-pieza=\"porteria-lectura\"]")).ToBeVisibleAsync(new() { Timeout = EsperaMs });
        var campo = page.Locator("[data-pieza=\"porteria-codigo\"]");
        await campo.FillAsync(token);
        await campo.PressAsync("Enter");

        var resultado = page.Locator("[data-pieza=\"porteria-resultado\"]");
        await Expect(resultado).ToBeVisibleAsync(new() { Timeout = EsperaMs });
        return resultado;
    }
}
