using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using ZXing;
using ZXing.Common;
using static Microsoft.Playwright.Assertions;

namespace CaeManager.E2ETests;

public partial class AccesoFisicoRecorridoE2ETests
{
    private const string CorreoAdministradorTce = "admin.deltasur.inbound@caemanager.local";
    private const string CorreoSegundoActor = "aprovisionamiento.demo@caemanager.local";
    private const string MotivoAprovisionamiento = "Acreditar el CIF para la demostración";
    private const string ClienteEmpresarialDeltaSur = "Centros Delta Sur S.A.";
    private const string EmpresaPropiaTceDeltaSur = "Logística Delta Sur S.A.";

    [Fact]
    public async Task Tras_acreditar_el_CIF_y_vincular_el_contrato_el_primer_Administrador_del_Tenant_TEC_confirma_a_Delta_Sur_desde_Inicio()
    {
        await using var contextoTce = await fixture.Browser.NewContextAsync();
        await using var contextoConcedente = await fixture.Browser.NewContextAsync();
        await contextoConcedente.GrantPermissionsAsync(["clipboard-write", "clipboard-read"]);

        // Development siembra Delta Sur y la cuenta inicial de Plataforma. El segundo Actor de Plataforma
        // TALVEG necesita una cuenta distinta del mismo Tenant de origen, con su propio segundo factor.
        var concedente = await EntrarEnDemoAsync(contextoConcedente, Ayudas.EmailAdministrador, Ayudas.ContrasenaAdministrador);
        var claveSegundoActor = await ObtenerSegundoActorAsync(concedente);

        var cif = Ayudas.GenerarCifValido(9_871_204);
        var empresa = $"Climatización del Ebro {cif} S.L.";
        var organizacion = $"Climatización del Ebro {cif}";
        var correo = $"direccion.{cif}@caemanager.local";
        var tce = await EntrarEnDemoAsync(contextoTce, CorreoAdministradorTce, Ayudas.ContrasenaUsuariosPrueba);
        var contrato = await CrearEmpresaYContratoAsync(tce, empresa, cif, correo);
        var enlace = await CrearOrganizacionAsync(concedente, organizacion, empresa, cif, correo);

        // Ya existe la Empresa propia con ese CIF. Aún falta acreditarlo para vincular el contrato.
        await IntentarVincularPorCifAsync(tce, cif);
        var sinCoincidencia = tce.GetByRole(AriaRole.Dialog, new() { Name = $"No se ha podido vincular con el CIF {cif}", Exact = true });
        var sobretitulo = sinCoincidencia.Locator(".modal-sobretitulo");
        await Expect(sobretitulo).ToBeVisibleAsync(new() { Timeout = EsperaMs });
        await Expect(sobretitulo).ToHaveTextAsync("Sin coincidencia");
        await Expect(sinCoincidencia.Locator("[data-pieza=dialogo-vincular][data-fase=SinCoincidencia]")).ToContainTextAsync(cif);
        await Expect(BotonDelDialogo(tce, "Vincular contrato")).ToHaveCountAsync(0);
        await sinCoincidencia.Locator(".modal-pie").GetByRole(AriaRole.Button, new() { Name = "Cerrar", Exact = true }).ClickAsync();
        await Expect(sinCoincidencia).ToBeHiddenAsync();

        await using var contextoBeneficiario = await fixture.Browser.NewContextAsync();
        var beneficiario = await contextoBeneficiario.NewPageAsync();
        await IniciarSesionSegundoActorAsync(beneficiario, claveSegundoActor);
        var terminado = false;
        try
        {
            var concesion = await ConcederAprovisionamientoAsync(concedente, organizacion);
            await AcreditarYCerrarSesionAsync(beneficiario, concesion, organizacion, cif);
            await AbrirAsync(tce, "contratos");
            await tce.Locator($"tr[data-contrato='{contrato}']").GetByRole(AriaRole.Link, new() { Name = empresa, Exact = true }).ClickAsync();
            await IntentarVincularPorCifAsync(tce, cif);
            var vinculo = tce.GetByRole(AriaRole.Region, new() { Name = "Vínculo con la Empresa contratista", Exact = true });
            await EsperarEstadoVisibleAsync(vinculo, "Vinculado");
            await Expect(tce.Locator("[data-pieza=datos-contrato]")).ToContainTextAsync("Activo");

            await using var contextoTec = await fixture.Browser.NewContextAsync();
            var tec = await contextoTec.NewPageAsync();
            await ActivarCuentaConSegundoFactorAsync(tec, enlace, correo);
            // Su organización ya está acreditada: antes del aviso del contrato, Inicio le ofrece la autorización única.
            await ContinuarSinAutorizarAsync(tec);
            await ConfirmarDeltaSurDesdeInicioAsync(tec, contrato);
            await RevocarYComprobarDenegacionAsync(concedente, beneficiario, concesion);
            terminado = true;
        }
        finally
        {
            if (!terminado)
                await LimpiarAprovisionamientoTrasFalloAsync(concedente, beneficiario);
        }
    }

    [Fact]
    public async Task La_Gestora_CAE_activa_del_Tenant_TCE_ve_los_contratos_de_Delta_Sur_y_puede_abrir_el_alta()
    {
        await using var contextoTce = await fixture.Browser.NewContextAsync();
        var administracion = await EntrarEnDemoAsync(contextoTce, CorreoAdministradorTce, Ayudas.ContrasenaUsuariosPrueba);
        await Ayudas.NavegarYEsperarAsync(administracion, $"{fixture.BaseUrl}/usuarios");
        var cuenta = administracion.GetByRole(AriaRole.Row).Filter(new()
        {
            Has = administracion.GetByRole(AriaRole.Cell, new()
            {
                Name = $"Gestora CAE Logística Delta Sur (Inbound demo) {EmailGestoraTce}",
                Exact = true
            })
        });
        await Expect(cuenta.GetByRole(AriaRole.Cell, new() { Name = "Gestor CAE", Exact = true })).ToBeVisibleAsync(new() { Timeout = EsperaMs });
        await Expect(cuenta.GetByRole(AriaRole.Cell, new() { Name = "Activo", Exact = true })).ToBeVisibleAsync();

        // El contrato de Zaragoza de la siembra existe aunque no se haya ejecutado el alta de Climatización del Ebro.
        await using var contextoGestora = await fixture.Browser.NewContextAsync();
        var gestora = await EntrarEnDemoAsync(contextoGestora, EmailGestoraTce, Ayudas.ContrasenaUsuariosPrueba);
        await AbrirAsync(gestora, "contratos");
        var contrato = gestora.GetByRole(AriaRole.Row).Filter(new()
        {
            Has = gestora.GetByRole(AriaRole.Link, new() { Name = EmpresaContratista, Exact = true })
        });
        await Expect(contrato.GetByRole(AriaRole.Cell, new() { Name = CentroZaragoza, Exact = true })).ToBeVisibleAsync(new() { Timeout = EsperaMs });
        await AbrirAltaContratoAsync(gestora);
    }

