using System.Text.RegularExpressions;
using Microsoft.Playwright;
using ZXing;
using ZXing.Common;
using static Microsoft.Playwright.Assertions;

namespace CaeManager.E2ETests;

public partial class AccesoFisicoRecorridoE2ETests
{
    private const string CorreoSegundoActor = "aprovisionamiento.demo@caemanager.local";
    private const string MotivoAprovisionamiento = "Acreditar el CIF para la demostración";
    private const string ClienteEmpresarialDeltaSur = "Centros Delta Sur S.A.";
    private const string EmpresaPropiaTceDeltaSur = "Logística Delta Sur S.A.";

    [Fact]
    public async Task Tras_acreditar_el_CIF_y_vincular_el_contrato_el_primer_Administrador_del_Tenant_TEC_confirma_a_Delta_Sur_desde_Inicio()
    {
        await using var contextoTce = await fixture.Browser.NewContextAsync();
        await using var contextoConcedente = await fixture.Browser.NewContextAsync();
        await using var contextoBeneficiario = await fixture.Browser.NewContextAsync();
        await using var contextoTec = await fixture.Browser.NewContextAsync();
        await contextoConcedente.GrantPermissionsAsync(["clipboard-write", "clipboard-read"]);

        // Development siembra Delta Sur y la cuenta inicial de Plataforma. El segundo Actor de Plataforma
        // TALVEG necesita una cuenta distinta del mismo Tenant de origen, con su propio segundo factor.
        var concedente = await contextoConcedente.NewPageAsync();
        await Ayudas.IniciarSesionAsync(concedente, fixture.BaseUrl, Ayudas.EmailAdministrador, Ayudas.ContrasenaAdministrador);
        var beneficiario = await contextoBeneficiario.NewPageAsync();
        await PrepararActoresDePlataformaAsync(concedente, beneficiario);

        var cif = Ayudas.GenerarCifValido(9_871_204);
        var empresa = $"Climatización del Ebro {cif} S.L.";
        var organizacion = $"Climatización del Ebro {cif}";
        var correo = $"direccion.{cif}@caemanager.local";
        var tce = await EntrarAsync(contextoTce, "admin.deltasur.inbound@caemanager.local");
        var contrato = await CrearEmpresaYContratoAsync(tce, empresa, cif, correo);
        var enlace = await CrearOrganizacionAsync(concedente, organizacion, empresa, cif, correo);

        // Ya existe la Empresa propia con ese CIF. Aún falta acreditarlo para vincular el contrato.
        await IntentarVincularPorCifAsync(tce, cif);
        var sinCoincidencia = tce.Locator("[data-pieza=dialogo-vincular][data-fase=SinCoincidencia]");
        await Expect(sinCoincidencia).ToContainTextAsync(cif, new() { Timeout = EsperaMs });
        await Expect(BotonDelDialogo(tce, "Vincular contrato")).ToHaveCountAsync(0);
        await tce.Locator(".modal-pie").GetByRole(AriaRole.Button, new() { Name = "Cerrar", Exact = true }).ClickAsync();
        await Expect(sinCoincidencia).ToBeHiddenAsync();

        var concesion = await ConcederAprovisionamientoAsync(concedente, organizacion);
        await AcreditarYCerrarSesionAsync(beneficiario, concesion, organizacion, cif);
        await AbrirAsync(tce, "contratos");
        await tce.Locator($"tr[data-contrato='{contrato}']").GetByRole(AriaRole.Link, new() { Name = empresa, Exact = true }).ClickAsync();
        await IntentarVincularPorCifAsync(tce, cif);
        var vinculo = tce.GetByRole(AriaRole.Region, new() { Name = "Vínculo con la Empresa contratista", Exact = true });
        await EsperarEstadoVisibleAsync(vinculo, "Vinculado");
        await Expect(tce.Locator("[data-pieza=datos-contrato]")).ToContainTextAsync("Activo");

        var tec = await contextoTec.NewPageAsync();
        await ActivarCuentaConSegundoFactorAsync(tec, enlace, correo);
        await ConfirmarDeltaSurDesdeInicioAsync(tec, contrato);
    }

