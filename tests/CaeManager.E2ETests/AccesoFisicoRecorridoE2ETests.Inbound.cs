using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace CaeManager.E2ETests;

public partial class AccesoFisicoRecorridoE2ETests
{
    private const string CentroHuesca = "Almacén regulador Huesca";
    private const string Marina = "Marina Bielsa Cortés";
    private const string Javier = "Javier Lasheras Pina";
    private const string Altura = "Trabajos en altura";
    private const string SeguridadSocial = "Certificado de estar al corriente con la Seguridad Social";

    [Fact]
    public async Task Sin_consentimiento_Ribera_asigna_y_guarda_el_PDF_pero_el_Tenant_TCE_no_recibe_la_asignacion()
    {
        const string trabajador = "Rubén Escartín Mur";
        const string aviso = "Los documentos que subes para este contrato se guardan en tu organización. Ahora mismo no se entregan ni se validan.";
        await using var contextoRibera = await fixture.Browser.NewContextAsync();
        var ribera = await EntrarComoRiberaAsync(contextoRibera);
        await AbrirAsync(ribera, "mis-contratos-acceso");
        var pendiente = ribera.Locator("tr[data-contrato][data-estado=PendienteDeAceptar]");
        await Expect(pendiente).ToContainTextAsync(CentroZaragoza, new() { Timeout = EsperaMs });
        var contrato = await pendiente.GetAttributeAsync("data-contrato") ?? throw new InvalidOperationException("Falta el contrato de Ribera.");
        await fixture.EjecutarSqlAsync("""
            UPDATE "ContratosAcceso" SET "PropiaActividad" = 'Si'
             WHERE "Id" = CAST(@contrato AS uuid) AND "Estado" = 'PendienteDeConfirmar' AND "PropiaActividad" = 'NoLoSe'
            """, "contrato", contrato);
        await ribera.Locator("tr.mc-grupo").GetByRole(AriaRole.Button, new() { Name = "Confirmar al Cliente y aceptar sus contratos pendientes", Exact = true }).ClickAsync();
        await ribera.GetByRole(AriaRole.Button, new() { Name = "Confirmar y aceptar", Exact = true }).ClickAsync();
        await ribera.Locator($"tr[data-contrato='{contrato}'][data-estado=Activo] [data-enlace-contrato]").ClickAsync();

        await ribera.GetByRole(AriaRole.Button, new() { Name = "Asignar Trabajadores" }).ClickAsync();
        var dialogo = ribera.GetByRole(AriaRole.Dialog);
        await Expect(dialogo).ToContainTextAsync(aviso);
        await Expect(dialogo).Not.ToContainTextAsync("confirma o rechaza la asignación.");
        await dialogo.GetByRole(AriaRole.Checkbox, new() { Name = $"Seleccionar a {trabajador}" }).CheckAsync();
        await BotonDelDialogo(ribera, "Asignar 1 Trabajador").ClickAsync();
        await Expect(ribera.GetByRole(AriaRole.Row, new() { Name = trabajador })).ToContainTextAsync("Pendiente de confirmar", new() { Timeout = EsperaMs });

        await AbrirAsync(ribera, "requerimientos");
        // Al guardar sin consentimiento la fila sale de «Por gestionar»; en «Todos» se sigue viendo.
        await Ayudas.VerTodosLosRequerimientosAsync(ribera);
        var fila = ribera.GetByRole(AriaRole.Row, new() { Name = trabajador })
            .Filter(new() { Has = ribera.GetByRole(AriaRole.Button, new() { Name = "Formación PRL del puesto", Exact = true }) });
        await fila.GetByRole(AriaRole.Button, new() { NameRegex = new Regex("^Gestionar ") }).ClickAsync();
        var gestion = ribera.Locator(".sub-gestion");
        await Expect(gestion).ToContainTextAsync(aviso);
        var hoy = Ayudas.HoyDeNegocio();
        await SubirPdfAsync(ribera, "formacion.pdf", hoy.AddDays(-1), hoy.AddMonths(6));
        await Expect(gestion.Locator(".sub-hecho")).ToContainTextAsync(aviso);
        await Expect(gestion).Not.ToContainTextAsync("Pendiente de validar");
        await ribera.Locator("[data-volver-requerimientos]").ClickAsync();
        // Al volver a la ruta de la lista la pantalla se crea de nuevo en «Por gestionar»: se abre otra vez para no pulsar «Todos»
        // en la que está a punto de sustituirse.
        await AbrirAsync(ribera, "requerimientos");
        await Ayudas.VerTodosLosRequerimientosAsync(ribera);
        await Expect(fila).ToContainTextAsync("Guardado", new() { Timeout = EsperaMs });

        await using var contextoGestora = await fixture.Browser.NewContextAsync();
        var gestora = await EntrarAsync(contextoGestora, EmailGestoraTce);
        await AbrirTrabajadoresAsync(gestora, contrato);
        await Expect(gestora.Locator("[data-pieza=asignaciones]")).ToContainTextAsync("No hay asignaciones que mostrar", new() { Timeout = EsperaMs });
    }