    private async Task ConfirmarDeltaSurDesdeInicioAsync(IPage tec, string contrato)
    {
        var misContratos = tec.GetByRole(AriaRole.Link, new() { Name = "Mis contratos de acceso", Exact = true });
        var textoAviso = $"Puedes confirmar al Cliente {EmpresaPropiaTceDeltaSur} en";
        var aviso = tec.GetByRole(AriaRole.Status).Filter(new() { Has = misContratos });
        await Expect(aviso).ToContainTextAsync(textoAviso, new() { Timeout = EsperaMs });
        await Expect(aviso).ToHaveAttributeAsync("data-tono", "neutro");
        await aviso.Locator(misContratos).ClickAsync();

        var grupo = tec.GetByRole(AriaRole.Row, new() { Name = EmpresaPropiaTceDeltaSur });
        var nombre = grupo.GetByRole(AriaRole.Strong);
        await Expect(nombre).ToBeVisibleAsync(new() { Timeout = EsperaMs });
        await Expect(nombre).ToHaveTextAsync(EmpresaPropiaTceDeltaSur);
        await Expect(grupo).ToContainTextAsync("Cliente nuevo: sin confirmar", new() { Timeout = EsperaMs });
        var activo = tec.Locator($"tr[data-contrato='{contrato}'][data-estado=Activo]");
        await Expect(activo).ToContainTextAsync(CentroZaragoza);
        var estado = activo.GetByRole(AriaRole.Cell, new() { Name = "Activo", Exact = true });
        await Expect(estado).ToBeVisibleAsync();
        var confirmar = grupo.GetByRole(AriaRole.Button, new() { Name = "Confirmar al Cliente y aceptar sus contratos pendientes", Exact = true });
        await confirmar.ClickAsync();
        await EsperarAvisoAsync(tec, $"Has confirmado a {EmpresaPropiaTceDeltaSur}.");
        await EsperarEstadoVisibleAsync(grupo, "Confirmado");
        await Expect(confirmar).ToHaveCountAsync(0);
        await Expect(estado).ToBeVisibleAsync();
        await Expect(estado).ToHaveTextAsync("Activo");

        await Ayudas.NavegarYEsperarAsync(tec, $"{fixture.BaseUrl}/");
        // El aviso solo se consulta en el circuito interactivo. El nombre aparece tras el primer render, a cualquier hora.
        await Expect(tec.GetByRole(AriaRole.Heading, new() { NameRegex = new Regex(", Ana$") }))
            .ToBeVisibleAsync(new() { Timeout = EsperaMs });
        await Expect(tec.Locator(".inicio-indicador-sistema")).ToBeVisibleAsync(new() { Timeout = EsperaMs });
        var reabrir = NavegacionPrincipal(tec).Locator(misContratos);
        await Expect(reabrir).ToBeVisibleAsync(new() { Timeout = EsperaMs });
        await Expect(aviso).ToHaveCountAsync(0);
        await Expect(tec.Locator("body")).Not.ToContainTextAsync(textoAviso);
        await reabrir.ClickAsync();
        await EsperarEstadoVisibleAsync(grupo, "Confirmado");
        await Expect(nombre).ToHaveTextAsync(EmpresaPropiaTceDeltaSur);
        await Expect(activo).ToContainTextAsync(CentroZaragoza);
        await Expect(estado).ToBeVisibleAsync();
    }

    private static async Task EsperarEstadoVisibleAsync(ILocator contenedor, string estado)
    {
        var pastilla = contenedor.Locator("[data-pieza=pastilla]");
        await Expect(pastilla).ToBeVisibleAsync(new() { Timeout = EsperaMs });
        await Expect(pastilla).ToHaveTextAsync(estado, new() { Timeout = EsperaMs });
    }

    private static async Task EsperarAvisoAsync(IPage pagina, string mensaje)
    {
        var aviso = pagina.GetByRole(AriaRole.Status).Filter(new() { Has = BotonExacto(pagina, "Cerrar") });
        await Expect(aviso).ToBeVisibleAsync(new() { Timeout = EsperaMs });
        await Expect(aviso).ToHaveTextAsync(mensaje, new() { UseInnerText = true, Timeout = EsperaMs });
    }

    private static async Task EsperarYCerrarAvisoAsync(IPage pagina, string mensaje)
    {
        await EsperarAvisoAsync(pagina, mensaje);
        var cerrar = pagina.GetByRole(AriaRole.Status).GetByRole(AriaRole.Button, new() { Name = "Cerrar", Exact = true });
        await cerrar.ClickAsync();
        await Expect(cerrar).ToHaveCountAsync(0, new() { Timeout = EsperaMs });
    }

    private async Task<IPage> EntrarEnDemoAsync(IBrowserContext contexto, string correo, string contrasena)
    {
        var pagina = await contexto.NewPageAsync();
        await SinExponerDatosAsync("el inicio de sesión", () => Ayudas.IniciarSesionAsync(pagina, fixture.BaseUrl, correo, contrasena));
        return pagina;
    }

    private static async Task SinExponerDatosAsync(string paso, Func<Task> accion)
    {
        try
        {
            await accion();
        }
        catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
        {
            // Playwright puede volcar la URL, el valor de FillAsync o el HTML de un enlace en el registro de llamadas.
            throw new InvalidOperationException($"Falló {paso}.");
        }
    }

