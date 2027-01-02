using System.Text.RegularExpressions;
using Microsoft.Playwright;
using PdfSharp.Pdf.IO;
using static Microsoft.Playwright.Assertions;

namespace CaeManager.E2ETests;

/// <summary>
/// El recorrido completo de la demostración de Valida, por la interfaz y sin datos sembrados de ninguna de las dos organizaciones:
/// Plataforma TALVEG crea el Tenant TCE y el Tenant TEC, contrata Valida para el primero y acredita al segundo; la Empresa
/// contratista da la autorización única en su primer acceso; y el Trabajador pasa de no poder entrar a entrar, salir y conservar el
/// acceso mientras se revisa la renovación de un documento. Los números de paso son los del guion de ensayo.
/// Comparte la base de <see cref="WebAppFixtureAccesoFisico"/>: sus organizaciones, cuentas y documentos llevan identificadores
/// propios, y al terminar, también si falla, cierra la Sesión Privilegiada y revoca las concesiones de Aprovisionamiento, porque otro
/// recorrido espera ser el único que la tiene.
/// </summary>
public partial class AccesoFisicoRecorridoE2ETests
{
    private const string AptitudMedica = "Certificado de aptitud médica";
    private const string EntregaEpi = "Entrega de EPI";

    /// <summary>Las dos organizaciones, su Centro de Trabajo y su Trabajador, sin nada en común con la siembra.</summary>
    private static class Demo
    {
        public const string OrganizacionCliente = "Demo Dársena 07";
        public const string Cliente = "Demo Dársena 07 SL";
        public const string CorreoCliente = "darsena07@caemanager.local";
        public const string OrganizacionContratista = "Demo Travesaño 07";
        public const string Contratista = "Demo Travesaño 07 SL";
        public const string CorreoContratista = "travesano07@caemanager.local";
        public const string Centro = "Nave Ámbar 07";
        public const string Portero = "Puerta Ensayo";
        public const string CorreoPorteria = "puerta07@caemanager.local";
        public const string Trabajador = "Nube Ensayo Uno";
        public static readonly string Dni = Ayudas.GenerarDniValido(88_100_975);
        public static string CifCliente => Ayudas.GenerarCifValido(9_876_501);
        public static string CifContratista => Ayudas.GenerarCifValido(9_876_502);
    }