    [Fact]
    public async Task Del_alta_del_contrato_al_acceso_con_el_mismo_carne_antes_y_despues_de_renovar_la_documentacion()
    {
        // Decide documentos: sin lector de PDF el visor no los pide, y sin recibirlos no se puede decidir.
        await using var navegadorConLector = await fixture.LanzarChromiumConLectorDePdfAsync();
        await using var contextoGestora = await navegadorConLector.NewContextAsync();
        await using var contextoMoncayo = await fixture.Browser.NewContextAsync(new() { AcceptDownloads = true });
        var gestora = await EntrarAsync(contextoGestora, EmailGestoraTce);
        var moncayo = await EntrarAsync(contextoMoncayo, EmailUsuarioMoncayo);

        // 1 y 2. La Empresa contraparte ya existe. Moncayo ya confirmó al Tenant TCE y el alta nace Activa.
        var (contrato, centro) = await CrearYVincularAsync(gestora);
        await AbrirContratoPropioAsync(moncayo, contrato);
        await ComprobarAislamientoAsync(contrato);

        // 3. InboundDemoSeeder.LecturaAsync ya otorga el consentimiento del Administrador propio de Moncayo: su primer
        // acceso no ofrece la autorización única. La concede desde la ventana RecorridoDemoValidaCompletoE2ETests.cs.
        // 4. Huesca no tiene plantilla de Centro en la siembra. Se exige un documento GeneralTec sin tolerancia.
        await PublicarYAcusarAsync(gestora, moncayo, CentroHuesca, "Riesgos de las cubiertas de Huesca", "Información de riesgos");
        await ExigirTrabajosEnAlturaAsync(gestora);

        // 5 y 6. Javier sigue pendiente en este contrato durante todo el recorrido.
        await AsignarYConfirmarAsync(moncayo, gestora, contrato);

        // 7 y 8. Los dos originales de Empresa con PDF ya están en Moncayo. Sus evidencias de Zaragoza
        // no valen para este contrato. La Gestora CAE tiene que validar los tres documentos en Huesca.
        var hoy = Ayudas.HoyDeNegocio();
        await PresentarAsync(moncayo, hoy.AddDays(-30), hoy.AddMonths(3), "Pendiente de subir");
        await ValidarAsync(gestora, moncayo, hoy.AddMonths(3), SeguroResponsabilidadCivil, SeguridadSocial, Altura);

        // 9 y 10. Se comprueban por separado la aptitud y la emisión.
        await ComprobarAptitudAsync(gestora, centro, apta: true);
        var token = await EmitirYDescargarAsync(gestora, moncayo, contrato);

        // 11. La cuenta de portería solo trae Zaragoza. El Administrador propio del Tenant TCE
        // añade Huesca desde la gestión de cuentas sin quitarle Zaragoza.
        await using var contextoTce = await fixture.Browser.NewContextAsync();
        var administracion = await EntrarAsync(contextoTce, "admin.deltasur.inbound@caemanager.local");
        var usuario = await fixture.LeerValorSqlAsync(
            """SELECT "Id"::text FROM "AspNetUsers" WHERE "NormalizedEmail" = upper(@correo)""", ("correo", EmailPorteriaTce));
        await CambiarHuescaEnPorteriaAsync(administracion, usuario, asignar: true);
        try
        {
            await ComprobarAccesoYRenovacionAsync(gestora, moncayo, contrato, centro, token, hoy);
        }
        finally
        {
            await CambiarHuescaEnPorteriaAsync(administracion, usuario, asignar: false);
        }
    }