    private async Task<string> ObtenerSegundoActorAsync(IPage concedente) =>
        fixture.ClaveSegundoActor ??= await PrepararActoresDePlataformaAsync(concedente);

    private async Task<string> PrepararActoresDePlataformaAsync(IPage concedente)
    {
        await Ayudas.NavegarYEsperarAsync(concedente, $"{fixture.BaseUrl}/configuracion/plataforma");
        await BotonExacto(concedente, "Inicializar administración global").ClickAsync();
        var confirmacion = concedente.GetByRole(AriaRole.Dialog, new() { Name = "Confirmar el acto fundacional" });
        await confirmacion.GetByRole(AriaRole.Checkbox).CheckAsync();
        await BotonDelDialogo(concedente, "Sí, inicializar").ClickAsync();
        await Expect(concedente.GetByRole(AriaRole.Heading, new() { Name = "No hay nada que inicializar aquí" }))
            .ToBeVisibleAsync(new() { Timeout = EsperaMs });

        var enlace = await CrearUsuarioAsync(concedente, CorreoSegundoActor, "Eva Martín", "Administrador");
        await using var contextoActivacion = await fixture.Browser.NewContextAsync();
        var activacion = await contextoActivacion.NewPageAsync();
        return await ActivarCuentaConSegundoFactorAsync(activacion, enlace, CorreoSegundoActor);
    }

    /// <summary>Da de alta la cuenta en el Tenant de quien administra y devuelve su enlace de activación: el entorno no envía correo.</summary>
    private async Task<string> CrearUsuarioAsync(IPage administracion, string correo, string nombre, string rol)
    {
        await Ayudas.NavegarYEsperarAsync(administracion, $"{fixture.BaseUrl}/usuarios");
        await BotonExacto(administracion, "+ Nuevo usuario").ClickAsync();
        var alta = administracion.GetByRole(AriaRole.Dialog, new() { Name = "Nuevo usuario", Exact = true });
        await alta.GetByLabel("Correo", new() { Exact = true }).FillAsync(correo);
        await alta.GetByLabel("Nombre completo").FillAsync(nombre);
        await alta.GetByLabel("Rol", new() { Exact = true }).SelectOptionAsync(rol);
        var enlace = string.Empty;
        await SinExponerDatosAsync("la entrega del enlace de activación de la cuenta nueva", async () =>
        {
            await Ayudas.PulsarGuardarDelDrawerAsync(administracion, BotonDelDialogo(administracion, "Crear y enviar enlace"));
            var mostrado = administracion.Locator(".enlace-activacion");
            await mostrado.WaitForAsync(new() { Timeout = EsperaMs });
            enlace = (await mostrado.InnerTextAsync()).Trim();
        });
        return enlace;
    }

    private async Task IniciarSesionSegundoActorAsync(IPage beneficiario, string clave)
    {
        // La activación no acredita un inicio de sesión con TOTP reciente para abrir Aprovisionamiento.
        await AutenticarSinGrabarAsync(beneficiario, "el acceso del segundo Actor de Plataforma TALVEG", async () =>
        {
            await beneficiario.GotoAsync($"{fixture.BaseUrl}/cuenta/iniciar-sesion");
            await EnviarCredencialesAsync(beneficiario, CorreoSegundoActor);
            await Expect(beneficiario).ToHaveURLAsync(new Regex(@"/cuenta/verificar-2fa(\?|$)"), new() { Timeout = EsperaMs });
            await beneficiario.GetByLabel("Código de 6 dígitos", new() { Exact = true })
                .FillAsync(await Ayudas.SiguienteCodigoTotpAsync(fixture.BaseUrl, CorreoSegundoActor, clave));
            await BotonExacto(beneficiario, "Verificar").ClickAsync();
            await Expect(NavegacionPrincipal(beneficiario)).ToBeVisibleAsync(new() { Timeout = EsperaMs });
        });
    }

    private static async Task<ILocator> AbrirAltaContratoAsync(IPage tce)
    {
        await tce.Locator(".cabecera-listado-primaria").GetByRole(AriaRole.Button, new() { Name = "Dar de alta", Exact = true }).ClickAsync();
        var alta = tce.GetByRole(AriaRole.Dialog, new() { Name = "Dar de alta un contrato de acceso", Exact = true });
        await Expect(alta).ToBeVisibleAsync(new() { Timeout = EsperaMs });
        return alta;
    }