    private async Task ConfirmarDeltaSurDesdeInicioAsync(IPage tec, string contrato)
    {
        var aviso = tec.Locator("[data-pieza=banda]").Filter(new() { Has = tec.Locator("a[href='/inbound/mis-contratos-acceso']") });
        await Expect(aviso).ToContainTextAsync($"Puedes confirmar al Cliente {EmpresaPropiaTceDeltaSur} en", new() { Timeout = EsperaMs });
        await Expect(aviso).ToHaveAttributeAsync("data-tono", "neutro");
        await aviso.GetByRole(AriaRole.Link, new() { Name = "Mis contratos de acceso", Exact = true }).ClickAsync();

        var grupo = tec.GetByRole(AriaRole.Row, new() { Name = EmpresaPropiaTceDeltaSur });
        var nombre = grupo.GetByRole(AriaRole.Strong);
        await Expect(nombre).ToBeVisibleAsync(new() { Timeout = EsperaMs });
        await Expect(nombre).ToHaveTextAsync(EmpresaPropiaTceDeltaSur);
        await Expect(grupo).ToContainTextAsync("Cliente nuevo: sin confirmar", new() { Timeout = EsperaMs });
        var activo = tec.Locator($"tr[data-contrato='{contrato}'][data-estado=Activo]");
        await Expect(activo).ToContainTextAsync(CentroZaragoza);
        var confirmar = grupo.GetByRole(AriaRole.Button, new() { Name = "Confirmar Cliente", Exact = true });
        await confirmar.ClickAsync();
        await EsperarAvisoAsync(tec, $"Has confirmado a {EmpresaPropiaTceDeltaSur}.");
        await EsperarEstadoVisibleAsync(grupo, "Confirmado");
        await Expect(confirmar).ToHaveCountAsync(0);
        var estado = activo.GetByRole(AriaRole.Cell, new() { Name = "Activo", Exact = true });
        await Expect(estado).ToBeVisibleAsync();
        await Expect(estado).ToHaveTextAsync("Activo");

        await Ayudas.NavegarYEsperarAsync(tec, $"{fixture.BaseUrl}/");
        await Expect(tec.Locator(".inicio-indicador-sistema")).ToBeVisibleAsync(new() { Timeout = EsperaMs });
        await Expect(aviso).ToHaveCountAsync(0);
        await AbrirAsync(tec, "mis-contratos-acceso");
        await EsperarEstadoVisibleAsync(grupo, "Confirmado");
        await Expect(nombre).ToHaveTextAsync(EmpresaPropiaTceDeltaSur);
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

    private async Task PrepararActoresDePlataformaAsync(IPage concedente, IPage beneficiario)
    {
        await Ayudas.NavegarYEsperarAsync(concedente, $"{fixture.BaseUrl}/configuracion/plataforma");
        await BotonExacto(concedente, "Inicializar administración global").ClickAsync();
        var confirmacion = concedente.GetByRole(AriaRole.Dialog, new() { Name = "Confirmar el acto fundacional" });
        await confirmacion.GetByRole(AriaRole.Checkbox).CheckAsync();
        await BotonDelDialogo(concedente, "Sí, inicializar").ClickAsync();
        await Expect(concedente.GetByRole(AriaRole.Heading, new() { Name = "No hay nada que inicializar aquí" }))
            .ToBeVisibleAsync(new() { Timeout = EsperaMs });

        await Ayudas.NavegarYEsperarAsync(concedente, $"{fixture.BaseUrl}/usuarios");
        await BotonExacto(concedente, "+ Nuevo usuario").ClickAsync();
        var alta = concedente.GetByRole(AriaRole.Dialog, new() { Name = "Nuevo usuario", Exact = true });
        await alta.GetByLabel("Correo", new() { Exact = true }).FillAsync(CorreoSegundoActor);
        await alta.GetByLabel("Nombre completo").FillAsync("Eva Martín");
        await alta.GetByLabel("Rol", new() { Exact = true }).SelectOptionAsync("Administrador");
        await Ayudas.PulsarGuardarDelDrawerAsync(concedente, BotonDelDialogo(concedente, "Crear y enviar enlace"));
        var enlace = concedente.Locator(".enlace-activacion");
        await Expect(enlace).ToBeVisibleAsync(new() { Timeout = EsperaMs });
        await using var contextoActivacion = await fixture.Browser.NewContextAsync();
        var activacion = await contextoActivacion.NewPageAsync();
        var clave = await ActivarCuentaConSegundoFactorAsync(activacion, (await enlace.InnerTextAsync()).Trim(), CorreoSegundoActor);

        // La activación no acredita un inicio de sesión con TOTP reciente para abrir Aprovisionamiento.
        await TrazaAlFallar.IniciarSesionSinGrabarAsync(beneficiario.Context, async () =>
        {
            await beneficiario.GotoAsync($"{fixture.BaseUrl}/cuenta/iniciar-sesion");
            await beneficiario.Locator("#email").FillAsync(CorreoSegundoActor);
            await beneficiario.Locator("#password").FillAsync(Ayudas.ContrasenaUsuariosPrueba);
            await BotonExacto(beneficiario, "Iniciar sesión").ClickAsync();
            await Expect(beneficiario).ToHaveURLAsync(new Regex(@"/cuenta/verificar-2fa(\?|$)"), new() { Timeout = EsperaMs });
            await RellenarCodigoTotpAsync(beneficiario, CorreoSegundoActor, clave);
            await BotonExacto(beneficiario, "Verificar").ClickAsync();
            await Expect(beneficiario.Locator(".nav-principal")).ToBeVisibleAsync(new() { Timeout = EsperaMs });
        });
    }

    private async Task<string> CrearEmpresaYContratoAsync(IPage tce, string empresa, string cif, string correo)
    {
        await AbrirAsync(tce, "contratos");
        await tce.Locator(".cabecera-listado-primaria").GetByRole(AriaRole.Button, new() { Name = "Dar de alta", Exact = true }).ClickAsync();
        var alta = tce.GetByRole(AriaRole.Dialog);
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
        var opcionCentro = $"{CentroZaragoza} · {ClienteEmpresarialDeltaSur}";
        await centro.SelectOptionAsync(new SelectOptionValue { Label = opcionCentro });
        await Expect(centro.Locator("option:checked")).ToHaveTextAsync(opcionCentro);
        var hoy = Ayudas.HoyDeNegocio();
        await Ayudas.RellenarFechaAsync(alta.GetByLabel("Inicio", new() { Exact = true }), hoy);
        await Ayudas.RellenarFechaAsync(alta.GetByLabel("Fin", new() { Exact = true }), hoy.AddDays(30));
        await BotonDelDialogo(tce, "Continuar").ClickAsync();
        await BotonDelDialogo(tce, "Dar de alta contrato de acceso").ClickAsync();
        await Expect(alta).ToBeHiddenAsync(new() { Timeout = EsperaMs });
        var fila = tce.GetByRole(AriaRole.Row, new() { Name = empresa });
        await Expect(fila).ToContainTextAsync(CentroZaragoza, new() { Timeout = EsperaMs });
        await Expect(fila.GetByRole(AriaRole.Cell, new() { Name = "Activo", Exact = true })).ToBeVisibleAsync();
        var contrato = await fila.GetAttributeAsync("data-contrato") ?? throw new InvalidOperationException("Falta el identificador del contrato.");
        await fila.GetByRole(AriaRole.Link, new() { Name = empresa, Exact = true }).ClickAsync();
        await Expect(tce).ToHaveURLAsync($"{fixture.BaseUrl}/inbound/contratos/{contrato}");
        // La ficha muestra el Centro sin la razón social del Cliente empresarial que figura en el selector.
        var datos = tce.Locator("[data-pieza=datos-contrato]");
        await Expect(datos).ToContainTextAsync(CentroZaragoza, new() { Timeout = EsperaMs });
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
        await Expect(alta).ToContainTextAsync($"Ana Montes ({correo})");
        await Expect(alta.GetByRole(AriaRole.Status)).ToContainTextAsync("El CIF o NIF de la empresa contratista participante queda pendiente de registrar.");
        var enlace = alta.Locator(".alta-enlace");
        await Expect(enlace).ToBeVisibleAsync();
        await concedente.BringToFrontAsync();
        await BotonExacto(concedente, "Copiar").ClickAsync();
        await EsperarAvisoAsync(concedente, "Se ha copiado el enlace de activación.");
        var copiado = await concedente.EvaluateAsync<string>("navigator.clipboard.readText()");
        Assert.True(copiado == (await enlace.InnerTextAsync()).Trim(), "El portapapeles no contiene el enlace mostrado.");
        await BotonExacto(concedente, "Ocultar").ClickAsync();
        await Expect(enlace).ToHaveCountAsync(0);
        return copiado;
    }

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
        await concedente.GetByLabel("Cuenta de plataforma beneficiaria").SelectOptionAsync(new SelectOptionValue { Label = CorreoSegundoActor });
        await concedente.GetByLabel("Organización", new() { Exact = true }).SelectOptionAsync(new SelectOptionValue { Label = organizacion });
        await concedente.Locator("input[name=dias]").FillAsync("1");
        await concedente.GetByLabel("Motivo de la concesión").FillAsync(MotivoAprovisionamiento);
        await BotonExacto(concedente, "Revisar concesión").ClickAsync();
        await Expect(concedente.Locator(".gestion dl dd"))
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
        await beneficiario.Locator("input[name=horasDeVentana]").FillAsync("1");
        await BotonExacto(beneficiario, "Abrir sesión").ClickAsync();
        var salir = beneficiario.Locator("[data-tono=soporte]").GetByRole(AriaRole.Button, new() { Name = "Salir de la sesión", Exact = true });
        await Expect(salir).ToBeVisibleAsync(new() { Timeout = EsperaMs });

        await Ayudas.NavegarYEsperarAsync(beneficiario, $"{fixture.BaseUrl}/plataforma/inbound/acreditar-tenant-tec");
        await Expect(beneficiario.Locator("[data-campo=tenant]")).ToHaveTextAsync(organizacion);
        var campo = beneficiario.GetByLabel("CIF o NIF de la organización");
        await campo.FillAsync(cif);
        await campo.BlurAsync();
        await Expect(campo).ToHaveValueAsync(cif);
        await beneficiario.GetByRole(AriaRole.Checkbox, new() { Name = organizacion }).CheckAsync();
        await BotonExacto(beneficiario, "Acreditar empresa contratista").ClickAsync();
        var resultado = beneficiario.Locator("[data-estado=acreditada]");
        await Expect(resultado).ToContainTextAsync("Organización acreditada", new() { Timeout = EsperaMs });
        await Expect(resultado).ToContainTextAsync(organizacion);

        await salir.ClickAsync();
        await Expect(beneficiario).ToHaveURLAsync(new Regex(@"/configuracion/plataforma\?sesionParaCerrar=[\da-f-]+$"), new() { Timeout = EsperaMs });
        var sesion = beneficiario.Locator("section[aria-labelledby=sesion-soporte]");
        await Expect(sesion).ToContainTextAsync(tenantObjetivo.ToString(), new() { Timeout = EsperaMs });
        await Expect(sesion).ToContainTextAsync("Aprovisionamiento");
        await Expect(sesion).ToContainTextAsync(MotivoAprovisionamiento);
        await BotonExacto(beneficiario, "Cerrar la sesión de soporte").ClickAsync();
        var cierre = beneficiario.GetByRole(AriaRole.Region, new() { Name = "Sesión de soporte", Exact = true }).GetByRole(AriaRole.Status);
        await Expect(cierre).ToBeVisibleAsync(new() { Timeout = EsperaMs });
        await Expect(cierre).ToContainTextAsync("Sesión de soporte cerrada.");
        var identidad = beneficiario.GetByRole(AriaRole.Region, new() { Name = "Identidad con la que operas", Exact = true });
        await Expect(identidad.GetByRole(AriaRole.Definition).Filter(new() { Visible = true }))
            .ToContainTextAsync([new Regex("^Normal$")]);
        await Expect(salir).ToHaveCountAsync(0);
    }