    private async Task ComprobarAccesoYRenovacionAsync(
        IPage gestora, IPage moncayo, string contrato, string centro, string token, DateOnly hoy)
    {
        await using var contextoPorteria = await fixture.Browser.NewContextAsync();
        var porteria = await EntrarAsync(contextoPorteria, EmailPorteriaTce);
        await ComprobarVerdeAsync(porteria, centro, token);

        // 12. Se simula el paso del tiempo en el original y en la única copia de este contrato.
        await VencerDocumentoDeMarinaAsync(contrato, hoy.AddDays(-3));
        await ComprobarAptitudAsync(gestora, centro, apta: false);
        var rojo = await LeerEnPorteriaAsync(porteria, centro, token);
        await Expect(rojo).ToHaveAttributeAsync("data-estado", "rojo", new() { Timeout = EsperaMs });
        var motivo = rojo.Locator("[data-pieza=porteria-pendientes] [data-pendiente=requisito]");
        await Expect(motivo).ToContainTextAsync(Altura, new() { Timeout = EsperaMs });
        await Expect(motivo).ToContainTextAsync("Vencido", new() { Timeout = EsperaMs });
        await Expect(porteria.Locator("[data-accion=registrar-entrada]")).ToHaveCountAsync(0);

        // 13. Sin un original válido hoy, Subir crea otro Documento. Se comprueba la recuperación
        // de la aptitud con el QR inicial. Esta vía no enlaza el nuevo Documento con el vencido.
        await PresentarAsync(moncayo, hoy, hoy.AddMonths(6), "Vencido");
        await ValidarAsync(gestora, moncayo, hoy.AddMonths(6), Altura);
        await ComprobarAptitudAsync(gestora, centro, apta: true);
        await ComprobarVerdeAsync(porteria, centro, token);
    }

    private async Task<IPage> EntrarAsync(IBrowserContext contexto, string correo)
    {
        var pagina = await contexto.NewPageAsync();
        await Ayudas.IniciarSesionAsync(pagina, fixture.BaseUrl, correo, Ayudas.ContrasenaUsuariosPrueba);
        return pagina;
    }

    /// <summary>
    /// Ribera no tiene autorización única ni respuesta guardada: la primera vez que entra se le ofrece, y continúa sin autorizar.
    /// La respuesta se guarda una sola vez, así que se pregunta a la base si otro recorrido ya la dio.
    /// </summary>
    private async Task<IPage> EntrarComoRiberaAsync(IBrowserContext contexto)
    {
        const string correo = "usuario.ribera.inbound@caemanager.local";
        var respuestas = await fixture.LeerValorSqlAsync(
            """
            SELECT count(*) FROM "ContinuacionesSinAutorizacion" r JOIN "AspNetUsers" u ON u."TenantId" = r."TenantId"
             WHERE u."NormalizedEmail" = upper(@correo)
            """, ("correo", correo));
        var ribera = await EntrarAsync(contexto, correo);
        if (respuestas == "0")
            await ContinuarSinAutorizarAsync(ribera);
        return ribera;
    }

    private static ILocator VentanaAutorizacionUnica(IPage tec) =>
        tec.GetByRole(AriaRole.Dialog, new() { Name = "Autorización única", Exact = true });

    private static async Task ContinuarSinAutorizarAsync(IPage tec)
    {
        await Expect(VentanaAutorizacionUnica(tec)).ToBeVisibleAsync(new() { Timeout = EsperaMs });
        await BotonDelDialogo(tec, "Continuar sin autorizar").ClickAsync();
        await EsperarYCerrarAvisoAsync(
            tec, "Has continuado sin autorizar. Puedes dar permiso cuando quieras en «Quién lee mis documentos».");
    }

    private async Task AbrirAsync(IPage pagina, string ruta)
    {
        await pagina.GotoAsync($"{fixture.BaseUrl}/inbound/{ruta}");

        // Sin prerender, el contenedor aparece al conectar el circuito. La cabecera y los filtros pueden
        // aparecer antes de acabar la carga inicial. Cada paso espera después sus propios datos.
        var contenido = ruta.StartsWith("control-acceso/asignar/", StringComparison.Ordinal)
            ? pagina.GetByRole(AriaRole.Dialog)
            : pagina.Locator("#contenido-principal .contenedor-pagina:not(:has(> .esqueleto-lista))");
        await contenido.WaitForAsync(new() { Timeout = EsperaMs });
    }

    private static ILocator BotonDelDialogo(IPage pagina, string nombre) =>
        pagina.GetByRole(AriaRole.Dialog).GetByRole(AriaRole.Button, new() { Name = nombre, Exact = true });