    private async Task<string> CrearEmpresaYContratoAsync(
        IPage tce, string empresa, string cif, string correo,
        string nombreCentro = CentroZaragoza, string titularCentro = ClienteEmpresarialDeltaSur)
    {
        await AbrirAsync(tce, "contratos");
        var alta = await AbrirAltaContratoAsync(tce);
        var nueva = alta.Locator("[data-pieza=alta-empresa-contratista]");
        await nueva.GetByLabel("CIF o NIF").FillAsync(cif);
        await nueva.GetByLabel("Razón social").FillAsync(empresa);
        await BotonDelDialogo(tce, "Dar de alta Empresa contratista").ClickAsync();
        await EsperarAvisoAsync(tce, $"Empresa contratista «{empresa}» dada de alta.");
        // El alta avanza al Centro automáticamente. El contacto se rellena en el paso de Empresa.
        await BotonDelDialogo(tce, "Atrás").ClickAsync();
        await Expect(alta.GetByLabel("Empresa contratista", new() { Exact = true }).Locator("option:checked"))
            .ToHaveTextAsync($"{empresa} ({cif})", new() { Timeout = EsperaMs });
        var contacto = alta.Locator("[data-pieza=contacto-contratista]");
        await contacto.GetByLabel("Nombre y apellidos").FillAsync("Ana Montes");
        await contacto.GetByLabel("Correo").FillAsync(correo);
        await BotonDelDialogo(tce, "Continuar").ClickAsync();
        var centro = alta.GetByLabel("Centro", new() { Exact = true });
        var opcionCentro = $"{nombreCentro} · {titularCentro}";
        await centro.SelectOptionAsync(new SelectOptionValue { Label = opcionCentro });
        await Expect(centro.Locator("option:checked")).ToHaveTextAsync(opcionCentro);
        var hoy = Ayudas.HoyDeNegocio();
        await Ayudas.RellenarFechaAsync(alta.GetByLabel("Inicio", new() { Exact = true }), hoy);
        await Ayudas.RellenarFechaAsync(alta.GetByLabel("Fin", new() { Exact = true }), hoy.AddDays(30));
        await BotonDelDialogo(tce, "Continuar").ClickAsync();
        await BotonDelDialogo(tce, "Dar de alta contrato de acceso").ClickAsync();
        await Expect(alta).ToBeHiddenAsync(new() { Timeout = EsperaMs });
        var fila = tce.GetByRole(AriaRole.Row, new() { Name = empresa });
        await Expect(fila).ToContainTextAsync(nombreCentro, new() { Timeout = EsperaMs });
        await Expect(fila.GetByRole(AriaRole.Cell, new() { Name = "Activo", Exact = true })).ToBeVisibleAsync();
        var contrato = await fila.GetAttributeAsync("data-contrato") ?? throw new InvalidOperationException("Falta el identificador del contrato.");
        await fila.GetByRole(AriaRole.Link, new() { Name = empresa, Exact = true }).ClickAsync();
        await Expect(tce).ToHaveURLAsync($"{fixture.BaseUrl}/inbound/contratos/{contrato}");
        // La ficha muestra el Centro sin la razón social del Cliente empresarial que figura en el selector.
        var datos = tce.Locator("[data-pieza=datos-contrato]");
        await Expect(datos).ToContainTextAsync(nombreCentro, new() { Timeout = EsperaMs });
        await Expect(datos).ToContainTextAsync(cif);
        await Expect(tce.Locator("[data-pieza=vinculo-contrato]")).ToContainTextAsync("Sin vincular", new() { Timeout = EsperaMs });
        return contrato;
    }

    private async Task<string> CrearOrganizacionAsync(IPage concedente, string organizacion, string empresa, string cif, string correo)
    {
        await Ayudas.NavegarYEsperarAsync(concedente, $"{fixture.BaseUrl}/plataforma/alta-organizacion");
        await concedente.GetByLabel("Nombre de la organización").FillAsync(organizacion);
        await concedente.GetByLabel("Razón social").FillAsync(empresa);
        await concedente.GetByLabel("CIF o NIF de la empresa", new() { Exact = true }).FillAsync(cif);
        await concedente.GetByLabel("Nombre y apellidos").FillAsync("Ana Montes");
        var campoCorreo = concedente.GetByLabel("Correo electrónico");
        await campoCorreo.FillAsync(correo);
        var entrega = concedente.Locator(".alta-datos").Filter(new() { Has = campoCorreo }).GetByRole(AriaRole.Paragraph);
        await Expect(entrega).ToBeVisibleAsync();
        await Expect(entrega).ToHaveTextAsync("Tendrás que entregar el enlace de activación. No se enviará ningún correo.");
        await concedente.GetByLabel("Confirmo que esta organización no está ya dada de alta.").CheckAsync();
        await BotonExacto(concedente, "Crear").ClickAsync();
        var alta = concedente.Locator(".alta-datos");
        await Expect(concedente.GetByRole(AriaRole.Heading, new() { Name = $"Se ha creado «{organizacion}»", Exact = true }))
            .ToBeVisibleAsync(new() { Timeout = EsperaMs });
        var instrucciones = alta.Locator("p:not(.alta-enlace):not([role=status])");
        await Expect(instrucciones).ToContainTextAsync(
            $"Copia el enlace de activación y entrégaselo a Ana Montes ({correo}) por un canal seguro. Solo se muestra esta vez y caduca en 60 minutos.");
        await Expect(alta.GetByRole(AriaRole.Status)).ToHaveTextAsync(
            "El CIF o NIF de la empresa contratista participante queda pendiente de registrar. Al registrarlo se comprobará que no conste en otra organización.");
        var enlace = alta.Locator(".alta-enlace");
        var copiado = string.Empty;
        Task Subpaso(string nombre, Func<Task> accion) => EnSubpasoDeEntregaAsync(concedente, nombre, accion);
        await Subpaso("esperar el enlace en pantalla", () => enlace.WaitForAsync());
        await Subpaso("traer la pestaña al frente", concedente.BringToFrontAsync);
        await Subpaso("pulsar Copiar", () => PulsarCopiarAsync(concedente));
        await Subpaso("esperar el aviso de copia", () => EsperarAvisoAsync(concedente, "Se ha copiado el enlace de activación."));
        await Subpaso("leer el portapapeles", async () => copiado = await concedente.EvaluateAsync<string>("navigator.clipboard.readText()"));
        await Subpaso("comparar el portapapeles con el enlace mostrado", async () =>
            Assert.True(copiado == (await enlace.InnerTextAsync()).Trim(), "El portapapeles no contiene el enlace mostrado."));
        await Subpaso("pulsar Ocultar", () => BotonExacto(concedente, "Ocultar").ClickAsync());
        await Subpaso("esperar a que el enlace se oculte", () => enlace.WaitForAsync(new() { State = WaitForSelectorState.Detached }));
        return copiado;
    }

    /// <summary>
    /// El botón se pinta antes de que cargue su módulo. Si el clic llega antes, la pantalla pide volver a pulsar y
    /// aquí se hace lo mismo que haría la persona.
    /// </summary>
    private static async Task PulsarCopiarAsync(IPage pagina)
    {
        const string sinCopiar = "No se ha copiado. Vuelve a pulsar.";
        var aviso = pagina.GetByRole(AriaRole.Status).Filter(new() { Has = BotonExacto(pagina, "Cerrar") });
        for (var intento = 0; intento < 10; intento++)
        {
            await BotonExacto(pagina, "Copiar").ClickAsync();
            await Expect(aviso).ToHaveTextAsync(
                new Regex("^(No se ha copiado|Se ha copiado el enlace de activación)"),
                new() { UseInnerText = true, Timeout = EsperaMs });
            if ((await aviso.InnerTextAsync()).Trim() != sinCopiar) return;
            await EsperarYCerrarAvisoAsync(pagina, sinCopiar);
        }

        throw new TimeoutException("El botón Copiar no llegó a estar listo.");
    }