    [Fact]
    public async Task Del_alta_de_las_dos_organizaciones_al_acceso_que_se_conserva_mientras_se_revisa_la_renovacion_de_un_documento()
    {
        await using var contextoConcedente = await fixture.Browser.NewContextAsync();
        await contextoConcedente.GrantPermissionsAsync(["clipboard-write", "clipboard-read"]);
        await using var contextoBeneficiario = await fixture.Browser.NewContextAsync();
        await using var navegadorConLector = await fixture.LanzarChromiumConLectorDePdfAsync();
        await using var contextoCliente = await navegadorConLector.NewContextAsync();
        await using var contextoContratista = await fixture.Browser.NewContextAsync();
        await using var contextoPorteria = await fixture.Browser.NewContextAsync();
        var paso = "Pasos 1 a 5: crear y activar las dos organizaciones";
        var limpiezas = new List<Func<Task>>();
        await RecorridoInbound.EjecutarAsync(async () =>
        {
            var concedente = await EntrarEnDemoAsync(contextoConcedente, Ayudas.EmailAdministrador, Ayudas.ContrasenaAdministrador);
            var claveSegundoActor = await ObtenerSegundoActorAsync(concedente);
            var cliente = await CrearYActivarOrganizacionAsync(
                concedente, contextoCliente, Demo.OrganizacionCliente, Demo.Cliente, Demo.CifCliente, Demo.CorreoCliente,
                detalle => paso = $"{paso}, {Demo.OrganizacionCliente}. {detalle}");
            var contratista = await CrearYActivarOrganizacionAsync(
                concedente, contextoContratista, Demo.OrganizacionContratista, Demo.Contratista, Demo.CifContratista, Demo.CorreoContratista,
                detalle => paso = $"{paso}, {Demo.OrganizacionContratista}. {detalle}");

            paso = "Paso 6: conceder el Aprovisionamiento de las dos organizaciones";
            var beneficiario = await contextoBeneficiario.NewPageAsync();
            await IniciarSesionSegundoActorAsync(beneficiario, claveSegundoActor);
            limpiezas.Add(() =>
            {
                paso = "Limpieza: cerrar la Sesión Privilegiada";
                return CerrarSesionPrivilegiadaSiSigueAbiertaAsync(beneficiario);
            });
            limpiezas.Add(() =>
            {
                paso = "Limpieza: revocar las concesiones de Aprovisionamiento";
                return RevocarConcesionesVigentesAsync(concedente);
            });
            var delCliente = await ConcederAprovisionamientoAsync(concedente, Demo.OrganizacionCliente);
            var deLaContratista = await ConcederAprovisionamientoAsync(concedente, Demo.OrganizacionContratista);
            await ComprobarConcesionesVigentesAsync(concedente, beneficiario,
                (delCliente, Demo.OrganizacionCliente), (deLaContratista, Demo.OrganizacionContratista));

            paso = "Pasos 7 a 9: contratar Valida para el Cliente empresarial";
            await EnSesionPrivilegiadaAsync(beneficiario, delCliente, Demo.OrganizacionCliente, () => ContratarValidaAsync(beneficiario));

            paso = "Paso 10: acreditar a la Empresa contratista";
            await EnSesionPrivilegiadaAsync(beneficiario, deLaContratista, Demo.OrganizacionContratista,
                () => AcreditarEmpresaContratistaAsync(beneficiario, Demo.OrganizacionContratista, Demo.CifContratista));
            paso = "Paso 10: dar la autorización única en el primer acceso de la Empresa contratista";
            await DarAutorizacionUnicaAsync(contratista);

            paso = "Paso 11: crear el Centro de Trabajo";
            var centro = await CrearCentroPropioAsync(cliente);
            paso = "Pasos 12 y 13: crear la cuenta de portería y asignarle el Centro de Trabajo";
            var porteria = await CrearPorteriaAsync(cliente, contextoPorteria, centro);
            paso = "Antes del paso 14: llegar por el menú a las pantallas del Cliente empresarial";
            await AbrirPorConfiguracionAsync(cliente, "configuracion-contratos", "Contratos de acceso", "contratos");
            await AbrirPorConfiguracionAsync(cliente, "configuracion-centros", "Mis centros", "centros");
            await AbrirPorElMenuAsync(cliente, "Documentos por validar", "validacion");
            await AbrirPorConfiguracionAsync(cliente, "configuracion-requisitos", "Plantillas de requisitos", "plantillas");
            await AbrirPorElMenuAsync(cliente, "Bitácora de ingresos", "bitacora");

            paso = "Pasos 14 y 15: dar de alta y vincular el contrato de acceso";
            var contrato = await CrearEmpresaYContratoAsync(
                cliente, Demo.Contratista, Demo.CifContratista, Demo.CorreoContratista, Demo.Centro);
            await IntentarVincularPorCifAsync(cliente, Demo.CifContratista);
            await EsperarEstadoVisibleAsync(
                cliente.GetByRole(AriaRole.Region, new() { Name = "Vínculo con la Empresa contratista", Exact = true }), "Vinculado");
            await Expect(cliente.Locator("[data-pieza=datos-contrato]")).ToContainTextAsync("Activo", new() { Timeout = EsperaMs });

            paso = "Paso 16: confirmar al Cliente empresarial";
            await ConfirmarClienteAsync(contratista, contrato);
            paso = "Paso 17: comprobar quién lee los documentos";
            await ComprobarLecturaAsync(contratista, Demo.Cliente, Demo.Centro);
            paso = "Después del paso 17: llegar por el menú a las pantallas de la Empresa contratista";
            await AbrirPorElMenuAsync(contratista, "Requerimientos", "requerimientos");
            await AbrirPorElMenuAsync(contratista, "Mis contratos de acceso", "mis-contratos-acceso");
            await AbrirPorElMenuAsync(contratista, "Quién lee mis documentos", "quien-lee");
            await AbrirPorElMenuAsync(contratista, "Carnés de mis trabajadores", "credenciales");
            await AbrirPorElMenuAsync(contratista, "Mis ingresos", "mis-ingresos");

            paso = "Pasos 18 a 20: exigir el certificado de aptitud médica y la entrega de EPI";
            await CrearPlantillaDeCentroAsync(cliente, Demo.Centro, AptitudMedica, EntregaEpi);

            paso = "Pasos 21 a 23: dar de alta, asignar y confirmar al Trabajador";
            await DarDeAltaTrabajadorAsync(contratista, Demo.Contratista, Demo.Dni, "Nube", "Ensayo Uno");
            await AsignarTrabajadorAsync(contratista, cliente, contrato);

            paso = "Después del paso 23, comprobar la operación externa de Valida y su retirada";
            await OperacionExternaInbound.ComprobarAsync(fixture, contrato, Demo.Trabajador, detalle => paso = detalle);

            paso = "Pasos 24 y 25: subir solo el certificado de aptitud médica";
            var hoy = Ayudas.HoyDeNegocio();
            await RequerimientoAsync(contratista, EntregaEpi, "Pendiente de subir");
            var certificado = PdfDemo("01-aptitud-nube.pdf", "Certificado de aptitud · Nube Ensayo Uno · APTO");
            await SubirDocumentoAsync(await RequerimientoAsync(contratista, AptitudMedica, "Pendiente de subir"), contratista,
                certificado, hoy.AddDays(-19), hoy.AddDays(-19).AddMonths(12));

            paso = "Paso 26: examinar y validar el certificado";
            await ValidarCertificadoAsync(cliente, certificado);
            paso = "Paso 27: mostrar que todavía no puede entrar";
            await ComprobarAptitudAsync(cliente, centro, Demo.Trabajador, Demo.Contratista, bloqueo: EntregaEpi);

            paso = "Pasos 28 a 30: emitir la credencial y descargar el carné";
            var token = await EmitirAntesDeEstarAptoAsync(cliente, contratista, contrato);
            paso = "Paso 31: comprobar el acceso denegado";
            await ComprobarAccesoDenegadoAsync(porteria, centro, token);

            paso = "Paso 32: aportar el documento que faltaba";
            var original = JustificanteDeOchoMiB();
            // El catálogo da doce meses a la entrega de EPI. Aquí la fecha escrita coincide con la calculada.
            var vencimiento = hoy.AddDays(-45).AddMonths(12);
            await SubirDocumentoAsync(await RequerimientoAsync(contratista, EntregaEpi, "Pendiente de subir"), contratista,
                original, hoy.AddDays(-45), vencimiento);
            paso = "Paso 33: validar el justificante";
            await ValidarEntregaEpiAsync(cliente, original, esRenovacion: false);
            // El resultado guardado, no solo la cola vacía: la cola tampoco enseña lo que todavía se puede deshacer.
            paso = "Después del paso 33: la Empresa contratista ve el documento «Validado»";
            var acreditado = await RequerimientoAsync(contratista, EntregaEpi, "Validado");
            paso = "Después del paso 33: la Empresa contratista ve el vencimiento del documento validado";
            await Expect(acreditado.Locator("td[data-celda=vence]")).ToContainTextAsync(Fecha(vencimiento), new() { Timeout = EsperaMs });
            paso = "Paso 34: mostrar el resultado favorable";
            await ComprobarAptitudAsync(cliente, centro, Demo.Trabajador, Demo.Contratista, bloqueo: null);
            await ComprobarCertificadoSinConclusionAsync(contratista);

            paso = "Pasos 35 y 36: registrar la entrada y la salida con el mismo carné";
            await ComprobarPuedeEntrarAsync(porteria, centro, token);
            await RegistrarVisitaAsync(porteria, centro, token, Demo.Trabajador);
            await ComprobarUnicoIngresoAsync(cliente);

            paso = "Paso 37: subir la renovación";
            var renovado = PdfDemo("03-epi-nube-renovado.pdf", "Entrega de EPI · Referencia EPI-002");
            // #785. La fecha escrita en la renovación adelanta el máximo del catálogo y debe llegar así al relevo.
            var vencimientoNuevo = hoy.AddDays(-5).AddMonths(12).AddDays(-15);
            await SubirDocumentoAsync(await RequerimientoAsync(contratista, EntregaEpi, "Validado"), contratista,
                renovado, hoy.AddDays(-5), vencimientoNuevo,
                $"Mientras {Demo.Cliente} no valide el nuevo, el documento validado sigue contando, como máximo hasta el {Fecha(vencimiento)}. El nuevo lo revisará cada Cliente que pida este documento.");
            var sustituido = await RequerimientoAsync(contratista, EntregaEpi);
            await Expect(sustituido.Locator("[data-sustituta]")).ToContainTextAsync("Pendiente de validar", new() { Timeout = EsperaMs });
            await Expect(sustituido).ToContainTextAsync("Validado");
            await Expect(sustituido.Locator("td[data-celda=vence]")).ToContainTextAsync(Fecha(vencimiento));

            paso = "Paso 38: demostrar que el anterior sigue valiendo";
            await ComprobarAptitudAsync(cliente, centro, Demo.Trabajador, Demo.Contratista, bloqueo: null);
            await ComprobarPuedeEntrarAsync(porteria, centro, token);

            paso = "Paso 39: validar la renovación";
            await ValidarEntregaEpiAsync(cliente, renovado, esRenovacion: true);
            var relevado = await RequerimientoAsync(contratista, EntregaEpi, "Validado");
            await Expect(relevado.Locator("td[data-celda=vence]")).ToContainTextAsync(Fecha(vencimientoNuevo), new() { Timeout = EsperaMs });
            await Expect(relevado.Locator("[data-sustituta]")).ToHaveCountAsync(0);
            await ComprobarAptitudAsync(cliente, centro, Demo.Trabajador, Demo.Contratista, bloqueo: null);
            await ComprobarPuedeEntrarAsync(porteria, centro, token);
        }, () => paso, limpiezas);
    }