    private async Task<(string Contrato, string Centro)> CrearYVincularAsync(IPage gestora)
    {
        const string notas = "Inspección de cubiertas en Huesca";
        await AbrirAsync(gestora, "contratos");
        var alta = await AltaContratoE2E.AbrirAsync(gestora);
        await AltaContratoE2E.ElegirEmpresaAsync(alta, EmpresaContratista);
        await AltaContratoE2E.RellenarContactoAsync(alta, "Ana Montes", EmailUsuarioMoncayo);
        await AltaContratoE2E.ContinuarAlContratoAsync(alta);
        var hoy = Ayudas.HoyDeNegocio();
        var centro = await AltaContratoE2E.TerminarAsync(alta, CentroHuesca, hoy, hoy.AddMonths(6), notas: notas);

        // El contrato anterior de Moncayo en Huesca está finalizado.
        var fila = AltaContratoE2E.Filas(gestora, EmpresaContratista, CentroHuesca, "Activo");
        var id = await AltaContratoE2E.IdAsync(fila);
        await AltaContratoE2E.AbrirFichaAsync(fila);
        await Expect(gestora.Locator("[data-pieza=notas-contrato]")).ToHaveTextAsync(notas, new() { Timeout = EsperaMs });
        await gestora.GetByRole(AriaRole.Button, new() { Name = "Vincular contrato" }).ClickAsync();
        await Expect(gestora.Locator("[data-pieza=dialogo-vincular][data-fase=Atajo]")).ToContainTextAsync(EmpresaContratista, new() { Timeout = EsperaMs });
        await BotonDelDialogo(gestora, "Vincular contrato").ClickAsync();
        await Expect(gestora.Locator("[data-pieza=vinculo-contrato]")).ToContainTextAsync("Vinculado", new() { Timeout = EsperaMs });
        return (id, centro);
    }

    private async Task AbrirContratoPropioAsync(IPage moncayo, string contrato)
    {
        await AbrirAsync(moncayo, "mis-contratos-acceso");
        await Expect(moncayo.Locator("tr[data-cliente]")).ToContainTextAsync("Confirmado", new() { Timeout = EsperaMs });
        var propio = moncayo.Locator($"tr[data-contrato='{contrato}']");
        await Expect(propio).ToContainTextAsync("Activo", new() { Timeout = EsperaMs });
        await Expect(propio).ToContainTextAsync(CentroHuesca, new() { Timeout = EsperaMs });
        await propio.Locator("[data-enlace-contrato]").ClickAsync();
        await Expect(moncayo.GetByRole(AriaRole.Button, new() { Name = "Asignar Trabajadores" })).ToBeEnabledAsync(new() { Timeout = EsperaMs });
    }

    private async Task ComprobarAislamientoAsync(string contrato)
    {
        await using var contexto = await fixture.Browser.NewContextAsync();
        var ribera = await EntrarComoRiberaAsync(contexto);
        await AbrirAsync(ribera, "mis-contratos-acceso");
        await Expect(ribera.Locator("tr[data-contrato][data-estado=Suspendido]")).ToContainTextAsync(CentroHuesca, new() { Timeout = EsperaMs });
        await Expect(ribera.Locator($"tr[data-contrato='{contrato}']")).ToHaveCountAsync(0);
        await AbrirAsync(ribera, $"mis-contratos-acceso/{contrato}");
        await Expect(ribera.GetByRole(AriaRole.Heading, new() { Name = "No encontramos este contrato de acceso entre los tuyos" }))
            .ToBeVisibleAsync();
    }