    private async Task<string> ActivarCuentaConSegundoFactorAsync(IPage pagina, string enlace, string correo)
    {
        var destino = new Uri(enlace);
        Assert.Equal($"{fixture.BaseUrl}/cuenta/restablecer-contrasena", destino.GetLeftPart(UriPartial.Path));
        string clave = string.Empty;
        await TrazaAlFallar.IniciarSesionSinGrabarAsync(pagina.Context, async () =>
        {
            await pagina.GotoAsync(enlace);
            await pagina.Locator("#password-nueva").FillAsync(Ayudas.ContrasenaUsuariosPrueba);
            await pagina.Locator("#password-confirmar").FillAsync(Ayudas.ContrasenaUsuariosPrueba);
            await BotonExacto(pagina, "Guardar y entrar").ClickAsync();
            var titulo = pagina.GetByRole(AriaRole.Heading, new() { Name = "Contraseña actualizada", Exact = true });
            await Expect(titulo).ToBeVisibleAsync(new() { Timeout = EsperaMs });
            await Expect(titulo).ToHaveTextAsync("Contraseña actualizada");

            // El primer acceso lleva al alta del segundo factor antes de que exista la navegación principal.
            await pagina.GetByRole(AriaRole.Link, new() { Name = "Iniciar sesión", Exact = true }).ClickAsync();
            await pagina.Locator("#email").FillAsync(correo);
            await pagina.Locator("#password").FillAsync(Ayudas.ContrasenaUsuariosPrueba);
            await BotonExacto(pagina, "Iniciar sesión").ClickAsync();
            await Expect(pagina).ToHaveURLAsync(new Regex(@"/cuenta/configurar-2fa(\?|$)"), new() { Timeout = EsperaMs });
            await BotonExacto(pagina, "Continuar").ClickAsync();
            await Expect(pagina.Locator("img.qr-2fa")).ToBeVisibleAsync(new() { Timeout = EsperaMs });
            clave = await LeerClaveDelQrAsync(pagina);
            await RellenarCodigoTotpAsync(pagina, correo, clave);
            await BotonExacto(pagina, "Activar autenticación en dos pasos").ClickAsync();
            await EsperarYDescargarCodigosAsync(pagina);
            await pagina.GetByRole(AriaRole.Link, new() { Name = "He guardado los códigos, continuar" }).ClickAsync();
            await Expect(pagina).ToHaveURLAsync(new Regex(@"^" + Regex.Escape(fixture.BaseUrl) + @"/(\?|$)"), new() { Timeout = EsperaMs });
        });

        var terminos = pagina.GetByRole(AriaRole.Dialog, new() { Name = "Términos y Condiciones" });
        // El diálogo ya está en el HTML inicial. Blazor le da foco al conectar los eventos.
        await Expect(terminos.Locator(":focus")).ToBeVisibleAsync(new() { Timeout = EsperaMs });
        await terminos.GetByRole(AriaRole.Checkbox).CheckAsync();
        await terminos.GetByRole(AriaRole.Button, new() { Name = "Aceptar y continuar" }).ClickAsync();
        await Expect(terminos).ToBeHiddenAsync(new() { Timeout = EsperaMs });
        await Expect(pagina.Locator(".nav-principal")).ToBeVisibleAsync(new() { Timeout = EsperaMs });
        return clave;
    }