    private static FilePayload JustificanteDeOchoMiB()
    {
        var original = PdfDemo("02-epi-nube-original.pdf", "DOCUMENTO DE ENSAYO · Entrega de EPI · Referencia EPI-001");
        using var entrada = new MemoryStream(original.Buffer);
        using var pdf = PdfReader.Open(entrada, PdfDocumentOpenMode.Modify);
        // El espacio en blanco forma parte de la página que se coteja tras la descarga. El PDF sigue teniendo una sola página.
        pdf.Options.CompressContentStreams = false;
        var espacios = new byte[8 * 1024 * 1024];
        Array.Fill(espacios, (byte)' ');
        pdf.Pages[0].Contents.AppendContent().CreateStream(espacios);
        using var salida = new MemoryStream();
        pdf.Save(salida, false);
        Assert.True(salida.Length >= espacios.Length);
        return new FilePayload { Name = original.Name, MimeType = original.MimeType, Buffer = salida.ToArray() };
    }

    private async Task<IPage> CrearYActivarOrganizacionAsync(
        IPage concedente, IBrowserContext contexto, string organizacion, string empresa, string cif, string correo,
        Action<string> anotarFalloDelAlta)
    {
        string enlace;
        try
        {
            enlace = await CrearOrganizacionAsync(concedente, organizacion, empresa, cif, correo);
        }
        catch (FalloDeSubpaso fallo)
        {
            // El ejecutor del recorrido informa del paso y del tipo, no del mensaje: sin anotarlo aquí se perdería el subpaso.
            anotarFalloDelAlta(fallo.Message);
            throw;
        }

        var pagina = await contexto.NewPageAsync();
        await ActivarCuentaConSegundoFactorAsync(pagina, enlace, correo);
        return pagina;
    }