    private async Task PublicarYAcusarAsync(IPage gestora, IPage moncayo, string centro, string titulo, string tipo)
    {
        await AbrirAsync(gestora, "informacion-centro");
        await gestora.GetByRole(AriaRole.Button, new() { Name = "Añadir documento", Exact = true }).ClickAsync();
        var alta = gestora.GetByRole(AriaRole.Dialog);
        await alta.GetByLabel("Centro", new() { Exact = true }).SelectOptionAsync(new SelectOptionValue { Label = centro });
        await alta.GetByLabel("Título *").FillAsync(titulo);
        await alta.GetByLabel("Tipo *").SelectOptionAsync(new SelectOptionValue { Label = tipo });
        await alta.GetByRole(AriaRole.Radio, new() { Name = "Firmado", Exact = true }).CheckAsync();
        var pdf = PdfDemo("informacion.pdf", $"{titulo} · {centro}");
        await alta.GetByLabel("Subir documento PDF").SetInputFilesAsync(pdf);
        await Expect(alta).ToContainTextAsync(pdf.Name, new() { Timeout = EsperaMs });
        await BotonDelDialogo(gestora, "Añadir documento").ClickAsync();
        var detalle = gestora.GetByRole(AriaRole.Complementary, new() { Name = "Detalle del documento", Exact = true });
        await Expect(detalle.GetByRole(AriaRole.Heading, new() { Name = titulo, Exact = true })).ToBeVisibleAsync(new() { Timeout = EsperaMs });
        await Expect(detalle).ToContainTextAsync(centro);
        var acuses = detalle.Locator(".icn-it");
        var empresa = Regex.Escape(EmpresaContratista);
        await ComprobarAcuseAsync(acuses.Locator(".icn-it-t"), new Regex($@"^\s*{empresa}\s*Sin firmar\s*$"));

        await AbrirAsync(moncayo, "informacion-centro-tec");
        await moncayo.GetByRole(AriaRole.Tab, new() { Name = $"{tipo} · versión 1" }).ClickAsync();
        var documento = moncayo.GetByRole(AriaRole.Region, new() { Name = titulo, Exact = true });
        await Expect(documento).ToContainTextAsync(centro, new() { Timeout = EsperaMs });
        await Expect(documento).ToContainTextAsync("Pendiente de firmar");
        await ComprobarPdfAsync(moncayo, documento.GetByRole(AriaRole.Button, new() { Name = "Descargar" }), pdf.Buffer);
        await documento.GetByLabel("Nombre de quien firma").FillAsync("Ana Montes");
        await documento.GetByLabel("Cargo").FillAsync("Gerente");
        await documento.GetByRole(AriaRole.Checkbox, new() { Name = "He leído y recibido la información" }).CheckAsync();
        var firmar = documento.GetByRole(AriaRole.Button, new() { Name = "Firmar información" });
        await firmar.ClickAsync();
        await Expect(documento).ToContainTextAsync("por Ana Montes, Gerente", new() { Timeout = EsperaMs });
        await Expect(firmar).ToHaveCountAsync(0);

        await AbrirAsync(gestora, "informacion-centro");
        await gestora.GetByRole(AriaRole.Button, new() { Name = titulo, Exact = true }).ClickAsync();
        await Expect(detalle.GetByRole(AriaRole.Heading, new() { Name = titulo, Exact = true })).ToBeVisibleAsync(new() { Timeout = EsperaMs });
        await Expect(detalle).ToContainTextAsync(centro);
        var firmado = new Regex($@"^\s*{empresa}\s*Firmado \d{{2}}/\d{{2}}/\d{{4}}\s*Firmó Ana Montes, Gerente ·");
        await ComprobarAcuseAsync(acuses, firmado);

        async Task ComprobarAcuseAsync(ILocator entradas, Regex esperado)
        {
            await Expect(entradas).ToContainTextAsync(new[] { esperado }, new() { Timeout = EsperaMs });
            Assert.Single(await entradas.Locator(".icn-trunc").AllTextContentsAsync(), nombre => nombre == EmpresaContratista);
        }
    }

    private async Task ExigirTrabajosEnAlturaAsync(IPage gestora)
    {
        await AbrirAsync(gestora, "plantillas");
        await gestora.Locator(".cabecera-listado-primaria").GetByRole(AriaRole.Button, new() { Name = "Añadir" }).ClickAsync();
        var alta = gestora.GetByRole(AriaRole.Dialog);
        await alta.GetByRole(AriaRole.Radio, new() { Name = "Centro", Exact = true }).CheckAsync();
        await alta.Locator("select").SelectOptionAsync(new SelectOptionValue { Label = CentroHuesca });
        await BotonDelDialogo(gestora, "Añadir").ClickAsync();
        await Expect(gestora.Locator("tr[data-plantilla].pl-seleccionada")).ToContainTextAsync(CentroHuesca, new() { Timeout = EsperaMs });
        await gestora.Locator("a[href$='/requisitos?anadir=true']").ClickAsync();
        await alta.Locator("#cfg-elegir").ClickAsync();
        await alta.Locator("#cfg-busca").FillAsync(Altura);
        await alta.GetByRole(AriaRole.Option, new() { Name = Altura }).ClickAsync();
        await BotonDelDialogo(gestora, "Guardar").ClickAsync();
        await Expect(gestora.Locator("tr[data-requisito]")).ToContainTextAsync(Altura, new() { Timeout = EsperaMs });
    }