    /// <summary>
    /// Del fallo original solo quedan el subpaso, el tipo de excepción, lo que tardó y cuántos avisos hay: su mensaje, la
    /// dirección y el texto de la página pueden llevar el enlace de activación, así que ni se citan ni viaja la excepción interna.
    /// </summary>
    private static async Task EnSubpasoDeEntregaAsync(IPage pagina, string subpaso, Func<Task> accion)
    {
        var reloj = Stopwatch.StartNew();
        try
        {
            await accion();
        }
        catch (Exception ex)
        {
            var milisegundos = reloj.ElapsedMilliseconds;
            var estados = await ContarAsync(pagina.GetByRole(AriaRole.Status));
            var alertas = await ContarAsync(pagina.GetByRole(AriaRole.Alert));
            throw new FalloDeSubpaso(
                $"Falló la entrega del enlace de activación en el subpaso «{subpaso}»: {ex.GetType().Name} " +
                $"a los {milisegundos} ms; avisos status: {estados}, alert: {alertas}.");
        }

        static async Task<string> ContarAsync(ILocator avisos)
        {
            try
            {
                return (await avisos.CountAsync()).ToString(CultureInfo.InvariantCulture);
            }
            catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
            {
                // Con la página cerrada no hay qué contar, y el fallo que importa es el del subpaso.
                return "sin dato";
            }
        }
    }

    /// <summary>Su mensaje no lleva datos de la página, así que un recorrido puede anotarlo entero.</summary>
    private sealed class FalloDeSubpaso(string mensaje) : InvalidOperationException(mensaje);

    private static async Task IntentarVincularPorCifAsync(IPage tce, string cif)
    {
        await Expect(tce.Locator("[data-pieza=vinculo-contrato]")).ToContainTextAsync("Sin vincular", new() { Timeout = EsperaMs });
        await BotonExacto(tce, "Vincular contrato").ClickAsync();
        await Expect(tce.Locator("[data-pieza=dialogo-vincular][data-fase=Confirmar]")).ToContainTextAsync(cif);
        await BotonDelDialogo(tce, "Vincular contrato").ClickAsync();
    }

    private async Task<Guid> ConcederAprovisionamientoAsync(IPage concedente, string organizacion)
    {
        await Ayudas.NavegarYEsperarAsync(concedente, $"{fixture.BaseUrl}/plataforma/conceder-aprovisionamiento");
        await concedente.GetByLabel("Cuenta de plataforma beneficiaria", new() { Exact = true })
            .SelectOptionAsync(new SelectOptionValue { Label = CorreoSegundoActor });
        await concedente.GetByLabel("Organización", new() { Exact = true }).SelectOptionAsync(new SelectOptionValue { Label = organizacion });
        await concedente.GetByLabel("Vigencia en días").FillAsync("1");
        await concedente.GetByLabel("Motivo de la concesión").FillAsync(MotivoAprovisionamiento);
        await BotonExacto(concedente, "Revisar concesión").ClickAsync();
        await Expect(concedente.GetByRole(AriaRole.Main).GetByRole(AriaRole.Definition))
            .ToHaveTextAsync([CorreoSegundoActor, organizacion, "1", MotivoAprovisionamiento], new() { Timeout = EsperaMs });
        await BotonExacto(concedente, "Confirmar concesión").ClickAsync();
        var aviso = concedente.GetByRole(AriaRole.Main).GetByRole(AriaRole.Status);
        await Expect(aviso).ToBeVisibleAsync(new() { Timeout = EsperaMs });
        await Expect(aviso).ToContainTextAsync("Se ha concedido Aprovisionamiento. Identificador de la concesión", new() { Timeout = EsperaMs });
        var id = Guid.Parse((await aviso.InnerTextAsync()).Split('—').Last().Trim());
        Assert.NotEqual(Guid.Empty, id);
        return id;
    }

    private async Task AcreditarYCerrarSesionAsync(IPage beneficiario, Guid concesion, string organizacion, string cif)
    {
        var tenantObjetivo = await AbrirAprovisionamientoAsync(beneficiario, concesion, organizacion);
        await AcreditarEmpresaContratistaAsync(beneficiario, organizacion, cif);
        await CerrarAprovisionamientoAsync(beneficiario, tenantObjetivo);
    }

    private static ILocator SalirDeLaSesion(IPage beneficiario) =>
        beneficiario.Locator("[data-tono=soporte]").GetByRole(AriaRole.Button, new() { Name = "Salir de la sesión", Exact = true });

    private async Task<Guid> AbrirAprovisionamientoAsync(IPage beneficiario, Guid concesion, string organizacion)
    {
        await Ayudas.NavegarYEsperarAsync(beneficiario, $"{fixture.BaseUrl}/plataforma/abrir-aprovisionamiento");
        var selector = beneficiario.GetByLabel("Organización", new() { Exact = true });
        var opcion = selector.GetByRole(AriaRole.Option, new() { Name = organizacion });
        await Expect(opcion).ToHaveCountAsync(1, new() { Timeout = EsperaMs });
        await Expect(opcion).ToContainTextAsync(organizacion);
        var valor = await opcion.GetAttributeAsync("value") ?? throw new InvalidOperationException("Falta la concesión de Aprovisionamiento.");
        Assert.StartsWith($"{concesion:N}/", valor);
        var tenantObjetivo = Guid.Parse(valor.Split('/').Last());
        await selector.SelectOptionAsync(valor);
        await beneficiario.GetByLabel("Motivo del acceso").FillAsync(MotivoAprovisionamiento);
        await beneficiario.GetByLabel("Duración en horas").FillAsync("1");
        await BotonExacto(beneficiario, "Abrir sesión").ClickAsync();
        await Expect(SalirDeLaSesion(beneficiario)).ToBeVisibleAsync(new() { Timeout = EsperaMs });
        return tenantObjetivo;
    }