    private async Task EnSesionPrivilegiadaAsync(IPage beneficiario, Guid concesion, string organizacion, Func<Task> accion)
    {
        var tenantObjetivo = await AbrirAprovisionamientoAsync(beneficiario, concesion, organizacion);
        await accion();
        await CerrarAprovisionamientoAsync(beneficiario, tenantObjetivo);
    }

    /// <summary>Las dos concesiones conviven: quien concede ve una fila de cada una y quien las usa puede elegir cualquiera.</summary>
    private async Task ComprobarConcesionesVigentesAsync(
        IPage concedente, IPage beneficiario, params (Guid Concesion, string Organizacion)[] concesiones)
    {
        await AbrirGestionDeConcesionesAsync(concedente);
        await Ayudas.NavegarYEsperarAsync(beneficiario, $"{fixture.BaseUrl}/plataforma/abrir-aprovisionamiento");
        var selector = beneficiario.GetByLabel("Organización", new() { Exact = true });
        foreach (var (concesion, organizacion) in concesiones)
        {
            await Expect(FilasDeConcesion(concedente, concesion)).ToHaveCountAsync(1, new() { Timeout = EsperaMs });
            await Expect(selector.Locator($"option[value^='{concesion:N}/']")).ToContainTextAsync(organizacion, new() { Timeout = EsperaMs });
        }
    }

    /// <summary>
    /// Una vez por perfil se llega a cada pantalla como lo hace una persona. El resto del recorrido las abre por su dirección.
    /// </summary>
    private async Task AbrirPorElMenuAsync(IPage pagina, string rotulo, string ruta)
    {
        await NavegacionPrincipal(pagina).GetByRole(AriaRole.Link, new() { Name = rotulo }).ClickAsync();
        await Expect(pagina).ToHaveURLAsync(new Regex($@"/inbound/{ruta}(\?.*)?$"), new() { Timeout = EsperaMs });
        await Expect(pagina).ToHaveTitleAsync(new Regex($"^{Regex.Escape(rotulo)} — "), new() { Timeout = EsperaMs });
    }

    /// <summary>Menú «Configuración» y, en su panel lateral, el apartado.</summary>
    private async Task AbrirPorConfiguracionAsync(IPage pagina, string apartado, string titulo, string ruta)
    {
        await NavegacionPrincipal(pagina).Locator("[data-enlace=inbound-configuracion] a").ClickAsync();
        await pagina.Locator($"[data-testid=panel-configuracion] a[data-pestana={apartado}]").ClickAsync();
        await Expect(pagina).ToHaveURLAsync(new Regex($@"/inbound/{ruta}(\?.*)?$"), new() { Timeout = EsperaMs });
        await Expect(pagina).ToHaveTitleAsync(new Regex($"^{Regex.Escape(titulo)} — "), new() { Timeout = EsperaMs });
    }