    private async Task AsignarYConfirmarAsync(IPage moncayo, IPage gestora, string contrato)
    {
        await AbrirAsync(moncayo, $"mis-contratos-acceso/{contrato}");
        await moncayo.GetByRole(AriaRole.Button, new() { Name = "Asignar Trabajadores" }).ClickAsync();
        var alta = moncayo.GetByRole(AriaRole.Dialog);
        await Expect(alta).ToContainTextAsync("confirma o rechaza la asignación.");
        await Expect(alta).Not.ToContainTextAsync("se aportan solos");
        await Expect(alta).Not.ToContainTextAsync("se guardan en tu organización");
        await alta.GetByRole(AriaRole.Checkbox, new() { Name = $"Seleccionar a {Marina}" }).CheckAsync();
        await alta.GetByRole(AriaRole.Checkbox, new() { Name = $"Seleccionar a {Javier}" }).CheckAsync();
        await BotonDelDialogo(moncayo, "Asignar 2 Trabajadores").ClickAsync();
        await Expect(moncayo.GetByRole(AriaRole.Row, new() { Name = Marina })).ToContainTextAsync("Pendiente de confirmar", new() { Timeout = EsperaMs });
        await Expect(moncayo.GetByRole(AriaRole.Row, new() { Name = Javier })).ToContainTextAsync("Pendiente de confirmar", new() { Timeout = EsperaMs });

        await AbrirTrabajadoresAsync(gestora, contrato);
        var fila = gestora.GetByRole(AriaRole.Row, new() { Name = Marina });
        await Expect(fila).ToContainTextAsync("Pendiente de confirmar", new() { Timeout = EsperaMs });
        await Expect(gestora.GetByRole(AriaRole.Heading, new() { Name = "Todavía no hay Trabajadores a los que emitir credencial" }))
            .ToBeVisibleAsync();
        await fila.GetByRole(AriaRole.Button, new() { Name = $"Confirmar asignación de {Marina}" }).ClickAsync();
        await Expect(fila.Locator(".asig-confirmada")).ToHaveTextAsync("Confirmada", new() { Timeout = EsperaMs });
        await Expect(gestora.GetByRole(AriaRole.Row, new() { Name = Javier })).ToContainTextAsync("Pendiente de confirmar", new() { Timeout = EsperaMs });
    }

    private async Task AbrirTrabajadoresAsync(IPage gestora, string contrato)
    {
        await AbrirAsync(gestora, $"contratos/{contrato}");
        await Expect(gestora.GetByRole(AriaRole.Tab, new() { Name = "Trabajadores" }))
            .ToHaveAttributeAsync("aria-selected", "true", new() { Timeout = EsperaMs });
    }

    private async Task<ILocator> RequerimientoDeMarinaAsync(IPage moncayo)
    {
        await AbrirAsync(moncayo, "requerimientos");
        await Ayudas.VerTodosLosRequerimientosAsync(moncayo);
        var fila = moncayo.GetByRole(AriaRole.Row, new() { Name = Marina })
            .Filter(new() { Has = moncayo.GetByRole(AriaRole.Button, new() { Name = Altura, Exact = true }) });
        await Expect(fila).ToContainTextAsync(CentroHuesca, new() { Timeout = EsperaMs });
        return fila;
    }

    private async Task PresentarAsync(IPage moncayo, DateOnly emision, DateOnly vencimiento, string estadoPrevio)
    {
        var fila = await RequerimientoDeMarinaAsync(moncayo);
        await Expect(fila).ToContainTextAsync(estadoPrevio, new() { Timeout = EsperaMs });
        await fila.GetByRole(AriaRole.Button, new() { NameRegex = new Regex("^Gestionar ") }).ClickAsync();
        var subida = moncayo.Locator(".sub-gestion");
        await Expect(subida).ToBeVisibleAsync();
        await Expect(subida).Not.ToContainTextAsync("se guardan en tu organización");
        await SubirPdfAsync(moncayo, "altura.pdf", emision, vencimiento);
        await Expect(subida.Locator(".sub-hecho")).ToContainTextAsync("Pendiente de validar", new() { Timeout = EsperaMs });
        await Expect(subida).Not.ToContainTextAsync("se guardan en tu organización");
    }