    private async Task RellenarCodigoTotpAsync(IPage pagina, string correo, string clave)
    {
        var codigo = await Ayudas.SiguienteCodigoTotpAsync(fixture.BaseUrl, correo, clave);
        try
        {
            await pagina.Locator("#codigo").FillAsync(codigo);
        }
        catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
        {
            // El registro de llamadas de FillAsync puede incluir el valor enviado.
            throw new InvalidOperationException("No se pudo rellenar el segundo factor.");
        }
    }

    private static async Task EsperarYDescargarCodigosAsync(IPage pagina)
    {
        var codigos = pagina.Locator("#codigos-recuperacion-titulo");
        var error = pagina.Locator(".alerta-login[role=alert], .acceso-alerta[role=alert], .validation-message").First;
        var acceso = pagina.Locator(".acceso-tarjeta #email");
        var inicio = pagina.Locator(".nav-principal");
        await codigos.Or(error).Or(acceso).Or(inicio).First.WaitForAsync(new() { Timeout = EsperaMs });
        if (await error.IsVisibleAsync())
            throw new InvalidOperationException($"Falló la activación del segundo factor. {await error.InnerTextAsync()}");
        if (await acceso.IsVisibleAsync())
            throw new InvalidOperationException("Al activar el segundo factor se volvió al inicio de sesión sin mostrar los códigos de recuperación.");
        if (!await codigos.IsVisibleAsync())
            throw new InvalidOperationException("Se llegó a Inicio sin mostrar los códigos de recuperación.");

        // El enlace de descarga contiene los códigos en el propio atributo href.
        try
        {
            var descarga = await pagina.RunAndWaitForDownloadAsync(() => pagina.Locator(".acciones-codigos a[download]").ClickAsync());
            Assert.True(await descarga.FailureAsync() is null, "Falló la descarga de los códigos de recuperación.");
        }
        catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
        {
            throw new InvalidOperationException("No se pudieron descargar los códigos de recuperación.");
        }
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
        var uri = new Uri(codigo?.Text ?? throw new InvalidOperationException("No se pudo leer el QR del segundo factor."));
        return System.Web.HttpUtility.ParseQueryString(uri.Query)["secret"]
            ?? throw new InvalidOperationException("Falta la clave del autenticador en el QR.");
    }

    private static ILocator BotonExacto(IPage pagina, string nombre) =>
        pagina.GetByRole(AriaRole.Button, new() { Name = nombre, Exact = true });
}