    private async Task ContratarValidaAsync(IPage beneficiario)
    {
        await Ayudas.NavegarYEsperarAsync(beneficiario, $"{fixture.BaseUrl}/plataforma/inbound/alta-tenant-tce");
        var continuar = BotonExacto(beneficiario, "Continuar");
        await Expect(beneficiario.Locator("[data-campo=tenant]")).ToHaveTextAsync(Demo.OrganizacionCliente, new() { Timeout = EsperaMs });
        await continuar.ClickAsync();
        await Expect(beneficiario.Locator("#alta-tce-operacion-propio")).ToBeVisibleAsync(new() { Timeout = EsperaMs });
        await continuar.ClickAsync();
        var pagador = beneficiario.Locator("#alta-pagador");
        await pagador.FillAsync("cus_EnsayoDarsena07");
        await beneficiario.Locator("#alta-tramo").SelectOptionAsync("De1A10");
        await beneficiario.Locator("#alta-modalidad").SelectOptionAsync("Mensual");
        await continuar.ClickAsync();
        await Expect(pagador).ToHaveCountAsync(0, new() { Timeout = EsperaMs });
        await continuar.ClickAsync();
        // Sin esta declaración la organización conserva Acredita y no puede crear Centros propios.
        // Se marca por su etiqueta, que cubre la tarjeta entera: es donde pulsa una persona.
        await beneficiario.Locator("label[for=alta-tce-declara-solo-inbound]").ClickAsync();
        await Expect(beneficiario.Locator("#alta-tce-declara-solo-inbound")).ToBeCheckedAsync(new() { Timeout = EsperaMs });
        await BotonExacto(beneficiario, "Dar de alta").ClickAsync();
        await Expect(beneficiario.GetByRole(AriaRole.Heading, new() { Name = $"{Demo.OrganizacionCliente} dado de alta", Exact = true }))
            .ToBeVisibleAsync(new() { Timeout = EsperaMs });
    }

    private async Task DarAutorizacionUnicaAsync(IPage contratista)
    {
        await Ayudas.NavegarYEsperarAsync(contratista, $"{fixture.BaseUrl}/");
        var ventana = VentanaAutorizacionUnica(contratista);
        await Expect(ventana).ToBeVisibleAsync(new() { Timeout = EsperaMs });
        await Expect(ventana).ToContainTextAsync(Demo.Contratista);
        await Expect(ventana).ToContainTextAsync("versión AU-TEC 0.2");
        await Expect(ventana).ToContainTextAsync("Texto provisional para pruebas, todavía sin revisión legal definitiva.");
        // Autorizar exige marcar la casilla: nace sin marcar y, hasta entonces, el único botón de respuesta es no autorizar.
        var casilla = ventana.GetByRole(AriaRole.Checkbox);
        var continuar = BotonDelDialogo(contratista, "Continuar sin autorizar");
        var darPermiso = BotonDelDialogo(contratista, "Dar permiso");
        await Expect(casilla).Not.ToBeCheckedAsync();
        await Expect(continuar).ToBeVisibleAsync();
        await Expect(darPermiso).ToHaveCountAsync(0);
        await casilla.CheckAsync();
        await Expect(darPermiso).ToBeVisibleAsync(new() { Timeout = EsperaMs });
        await Expect(continuar).ToHaveCountAsync(0);
        await darPermiso.ClickAsync();
        await EsperarYCerrarAvisoAsync(
            contratista, "Autorización guardada. Puedes revisarla o quitarla en «Quién lee mis documentos».");
        await Expect(ventana).ToHaveCountAsync(0);
    }

    private async Task<string> CrearCentroPropioAsync(IPage cliente)
    {
        await AbrirAsync(cliente, "centros");
        await BotonExacto(cliente, "Crear Centro").ClickAsync();
        var alta = cliente.GetByRole(AriaRole.Dialog);
        await alta.GetByLabel("Nombre del Centro", new() { Exact = true }).FillAsync(Demo.Centro);
        await alta.GetByLabel("Dirección (opcional)", new() { Exact = true }).FillAsync("Calle del Ensayo, 7");
        await BotonDelDialogo(cliente, "Crear Centro").ClickAsync();
        await EsperarAvisoAsync(cliente, $"Centro «{Demo.Centro}» creado.");
        var fila = cliente.Locator("tr[data-centro]");
        await Expect(fila).ToContainTextAsync(Demo.Centro, new() { Timeout = EsperaMs });
        return await fila.GetAttributeAsync("data-centro") ?? throw new InvalidOperationException("Falta el identificador del Centro de Trabajo.");
    }