    private static async Task SubirPdfAsync(IPage pagina, string archivo, DateOnly emision, DateOnly vencimiento)
    {
        var subida = pagina.Locator(".sub-gestion");
        var pdf = Ayudas.GenerarPdfDePruebaEnDisco(archivo);
        try
        {
            await subida.Locator("input[type=file]:not([capture])").SetInputFilesAsync(pdf);
            await subida.GetByLabel("Fecha de emisión").FillAsync(emision.ToString("yyyy-MM-dd"));
            await subida.GetByLabel("Fecha de vencimiento").FillAsync(vencimiento.ToString("yyyy-MM-dd"));
            await subida.GetByRole(AriaRole.Button, new() { Name = "Subir documento", Exact = true }).ClickAsync();
            var resultado = subida.Locator(".sub-hecho");
            await Expect(resultado).ToContainTextAsync("Documento subido", new() { Timeout = EsperaMs });
        }
        finally
        {
            File.Delete(pdf);
        }
    }

    private async Task ValidarAsync(IPage gestora, IPage moncayo, DateOnly vencimientoAltura, params string[] tipos)
    {
        var aviso = gestora.Locator(".avd-mensaje");
        foreach (var tipo in tipos)
        {
            await AbrirDocumentoAsync(gestora, CentroHuesca, tipo, tipo == Altura ? Marina : EmpresaContratista);
            await Ayudas.ConfirmarLecturaDelOriginalAsync(gestora);
            await gestora.GetByRole(AriaRole.Button, new() { Name = "Validar documento", Exact = true }).ClickAsync();
            await BotonDelDialogo(gestora, "Validar documento").ClickAsync();
            await Expect(aviso).ToContainTextAsync("Decisión registrada.", new() { Timeout = EsperaMs });
        }

        // Al vencer el último Deshacer ya vencieron los anteriores. La siguiente lectura de la cola
        // materializa los veredictos. Su efecto se comprueba después en Aptos hoy y en portería.
        await Expect(aviso).ToBeHiddenAsync(new() { Timeout = EsperaMs });
        await AbrirAsync(gestora, "validacion");
        await Expect(Ayudas.DesplegableAgrupar(gestora))
            .ToBeVisibleAsync(new() { Timeout = EsperaMs });
        var aceptado = await RequerimientoDeMarinaAsync(moncayo);
        await Expect(aceptado).ToContainTextAsync("Validado", new() { Timeout = EsperaMs });
        await Expect(aceptado.Locator("td[data-celda=vence]")).ToContainTextAsync($"{vencimientoAltura.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture)}", new() { Timeout = EsperaMs });
    }

    private Task ComprobarAptitudAsync(IPage gestora, string centro, bool apta) =>
        ComprobarAptitudAsync(gestora, centro, Marina, EmpresaContratista, apta ? null : Altura);

    /// <param name="bloqueo">El requisito que impide la entrada, o null si puede entrar.</param>
    private async Task ComprobarAptitudAsync(IPage gestora, string centro, string trabajador, string empresa, string? bloqueo)
    {
        await AbrirAsync(gestora, $"centros/{centro}");
        var fila = gestora.Locator("[data-pieza=aptos-hoy]").GetByRole(AriaRole.Row, new() { Name = trabajador });
        await Expect(fila).ToContainTextAsync(empresa, new() { Timeout = EsperaMs });
        await Expect(fila).ToContainTextAsync(bloqueo is null ? "Puede entrar hoy" : "No puede entrar hoy", new() { Timeout = EsperaMs });
        await Expect(fila).ToContainTextAsync(bloqueo ?? "Sin requisitos que impidan la entrada", new() { Timeout = EsperaMs });
    }