    private async Task AcreditarEmpresaContratistaAsync(IPage beneficiario, string organizacion, string cif)
    {
        await Ayudas.NavegarYEsperarAsync(beneficiario, $"{fixture.BaseUrl}/plataforma/inbound/acreditar-tenant-tec");
        var organizacionActiva = beneficiario.Locator(".acreditar-tec-cuerpo .campo:has(> [data-campo=tenant])");
        var etiqueta = organizacionActiva.Locator("span");
        await Expect(etiqueta).ToBeVisibleAsync(new() { Timeout = EsperaMs });
        await Expect(etiqueta).ToHaveTextAsync("Organización activa");
        await Expect(organizacionActiva.Locator("[data-campo=tenant]")).ToHaveTextAsync(organizacion);
        var campo = beneficiario.GetByLabel("CIF o NIF de la organización");
        await campo.FillAsync(cif);
        await campo.BlurAsync();
        await Expect(campo).ToHaveValueAsync(cif);
        await beneficiario.GetByRole(AriaRole.Checkbox, new()
        {
            Name = $"He verificado que el CIF o NIF indicado pertenece a {organizacion}.",
            Exact = true
        }).CheckAsync();
        await BotonExacto(beneficiario, "Acreditar empresa contratista").ClickAsync();
        var resultado = beneficiario.Locator("[data-estado=acreditada]");
        await Expect(resultado).ToContainTextAsync("Organización acreditada", new() { Timeout = EsperaMs });
        await Expect(resultado).ToContainTextAsync(organizacion);
    }

    private static async Task CerrarAprovisionamientoAsync(IPage beneficiario, Guid tenantObjetivo)
    {
        var salir = SalirDeLaSesion(beneficiario);
        await salir.ClickAsync();
        await Expect(beneficiario).ToHaveURLAsync(new Regex(@"/configuracion/plataforma\?sesionParaCerrar=[\da-f-]+$"), new() { Timeout = EsperaMs });
        var sesion = beneficiario.GetByRole(AriaRole.Region, new() { Name = "Sesión de soporte", Exact = true });
        await Expect(sesion).ToContainTextAsync(tenantObjetivo.ToString(), new() { Timeout = EsperaMs });
        await Expect(sesion).ToContainTextAsync("Aprovisionamiento");
        await Expect(sesion).ToContainTextAsync(MotivoAprovisionamiento);
        await BotonExacto(beneficiario, "Cerrar la sesión de soporte").ClickAsync();
        var cierre = sesion.GetByRole(AriaRole.Status);
        await Expect(cierre).ToBeVisibleAsync(new() { Timeout = EsperaMs });
        await Expect(cierre).ToContainTextAsync("Sesión de soporte cerrada.");
        var identidad = beneficiario.GetByRole(AriaRole.Region, new() { Name = "Identidad con la que operas", Exact = true });
        await Expect(identidad.GetByRole(AriaRole.Definition).Filter(new() { Visible = true }))
            .ToContainTextAsync([new Regex("^Normal$")]);
        await Expect(salir).ToHaveCountAsync(0);
    }

    private static Task AutenticarSinGrabarAsync(IPage pagina, string paso, Func<Task> accion) =>
        SinExponerDatosAsync(paso, () => TrazaAlFallar.IniciarSesionSinGrabarAsync(pagina.Context, accion));

    private static async Task EnviarCredencialesAsync(IPage pagina, string correo)
    {
        await pagina.GetByLabel("Correo electrónico", new() { Exact = true }).FillAsync(correo);
        await pagina.GetByLabel("Contraseña", new() { Exact = true }).FillAsync(Ayudas.ContrasenaUsuariosPrueba);
        await BotonExacto(pagina, "Iniciar sesión").ClickAsync();
    }

    private Task EstablecerContrasenaAsync(IPage pagina, string enlace)
    {
        if (!Uri.TryCreate(enlace, UriKind.Absolute, out var destino)
            || destino.GetLeftPart(UriPartial.Path) != $"{fixture.BaseUrl}/cuenta/restablecer-contrasena")
            throw new InvalidOperationException("El enlace de activación no apunta al formulario esperado.");

        return AutenticarSinGrabarAsync(pagina, "el establecimiento de la contraseña", async () =>
        {
            await pagina.GotoAsync(enlace);
            await pagina.GetByLabel("Nueva contraseña", new() { Exact = true }).FillAsync(Ayudas.ContrasenaUsuariosPrueba);
            await pagina.GetByLabel("Repite la contraseña", new() { Exact = true }).FillAsync(Ayudas.ContrasenaUsuariosPrueba);
            await BotonExacto(pagina, "Guardar y entrar").ClickAsync();
            var titulo = pagina.GetByRole(AriaRole.Heading, new() { Name = "Contraseña actualizada", Exact = true });
            await Expect(titulo).ToBeVisibleAsync(new() { Timeout = EsperaMs });
            await Expect(titulo).ToHaveTextAsync("Contraseña actualizada");
        });
    }