    private async Task<IPage> CrearPorteriaAsync(IPage cliente, IBrowserContext contexto, string centro)
    {
        var enlace = await CrearUsuarioAsync(cliente, Demo.CorreoPorteria, Demo.Portero, "ControlAcceso");
        var porteria = await contexto.NewPageAsync();
        await EstablecerContrasenaAsync(porteria, enlace);
        await Ayudas.IniciarSesionAsync(porteria, fixture.BaseUrl, Demo.CorreoPorteria, Ayudas.ContrasenaUsuariosPrueba);
        await AbrirAsync(porteria, "control-acceso");
        await AceptarTerminosAsync(porteria);

        await Ayudas.NavegarYEsperarAsync(cliente, $"{fixture.BaseUrl}/usuarios");
        var cuenta = cliente.GetByRole(AriaRole.Row, new() { Name = Demo.CorreoPorteria });
        await cuenta.GetByRole(AriaRole.Button, new() { Name = "Más acciones" }).ClickAsync();
        await cuenta.GetByRole(AriaRole.Menuitem, new() { Name = "Asignar Centros" }).ClickAsync();
        await cliente.GetByRole(AriaRole.Checkbox, new() { Name = Demo.Centro }).CheckAsync();
        await BotonDelDialogo(cliente, "Guardar").ClickAsync();
        await Expect(cliente).ToHaveURLAsync($"{fixture.BaseUrl}/usuarios", new() { Timeout = EsperaMs });

        await AbrirAsync(porteria, "control-acceso");
        var asignado = porteria.Locator("[data-pieza=mis-centros] tr[data-centro]");
        await Expect(asignado).ToContainTextAsync(Demo.Centro, new() { Timeout = EsperaMs });
        // Como en la demostración: de «Mis Centros» a la portería por el enlace del Centro de Trabajo, y de vuelta por el menú.
        await asignado.GetByRole(AriaRole.Link, new() { Name = Demo.Centro, Exact = true }).ClickAsync();
        await Expect(porteria).ToHaveURLAsync($"{fixture.BaseUrl}/inbound/porteria/{centro}", new() { Timeout = EsperaMs });
        await Expect(porteria.Locator("[data-pieza=porteria-lectura]")).ToBeVisibleAsync(new() { Timeout = EsperaMs });
        await AbrirPorElMenuAsync(porteria, "Mis Centros", "control-acceso");
        await Expect(asignado).ToContainTextAsync(Demo.Centro, new() { Timeout = EsperaMs });
        return porteria;
    }

    private async Task ConfirmarClienteAsync(IPage contratista, string contrato)
    {
        await AbrirAsync(contratista, "mis-contratos-acceso");
        var grupo = contratista.Locator("tr[data-cliente]");
        await Expect(grupo).ToContainTextAsync(Demo.Cliente, new() { Timeout = EsperaMs });
        await Expect(grupo).ToContainTextAsync("Cliente nuevo: sin confirmar");
        await grupo.GetByRole(AriaRole.Button, new() { Name = "Confirmar al Cliente y aceptar sus contratos pendientes", Exact = true }).ClickAsync();
        await Expect(contratista.GetByRole(AriaRole.Dialog)).ToContainTextAsync(Demo.Cliente);
        await contratista.GetByRole(AriaRole.Button, new() { Name = "Confirmar y aceptar", Exact = true }).ClickAsync();
        await EsperarAvisoAsync(contratista, $"Has confirmado a {Demo.Cliente}.");
        await EsperarEstadoVisibleAsync(grupo, "Confirmado");
        await Expect(contratista.Locator($"tr[data-contrato='{contrato}'][data-estado=Activo]")).ToContainTextAsync(Demo.Centro);
    }

    private async Task AsignarTrabajadorAsync(IPage contratista, IPage cliente, string contrato)
    {
        await AbrirAsync(contratista, "mis-contratos-acceso");
        await contratista.Locator($"tr[data-contrato='{contrato}'] [data-enlace-contrato]").ClickAsync();
        await Expect(contratista).ToHaveURLAsync($"{fixture.BaseUrl}/inbound/mis-contratos-acceso/{contrato}", new() { Timeout = EsperaMs });
        await BotonExacto(contratista, "Asignar Trabajadores").ClickAsync();
        await contratista.GetByRole(AriaRole.Checkbox, new() { Name = $"Seleccionar a {Demo.Trabajador}" }).CheckAsync();
        await BotonDelDialogo(contratista, "Asignar 1 Trabajador").ClickAsync();
        await Expect(contratista.GetByRole(AriaRole.Row, new() { Name = Demo.Trabajador }))
            .ToContainTextAsync("Pendiente de confirmar", new() { Timeout = EsperaMs });

        await AbrirAsync(cliente, "contratos");
        var estado = cliente.Locator($"tr[data-contrato='{contrato}'] td.col-estado");
        await Expect(estado).ToContainTextAsync("1 asignación por decidir", new() { Timeout = EsperaMs });

        await AbrirTrabajadoresAsync(cliente, contrato);
        var fila = cliente.Locator("[data-pieza=asignaciones]").GetByRole(AriaRole.Row, new() { Name = Demo.Trabajador });
        await fila.GetByRole(AriaRole.Button, new() { Name = $"Confirmar asignación de {Demo.Trabajador}" }).ClickAsync();
        await Expect(fila.Locator(".asig-confirmada")).ToHaveTextAsync("Confirmada", new() { Timeout = EsperaMs });

        await AbrirAsync(cliente, "contratos");
        await Expect(estado).ToContainTextAsync("Activo", new() { Timeout = EsperaMs });
        await Expect(estado).Not.ToContainTextAsync("por decidir");
    }