    private async Task<string> EmitirYDescargarAsync(IPage gestora, IPage moncayo, string contrato)
    {
        await AbrirTrabajadoresAsync(gestora, contrato);
        var panel = gestora.Locator("[data-pieza=credenciales-contrato]");
        var fila = panel.GetByRole(AriaRole.Row, new() { Name = Marina });
        await Expect(fila.Locator("[data-pieza=estado-credencial]")).ToContainTextAsync("Sin emitir", new() { Timeout = EsperaMs });
        await Expect(gestora.Locator("[data-pieza=asignaciones]").GetByRole(AriaRole.Row, new() { Name = Javier }))
            .ToContainTextAsync("Pendiente de confirmar");
        await Expect(panel.GetByRole(AriaRole.Row, new() { Name = Javier })).ToHaveCountAsync(0);
        await fila.GetByRole(AriaRole.Button, new() { Name = "Emitir credencial" }).ClickAsync();
        await BotonDelDialogo(gestora, "Emitir credencial").ClickAsync();
        await Expect(gestora.Locator("[data-pieza=credencial-emitida]")).ToContainTextAsync(Marina, new() { Timeout = EsperaMs });

        await AbrirAsync(moncayo, "credenciales");
        var carne = moncayo.GetByRole(AriaRole.Row, new() { Name = Marina });
        await Expect(carne).ToContainTextAsync(CentroHuesca, new() { Timeout = EsperaMs });
        await Expect(moncayo.GetByRole(AriaRole.Row, new() { Name = Javier })).ToHaveCountAsync(0);
        return await LeerQrAsync(moncayo, carne);
    }

    private async Task CambiarHuescaEnPorteriaAsync(IPage administracion, string usuario, bool asignar)
    {
        await AbrirAsync(administracion, $"control-acceso/asignar/{usuario}");
        await Expect(administracion.GetByRole(AriaRole.Checkbox, new() { Name = CentroZaragoza })).ToBeCheckedAsync(new() { Timeout = EsperaMs });
        await administracion.GetByRole(AriaRole.Checkbox, new() { Name = CentroHuesca }).SetCheckedAsync(asignar);
        await BotonDelDialogo(administracion, "Guardar").ClickAsync();
        await Expect(administracion).ToHaveURLAsync($"{fixture.BaseUrl}/usuarios", new() { Timeout = EsperaMs });
    }

    private async Task ComprobarVerdeAsync(IPage porteria, string centro, string token)
    {
        var resultado = await LeerEnPorteriaAsync(porteria, centro, token);
        await Expect(resultado).ToHaveAttributeAsync("data-estado", "verde", new() { Timeout = EsperaMs });
        await Expect(resultado.Locator("[data-dato=nombre]")).ToHaveTextAsync(Marina, new() { Timeout = EsperaMs });
        await Expect(resultado.Locator("[data-dato=empresa]")).ToContainTextAsync(EmpresaContratista, new() { Timeout = EsperaMs });
        await Expect(porteria.Locator("[data-accion=registrar-entrada]")).ToBeEnabledAsync(new() { Timeout = EsperaMs });
    }

    private async Task VencerDocumentoDeMarinaAsync(string contrato, DateOnly fecha)
    {
        // La fixture propietaria simula el tiempo, sin tocar las evidencias de Zaragoza ni otros
        // originales. Las dos fechas cambian en una sola sentencia. Solo Marina tiene evidencia
        // de Trabajador en el contrato nuevo y solo se ha validado la de trabajos en altura.
        var columnas = await fixture.LeerValorSqlAsync(
            """
            SELECT count(*) FROM information_schema.columns
             WHERE table_schema = current_schema() AND column_name = 'FechaVencimiento'
               AND table_name IN ('Documentos', 'EvidenciasInbound') AND data_type = 'date'
            """);
        Assert.Equal("2", columnas);
        var filas = await fixture.EjecutarSqlAsync(
            """
            WITH vencida AS (
                UPDATE "EvidenciasInbound" e SET "FechaVencimiento" = CAST(@fecha AS date)
                 WHERE e."ContratoAccesoId" = CAST(@contrato AS uuid)
                   AND e."TrabajadorOrigenId" IS NOT NULL AND e."SujetoNombre" = @nombre
                   AND e."TipoDocumentoId" IN (SELECT "Id" FROM "TiposDocumento" WHERE "Nombre" = @tipo)
                RETURNING e."TenantOrigenId", e."DocumentoOrigenId", e."TrabajadorOrigenId"
            )
            UPDATE "Documentos" d SET "FechaVencimiento" = CAST(@fecha AS date)
              FROM vencida v
             WHERE d."TenantId" = v."TenantOrigenId" AND d."Id" = v."DocumentoOrigenId"
               AND d."TrabajadorId" = v."TrabajadorOrigenId"
            """,
            ("fecha", fecha.ToString("yyyy-MM-dd")), ("contrato", contrato), ("nombre", Marina), ("tipo", Altura));
        Assert.Equal(1, filas);
    }
}