    private async Task<string> ActivarCuentaConSegundoFactorAsync(IPage pagina, string enlace, string correo)
    {
        string clave = string.Empty;
        await EstablecerContrasenaAsync(pagina, enlace);
        await AutenticarSinGrabarAsync(pagina, "el primer inicio de sesión", async () =>
        {
            // El primer acceso lleva al alta del segundo factor antes de que exista la navegación principal.
            await pagina.GetByRole(AriaRole.Link, new() { Name = "Iniciar sesión", Exact = true }).ClickAsync();
            await EnviarCredencialesAsync(pagina, correo);
            await Expect(pagina).ToHaveURLAsync(new Regex(@"/cuenta/configurar-2fa(\?|$)"), new() { Timeout = EsperaMs });
        });

        await AutenticarSinGrabarAsync(pagina, "la configuración del segundo factor", async () =>
        {
            var actual = pagina.GetByLabel("Contraseña actual", new() { Exact = true });
            var aviso = pagina.GetByRole(AriaRole.Heading, new() { Name = "Ten a mano tu aplicación autenticadora", Exact = true });
            await actual.Or(aviso).WaitForAsync(new() { Timeout = EsperaMs });
            if (await actual.IsVisibleAsync())
                await actual.FillAsync(Ayudas.ContrasenaUsuariosPrueba);
            await BotonExacto(pagina, "Continuar").ClickAsync();
            await Expect(pagina.Locator("img.qr-2fa")).ToBeVisibleAsync(new() { Timeout = EsperaMs });
            clave = await LeerClaveDelQrAsync(pagina);
            await pagina.GetByLabel("Código de 6 dígitos generado por la app", new() { Exact = true })
                .FillAsync(await Ayudas.SiguienteCodigoTotpAsync(fixture.BaseUrl, correo, clave));
            await BotonExacto(pagina, "Activar autenticación en dos pasos").ClickAsync();
            await EsperarYDescargarCodigosAsync(pagina);
            await pagina.GetByRole(AriaRole.Link, new() { Name = "He guardado los códigos, continuar", Exact = true }).ClickAsync();
            if (await pagina.GetByLabel("Correo electrónico", new() { Exact = true }).IsVisibleAsync())
                throw new InvalidOperationException("Tras guardar los códigos se perdió la sesión y se volvió al formulario de acceso.");
            await Expect(pagina).ToHaveURLAsync(new Regex(@"^" + Regex.Escape(fixture.BaseUrl) + @"/(\?|$)"), new() { Timeout = EsperaMs });
        });

        await AceptarTerminosAsync(pagina);
        await Expect(NavegacionPrincipal(pagina)).ToBeVisibleAsync(new() { Timeout = EsperaMs });
        return clave;
    }

    private static async Task AceptarTerminosAsync(IPage pagina)
    {
        var terminos = pagina.GetByRole(AriaRole.Dialog, new() { Name = "Términos y Condiciones" });
        // El diálogo ya está en el HTML inicial. Blazor le da foco al conectar los eventos.
        await Expect(terminos.Locator(":focus")).ToBeVisibleAsync(new() { Timeout = EsperaMs });
        await terminos.GetByRole(AriaRole.Checkbox).CheckAsync();
        await terminos.GetByRole(AriaRole.Button, new() { Name = "Aceptar y continuar" }).ClickAsync();
        await Expect(terminos).ToBeHiddenAsync(new() { Timeout = EsperaMs });
    }

    private static async Task EsperarYDescargarCodigosAsync(IPage pagina)
    {
        var codigos = pagina.GetByRole(AriaRole.Heading, new() { Name = "3. Guarda tus códigos de recuperación", Exact = true });
        var errores = pagina.Locator(".alerta-login[role=alert], .acceso-alerta[role=alert], .validation-message")
            .Filter(new() { Visible = true });
        var acceso = pagina.GetByLabel("Correo electrónico", new() { Exact = true });
        var inicio = NavegacionPrincipal(pagina);
        var salidas = codigos.Or(errores).Or(acceso).Or(inicio).Filter(new() { Visible = true });
        await Expect(salidas).Not.ToHaveCountAsync(0, new() { Timeout = EsperaMs });
        if (await acceso.IsVisibleAsync())
            throw new InvalidOperationException("Al activar el segundo factor se volvió al inicio de sesión sin mostrar los códigos de recuperación.");
        if (await errores.CountAsync() > 0)
            throw new InvalidOperationException("La aplicación rechazó la activación del segundo factor.");
        if (!await codigos.IsVisibleAsync())
            throw new InvalidOperationException("Se llegó a Inicio sin mostrar los códigos de recuperación.");

        var descargar = pagina.GetByRole(AriaRole.Link, new() { Name = "Descargar en un fichero", Exact = true });
        var descarga = await pagina.RunAndWaitForDownloadAsync(() => descargar.ClickAsync());
        Assert.True(await descarga.FailureAsync() is null, "Falló la descarga de los códigos de recuperación.");
    }

    private static async Task<string> LeerClaveDelQrAsync(IPage pagina)
    {
        // El navegador decodifica el PNG a tamaño original. El QR es cuadrado y en blanco y negro.
        var imagen = await pagina.Locator("img.qr-2fa").EvaluateAsync<string>(
            """
            async imagen => {
                await imagen.decode();
                const lado = imagen.naturalWidth;
                const lienzo = document.createElement('canvas');
                lienzo.width = lienzo.height = lado;
                const dibujo = lienzo.getContext('2d');
                dibujo.drawImage(imagen, 0, 0);
                const pixeles = dibujo.getImageData(0, 0, lado, lado).data;
                let gris = '';
                for (let i = 0; i < pixeles.length; i += 4) gris += String.fromCharCode(pixeles[i]);
                return btoa(gris);
            }
            """);
        var pixeles = Convert.FromBase64String(imagen);
        var lado = (int)Math.Sqrt(pixeles.Length);
        var lector = new BarcodeReaderGeneric { Options = new DecodingOptions { PossibleFormats = [BarcodeFormat.QR_CODE] } };
        var codigo = lector.Decode(new RGBLuminanceSource(pixeles, lado, lado, RGBLuminanceSource.BitmapFormat.Gray8));
        if (!Uri.TryCreate(codigo?.Text, UriKind.Absolute, out var uri))
            throw new InvalidOperationException("No se pudo leer el QR del segundo factor.");
        return System.Web.HttpUtility.ParseQueryString(uri.Query)["secret"]
            ?? throw new InvalidOperationException("Falta la clave del autenticador en el QR.");
    }

    private static ILocator NavegacionPrincipal(IPage pagina) =>
        pagina.GetByRole(AriaRole.Navigation, new() { Name = "Navegación principal", Exact = true });

    private static ILocator BotonExacto(IPage pagina, string nombre) =>
        pagina.GetByRole(AriaRole.Button, new() { Name = nombre, Exact = true });

    private async Task AbrirGestionDeConcesionesAsync(IPage concedente)
    {
        await Ayudas.NavegarYEsperarAsync(concedente, $"{fixture.BaseUrl}/plataforma/conceder-aprovisionamiento");
        // Este título se pinta a la vez que la lista: con él, cero filas significa que no queda ninguna.
        await Expect(concedente.GetByRole(AriaRole.Heading, new() { Name = "Concesiones vigentes que puedes revocar", Exact = true }))
            .ToBeVisibleAsync(new() { Timeout = EsperaMs });
    }