    private async Task<ILocator> RequerimientoAsync(IPage contratista, string tipo, string? estado = null)
    {
        await AbrirAsync(contratista, "requerimientos");
        await Ayudas.VerTodosLosRequerimientosAsync(contratista);
        var fila = contratista.GetByRole(AriaRole.Row, new() { Name = Demo.Trabajador })
            .Filter(new() { Has = BotonExacto(contratista, tipo) });
        await Expect(fila).ToContainTextAsync(Demo.Centro, new() { Timeout = EsperaMs });
        if (estado is not null)
            await Expect(fila.Locator("td[data-celda=estado] [data-pieza]")).ToHaveTextAsync(estado, new() { Timeout = EsperaMs });
        return fila;
    }

    private async Task ValidarCertificadoAsync(IPage cliente, FilePayload certificado)
    {
        await AbrirDocumentoAsync(cliente, Demo.Centro, AptitudMedica, Demo.Trabajador);
        var conclusion = cliente.Locator("#vd-conclusion").GetByRole(AriaRole.Radio, new() { Name = "Apto", Exact = true });
        // La conclusión solo se puede elegir después de descargar el certificado completo.
        await Expect(conclusion).ToBeDisabledAsync(new() { Timeout = EsperaMs });
        await ComprobarPdfAsync(cliente, cliente.GetByRole(AriaRole.Link, new() { Name = "Descargar" }), certificado.Buffer);
        await Expect(conclusion).ToBeEnabledAsync(new() { Timeout = EsperaMs });
        await conclusion.CheckAsync();
        await Expect(BotonExacto(cliente, "Validar documento")).ToBeDisabledAsync();
        await BotonExacto(cliente, "Ver certificado").ClickAsync();
        await Ayudas.ConfirmarLecturaDelOriginalAsync(cliente);
        await BotonExacto(cliente, "Validar documento").ClickAsync();
        await BotonDelDialogo(cliente, "Validar documento").ClickAsync();
        await EsperarAvisoAsync(cliente, "Conclusión registrada.");
        // Es firme desde el primer momento: no hay plazo para deshacerla.
        await Expect(AvisoVeredicto(cliente)).ToHaveCountAsync(0);
    }

    /// <summary>
    /// La Empresa contratista sabe que entregó el certificado, pero no qué decidió quien lo examinó: ni el veredicto ni la
    /// conclusión médica salen del Tenant TCE, en la lista y en el detalle.
    /// </summary>
    private async Task ComprobarCertificadoSinConclusionAsync(IPage contratista)
    {
        var resultado = new Regex(@"\b(apt[oa]s?|validado)\b", RegexOptions.IgnoreCase);
        var fila = await RequerimientoAsync(contratista, AptitudMedica, "Pendiente de validar");
        await Expect(fila).Not.ToContainTextAsync(resultado);
        await fila.GetByRole(AriaRole.Button, new() { Name = AptitudMedica, Exact = true }).ClickAsync();
        var detalle = contratista.GetByRole(AriaRole.Dialog);
        await Expect(detalle).ToContainTextAsync("Pendiente de validar", new() { Timeout = EsperaMs });
        await Expect(detalle).Not.ToContainTextAsync(resultado);
    }

    private async Task ValidarEntregaEpiAsync(IPage cliente, FilePayload justificante, bool esRenovacion)
    {
        // La cola dice si releva a uno ya validado. El vencimiento posterior no lo demuestra: con dos documentos sueltos
        // también se enseñaría el que vence más tarde.
        await AbrirAsync(cliente, "validacion");
        await Ayudas.ElegirAgrupacionAsync(cliente, "Sin agrupar", new System.Text.RegularExpressions.Regex("^Agrupar: no$"));
        var enCola = cliente.GetByRole(AriaRole.Row, new() { Name = Demo.Trabajador });
        await Expect(enCola).ToContainTextAsync(EntregaEpi, new() { Timeout = EsperaMs });
        if (esRenovacion)
            await Expect(enCola).ToContainTextAsync("Nueva versión");
        else
            await Expect(enCola).Not.ToContainTextAsync("Nueva versión");

        await AbrirDocumentoAsync(cliente, Demo.Centro, EntregaEpi, Demo.Trabajador);
        await ComprobarPdfAsync(cliente, cliente.GetByRole(AriaRole.Link, new() { Name = "Descargar" }), justificante.Buffer);
        await Ayudas.ConfirmarLecturaDelOriginalAsync(cliente);
        await BotonExacto(cliente, "Validar documento").ClickAsync();
        await BotonDelDialogo(cliente, "Validar documento").ClickAsync();
        await Expect(AvisoVeredicto(cliente)).ToContainTextAsync("Decisión registrada.", new() { Timeout = EsperaMs });
        // Solo el tope del plazo: cuántos segundos quedan al mirar depende de la máquina. Los diez exactos los fijan
        // ValidacionInboundTests (el aviso) y VeredictoInboundTests (el servidor).
        await Expect(AvisoVeredicto(cliente).GetByRole(AriaRole.Button, new() { NameRegex = new Regex(@"^Deshacer \(([1-9]|10) s\)$") })).ToBeEnabledAsync();
        await EsperarVeredictoFirmeAsync(cliente);
        await Expect(cliente.GetByRole(AriaRole.Heading, new() { Name = "No te queda nada por validar" }))
            .ToBeVisibleAsync(new() { Timeout = EsperaMs });
    }

    /// <summary>La credencial identifica al Trabajador: se emite con un documento validado, aunque falte otro y no pueda entrar.</summary>
    private async Task<string> EmitirAntesDeEstarAptoAsync(IPage cliente, IPage contratista, string contrato)
    {
        await AbrirTrabajadoresAsync(cliente, contrato);
        var fila = cliente.Locator("[data-pieza=credenciales-contrato]").GetByRole(AriaRole.Row, new() { Name = Demo.Trabajador });
        var estado = fila.Locator("[data-pieza=estado-credencial]");
        await Expect(estado).ToContainTextAsync("Sin emitir", new() { Timeout = EsperaMs });
        await Expect(fila.GetByRole(AriaRole.Cell, new() { Name = "No apto", Exact = true })).ToBeVisibleAsync();
        await fila.GetByRole(AriaRole.Button, new() { Name = "Emitir credencial" }).ClickAsync();
        await BotonDelDialogo(cliente, "Emitir credencial").ClickAsync();
        await Expect(cliente.Locator("[data-pieza=credencial-emitida]")).ToContainTextAsync(Demo.Trabajador, new() { Timeout = EsperaMs });
        await BotonDelDialogo(cliente, "Volver al contrato de acceso").ClickAsync();
        await Expect(estado).ToContainTextAsync("Emitida · serie 1", new() { Timeout = EsperaMs });

        await AbrirAsync(contratista, "credenciales");
        var carne = contratista.GetByRole(AriaRole.Row, new() { Name = Demo.Trabajador });
        await Expect(carne).ToContainTextAsync(Demo.Centro, new() { Timeout = EsperaMs });
        return await LeerQrAsync(contratista, carne);
    }

    private async Task ComprobarAccesoDenegadoAsync(IPage porteria, string centro, string token)
    {
        var rojo = await LeerEnPorteriaAsync(porteria, centro, token);
        await Expect(rojo).ToHaveAttributeAsync("data-estado", "rojo", new() { Timeout = EsperaMs });
        await Expect(rojo).ToContainTextAsync("No puede entrar");
        // Un solo requisito pendiente: el certificado ya validado no aparece.
        var pendiente = rojo.Locator("[data-pieza=porteria-pendientes] li");
        await Expect(pendiente).ToContainTextAsync(EntregaEpi);
        await Expect(pendiente).ToContainTextAsync("Sin documento validado");
        await Expect(porteria.Locator("[data-accion=registrar-entrada]")).ToHaveCountAsync(0);
    }

    private async Task ComprobarPuedeEntrarAsync(IPage porteria, string centro, string token)
    {
        var verde = await LeerEnPorteriaAsync(porteria, centro, token);
        await Expect(verde).ToHaveAttributeAsync("data-estado", "verde", new() { Timeout = EsperaMs });
        await Expect(verde.Locator("[data-dato=nombre]")).ToHaveTextAsync(Demo.Trabajador);
        // Portería comprueba la identidad con los cuatro últimos caracteres: el documento completo no llega a su pantalla.
        await Expect(verde.Locator("[data-dato=documento]")).ToHaveTextAsync($"****{Demo.Dni[^4..]}");
        await Expect(porteria.GetByRole(AriaRole.Main)).Not.ToContainTextAsync(Demo.Dni);
        await Expect(verde.Locator("[data-dato=empresa]")).ToHaveTextAsync(Demo.Contratista);
        await Expect(porteria.Locator("[data-accion=registrar-entrada]")).ToBeEnabledAsync(new() { Timeout = EsperaMs });
    }

    private async Task ComprobarUnicoIngresoAsync(IPage cliente)
    {
        await AbrirAsync(cliente, "bitacora");
        var registro = cliente.Locator("tr[data-ingreso]");
        await Expect(registro).ToContainTextAsync(Demo.Trabajador, new() { Timeout = EsperaMs });
        await Expect(registro).ToContainTextAsync(Demo.Contratista);
        await Expect(registro).ToContainTextAsync(Demo.Centro);
        // La hora de entrada y la de salida.
        await Expect(registro.GetByRole(AriaRole.Cell, new() { NameRegex = new Regex(@"^\d{2}:\d{2}$") })).ToHaveCountAsync(2);
    }
}