    private static ILocator FilasDeConcesion(IPage concedente, Guid? concesion = null) =>
        concedente.GetByRole(AriaRole.Main).Locator("p")
            .Filter(new() { HasTextRegex = new Regex($@" · Concesión {concesion?.ToString() ?? @"[\da-f-]{36}"}\s*$") });

    /// <summary>Cada fila lleva su propio «Revocar»: con varias concesiones vigentes, el botón se busca dentro de la suya.</summary>
    private static Task PedirRevocacionAsync(IPage concedente, Guid concesion) =>
        FilasDeConcesion(concedente, concesion).Locator("xpath=..")
            .GetByRole(AriaRole.Button, new() { Name = "Revocar", Exact = true }).ClickAsync();

    private async Task RevocarConcesionesVigentesAsync(IPage concedente)
    {
        await AbrirGestionDeConcesionesAsync(concedente);
        var filas = await FilasDeConcesion(concedente).AllInnerTextsAsync();
        for (var quedan = filas.Count; quedan > 0; quedan--)
        {
            await PedirRevocacionAsync(concedente, Guid.Parse(filas[quedan - 1].Trim()[^36..]));
            await BotonExacto(concedente, "Confirmar revocación").ClickAsync();
            await Expect(concedente.GetByRole(AriaRole.Main).GetByRole(AriaRole.Status))
                .ToHaveTextAsync("Se ha revocado la concesión.", new() { Timeout = EsperaMs });
            await AbrirGestionDeConcesionesAsync(concedente);
            await Expect(FilasDeConcesion(concedente)).ToHaveCountAsync(quedan - 1, new() { Timeout = EsperaMs });
        }
    }

    private async Task CerrarSesionPrivilegiadaSiSigueAbiertaAsync(IPage beneficiario)
    {
        await Ayudas.NavegarYEsperarAsync(beneficiario, $"{fixture.BaseUrl}/");
        if (await SalirDeLaSesion(beneficiario).CountAsync() == 0)
            return;
        await SalirDeLaSesion(beneficiario).ClickAsync();
        await BotonExacto(beneficiario, "Cerrar la sesión de soporte").ClickAsync();
        await Expect(beneficiario.GetByRole(AriaRole.Region, new() { Name = "Sesión de soporte", Exact = true }).GetByRole(AriaRole.Status))
            .ToContainTextAsync("Sesión de soporte cerrada.", new() { Timeout = EsperaMs });
    }

    /// <summary>Deja la base como la espera el siguiente recorrido, sin tapar el fallo que trajo hasta aquí.</summary>
    private async Task LimpiarAprovisionamientoTrasFalloAsync(IPage concedente, IPage beneficiario)
    {
        foreach (var limpieza in new Func<Task>[]
                 {
                     () => CerrarSesionPrivilegiadaSiSigueAbiertaAsync(beneficiario),
                     () => RevocarConcesionesVigentesAsync(concedente),
                 })
        {
            try
            {
                await limpieza();
            }
            catch (Exception)
            {
                // El recorrido ya ha fallado: se informa de aquel fallo y no del de su limpieza.
            }
        }
    }

    private async Task RevocarYComprobarDenegacionAsync(IPage concedente, IPage beneficiario, Guid concesion)
    {
        await AbrirGestionDeConcesionesAsync(concedente);
        await PedirRevocacionAsync(concedente, concesion);
        var confirmar = BotonExacto(concedente, "Confirmar revocación");
        await Expect(confirmar).ToBeVisibleAsync(new() { Timeout = EsperaMs });
        var gestion = concedente.GetByRole(AriaRole.Main);
        await Expect(gestion).ToContainTextAsync($"Concesión {concesion}");

        // Mientras falta la confirmación, la otra cuenta aún puede elegir la concesión en una consulta nueva.
        var apertura = $"{fixture.BaseUrl}/plataforma/abrir-aprovisionamiento";
        await Ayudas.NavegarYEsperarAsync(beneficiario, apertura);
        var selector = beneficiario.GetByLabel("Organización", new() { Exact = true });
        var opcion = selector.Locator($"option[value^='{concesion:N}/']");
        await Expect(opcion).ToHaveCountAsync(1, new() { Timeout = EsperaMs });
        var valor = await opcion.GetAttributeAsync("value") ?? throw new InvalidOperationException("Falta la concesión de Aprovisionamiento.");
        await selector.SelectOptionAsync(valor);
        await beneficiario.GetByLabel("Motivo del acceso").FillAsync(MotivoAprovisionamiento);
        await beneficiario.GetByLabel("Duración en horas").FillAsync("1");
        var abrir = BotonExacto(beneficiario, "Abrir sesión");
        await Expect(abrir).ToBeEnabledAsync(new() { Timeout = EsperaMs });

        await confirmar.ClickAsync();
        await Expect(gestion.GetByRole(AriaRole.Status)).ToHaveTextAsync("Se ha revocado la concesión.", new() { Timeout = EsperaMs });

        // Enviar el formulario ya preparado obliga a comprobar la vigencia de nuevo al abrir la Sesión Privilegiada.
        await abrir.ClickAsync();
        await Expect(beneficiario).ToHaveURLAsync($"{apertura}?errorSoporte=SesionPrivilegiada.NoAbrible", new() { Timeout = EsperaMs });
        var pagina = beneficiario.GetByRole(AriaRole.Main);
        await Expect(pagina.GetByRole(AriaRole.Alert)).ToHaveTextAsync(
            "No se pudo abrir la sesión. Comprueba que la concesión siga vigente y vuelve a intentarlo.", new() { Timeout = EsperaMs });
        await Expect(pagina.GetByRole(AriaRole.Status)).ToContainTextAsync(
            "No tienes concesiones vigentes de Aprovisionamiento.", new() { Timeout = EsperaMs });
        await Expect(beneficiario.Locator("[data-tono=soporte]")).ToHaveCountAsync(0);
    }
}
