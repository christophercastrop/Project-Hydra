using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace CaeManager.E2ETests;

public partial class AccesoFisicoRecorridoE2ETests
{
    private const string CentroTeruel = "Centro de cross-docking Teruel";
    private const string TrabajadoraTeruel = "Inés Valero Gil";
    private const string MotivoRechazo = "Falta la firma de la entidad formadora en la última página.";

    [Fact]
    public async Task Tras_subsanar_el_rechazo_se_registran_entrada_y_salida_y_al_finalizar_el_contrato_el_carne_deja_de_dar_acceso()
    {
        await using var contextoGestora = await fixture.Browser.NewContextAsync();
        await using var contextoMoncayo = await fixture.Browser.NewContextAsync(new() { AcceptDownloads = true });
        var gestora = await EntrarAsync(contextoGestora, EmailGestoraTce);
        var moncayo = await EntrarAsync(contextoMoncayo, EmailUsuarioMoncayo);

        // El par ya tiene confirmación y consentimiento. Teruel no tiene plantilla de Centro y su contrato sembrado no está vinculado.
        var (contrato, centro) = await CrearContratoDeTeruelAsync(gestora);
        await ExigirAlturaEnTeruelAsync(gestora);
        await DarDeAltaYAsignarAsync(moncayo, gestora, contrato);

        var hoy = Ayudas.HoyDeNegocio();
        var pendiente = await ConsultarAlturaAsync(moncayo, "Pendiente de subir");
        await SubirAlturaAsync(pendiente, moncayo, "altura-sin-firma.pdf", hoy.AddMonths(2));
        await AbrirDocumentoDeTeruelAsync(gestora, Altura);
        var rechazar = gestora.GetByRole(AriaRole.Button, new() { Name = "Rechazar", Exact = true });
        await rechazar.ClickAsync();
        await gestora.GetByRole(AriaRole.Combobox, new() { Name = "Motivo de rechazo" }).SelectOptionAsync("Firma o sello ausente");
        await gestora.GetByLabel("Qué tiene que corregir").FillAsync(MotivoRechazo);
        await rechazar.ClickAsync();
        await Expect(AvisoVeredicto(gestora)).ToContainTextAsync("Rechazado, vuelve a la Empresa contratista", new() { Timeout = EsperaMs });
        await EsperarVeredictoFirmeAsync(gestora);

        var rechazado = await ConsultarAlturaAsync(moncayo, "Rechazado");
        await Expect(rechazado).ToContainTextAsync($"Motivo: {MotivoRechazo}", new() { Timeout = EsperaMs });
        var vencimiento = hoy.AddMonths(4);
        await SubirAlturaAsync(rechazado, moncayo, "altura-firmada.pdf", vencimiento);

        // Los dos PDF de Empresa ya existen, pero sus evidencias de Zaragoza no acreditan el nuevo contrato.
        foreach (var tipo in new[] { SeguroResponsabilidadCivil, SeguridadSocial, Altura })
        {
            await AbrirDocumentoDeTeruelAsync(gestora, tipo);
            await gestora.GetByRole(AriaRole.Button, new() { Name = "Validar", Exact = true }).ClickAsync();
            await BotonDelDialogo(gestora, "Validar").ClickAsync();
            await Expect(AvisoVeredicto(gestora)).ToContainTextAsync("Validado tras confirmarlo", new() { Timeout = EsperaMs });
        }
        await EsperarVeredictoFirmeAsync(gestora);
        var validado = await ConsultarAlturaAsync(moncayo, "Validado");
        await Expect(validado).ToContainTextAsync($"hasta {vencimiento.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture)}", new() { Timeout = EsperaMs });
        await Expect(validado).Not.ToContainTextAsync(MotivoRechazo, new() { Timeout = EsperaMs });

        var token = await EmitirCarneDeTeruelAsync(gestora, moncayo, contrato, centro);
        await using var contextoAdministracion = await fixture.Browser.NewContextAsync();
        var administracion = await EntrarAsync(contextoAdministracion, "admin.deltasur.inbound@caemanager.local");
        await CambiarTeruelEnPorteriaAsync(administracion, asignar: true);
        try
        {
            await using var contextoPorteria = await fixture.Browser.NewContextAsync();
            var porteria = await EntrarAsync(contextoPorteria, EmailPorteriaTce);
            await RegistrarVisitaAsync(porteria, centro, token);
            await ComprobarRegistrosAsync(gestora, moncayo);
            await FinalizarYComprobarCierreAsync(gestora, moncayo, porteria, contrato, centro, token);
        }
        finally
        {
            await CambiarTeruelEnPorteriaAsync(administracion, asignar: false);
        }
    }

    private async Task<(string Contrato, string Centro)> CrearContratoDeTeruelAsync(IPage gestora)
    {
        const string notas = "Revisión de lucernarios en Teruel";
        await AbrirAsync(gestora, "contratos");
        await gestora.Locator("[data-keytip-contenedor=N]").GetByRole(AriaRole.Button, new() { Name = "Dar de alta" }).ClickAsync();
        var alta = gestora.GetByRole(AriaRole.Dialog);
        await alta.GetByLabel("Empresa contratista", new() { Exact = true }).SelectOptionAsync(
            new SelectOptionValue { Label = $"{EmpresaContratista} ({Ayudas.GenerarCifValido(8_300_001)})" });
        var contacto = alta.Locator("[data-pieza=contacto-contratista]");
        await contacto.GetByLabel("Nombre y apellidos").FillAsync("Ana Montes");
        await contacto.GetByLabel("Correo").FillAsync(EmailUsuarioMoncayo);
        await BotonDelDialogo(gestora, "Continuar").ClickAsync();
        var centros = await alta.GetByLabel("Centro", new() { Exact = true }).SelectOptionAsync(
            new SelectOptionValue { Label = $"{CentroTeruel} · Logística Delta Sur S.A." });
        var hoy = Ayudas.HoyDeNegocio();
        var fin = hoy.AddMonths(6);
        await Ayudas.RellenarFechaAsync(alta.GetByLabel("Inicio", new() { Exact = true }), hoy);
        await Ayudas.RellenarFechaAsync(alta.GetByLabel("Fin", new() { Exact = true }), fin);
        await alta.GetByLabel("Notas").FillAsync(notas);
        await BotonDelDialogo(gestora, "Continuar").ClickAsync();
        await BotonDelDialogo(gestora, "Dar de alta contrato de acceso").ClickAsync();
        await Expect(alta).ToBeHiddenAsync(new() { Timeout = EsperaMs });

        // El otro contrato activo de la misma Empresa en Teruel es indefinido, y otra Empresa contratista tiene uno con el mismo fin.
        var fila = gestora.GetByRole(AriaRole.Row, new() { Name = CentroTeruel })
            .Filter(new() { Has = gestora.GetByRole(AriaRole.Link, new() { Name = EmpresaContratista, Exact = true }) })
            .Filter(new() { Has = gestora.GetByRole(AriaRole.Cell, new() { Name = fin.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture) }) });
        await Expect(fila).ToContainTextAsync("Activo", new() { Timeout = EsperaMs });
        var id = await fila.GetAttributeAsync("data-contrato") ?? throw new InvalidOperationException("Falta el identificador del contrato.");
        await fila.GetByRole(AriaRole.Link, new() { Name = EmpresaContratista, Exact = true }).ClickAsync();
        await Expect(gestora.Locator("[data-pieza=notas-contrato]")).ToHaveTextAsync(notas, new() { Timeout = EsperaMs });
        await gestora.GetByRole(AriaRole.Button, new() { Name = "Vincular contrato" }).ClickAsync();
        await Expect(gestora.Locator("[data-pieza=dialogo-vincular][data-fase=Atajo]")).ToContainTextAsync(EmpresaContratista, new() { Timeout = EsperaMs });
        await BotonDelDialogo(gestora, "Vincular contrato").ClickAsync();
        await Expect(gestora.Locator("[data-pieza=vinculo-contrato]")).ToContainTextAsync("Vinculado", new() { Timeout = EsperaMs });
        return (id, Assert.Single(centros));
    }

    private async Task ExigirAlturaEnTeruelAsync(IPage gestora)
    {
        await AbrirAsync(gestora, "plantillas");
        await gestora.Locator("[data-keytip-contenedor=N]").GetByRole(AriaRole.Button, new() { Name = "Añadir" }).ClickAsync();
        var alta = gestora.GetByRole(AriaRole.Dialog);
        await alta.GetByRole(AriaRole.Radio, new() { Name = "Centro", Exact = true }).CheckAsync();
        await alta.GetByRole(AriaRole.Combobox).SelectOptionAsync(new SelectOptionValue { Label = CentroTeruel });
        await BotonDelDialogo(gestora, "Añadir").ClickAsync();
        await Expect(gestora.GetByRole(AriaRole.Heading, new() { Name = CentroTeruel })).ToBeVisibleAsync(new() { Timeout = EsperaMs });
        await gestora.GetByRole(AriaRole.Link, new() { Name = "Añadir", Exact = true }).ClickAsync();
        await alta.GetByRole(AriaRole.Searchbox).FillAsync(Altura);
        await alta.GetByRole(AriaRole.Option, new() { Name = Altura }).ClickAsync();
        await BotonDelDialogo(gestora, "Guardar").ClickAsync();
        await Expect(gestora.Locator("[data-requisito]")).ToContainTextAsync(Altura, new() { Timeout = EsperaMs });
    }

    private async Task DarDeAltaYAsignarAsync(IPage moncayo, IPage gestora, string contrato)
    {
        await Ayudas.NavegarYEsperarAsync(moncayo, $"{fixture.BaseUrl}/trabajadores");
        await moncayo.Locator("[data-keytip-contenedor=N]").GetByRole(AriaRole.Button, new() { Name = "+ Nuevo trabajador" }).ClickAsync();
        var alta = moncayo.GetByRole(AriaRole.Dialog);
        await Expect(alta.GetByLabel("Nombre", new() { Exact = true })).ToBeVisibleAsync(new() { Timeout = EsperaMs });
        var empresa = alta.GetByRole(AriaRole.Combobox, new() { Name = "Empresa" });
        if (await empresa.IsVisibleAsync())
            await empresa.SelectOptionAsync(new SelectOptionValue { Label = EmpresaContratista });
        else
            await Expect(alta).ToContainTextAsync(EmpresaContratista, new() { Timeout = EsperaMs });
        await alta.GetByLabel("Documento de identidad (DNI, NIE, TIE o pasaporte)").FillAsync(Ayudas.GenerarDniValido(88_100_973));
        await alta.GetByLabel("Nombre", new() { Exact = true }).FillAsync("Inés");
        await alta.GetByLabel("Apellidos").FillAsync("Valero Gil");
        await Ayudas.RellenarFechaAsync(alta.GetByLabel("Fecha de nacimiento"), new DateOnly(1992, 4, 17));
        await BotonDelDialogo(moncayo, "Guardar y terminar").ClickAsync();
        await Expect(alta).ToBeHiddenAsync(new() { Timeout = EsperaMs });

        await AbrirAsync(moncayo, "mis-contratos-acceso");
        var propio = moncayo.Locator($"[data-contrato='{contrato}'][data-estado=Activo]");
        await Expect(propio).ToContainTextAsync(CentroTeruel, new() { Timeout = EsperaMs });
        await propio.Locator("[data-enlace-contrato]").ClickAsync();
        await moncayo.GetByRole(AriaRole.Button, new() { Name = "Asignar Trabajadores" }).ClickAsync();
        await alta.GetByRole(AriaRole.Checkbox, new() { Name = $"Seleccionar a {TrabajadoraTeruel}" }).CheckAsync();
        await BotonDelDialogo(moncayo, "Asignar 1 Trabajador").ClickAsync();
        await Expect(moncayo.GetByRole(AriaRole.Row, new() { Name = TrabajadoraTeruel })).ToContainTextAsync("Pendiente de confirmar", new() { Timeout = EsperaMs });

        await AbrirTrabajadoresAsync(gestora, contrato);
        var fila = gestora.Locator("[data-pieza=asignaciones]").GetByRole(AriaRole.Row, new() { Name = TrabajadoraTeruel });
        await fila.GetByRole(AriaRole.Button, new() { Name = $"Confirmar asignación de {TrabajadoraTeruel}" }).ClickAsync();
        await Expect(fila).ToContainTextAsync("Confirmada", new() { Timeout = EsperaMs });
    }

    private async Task<ILocator> ConsultarAlturaAsync(IPage moncayo, string estado)
    {
        await AbrirAsync(moncayo, "requerimientos");
        var fila = moncayo.GetByRole(AriaRole.Row, new() { Name = TrabajadoraTeruel })
            .Filter(new() { Has = moncayo.GetByRole(AriaRole.Button, new() { Name = Altura, Exact = true }) });
        await Expect(fila).ToContainTextAsync(CentroTeruel, new() { Timeout = EsperaMs });
        await Expect(fila).ToContainTextAsync(estado, new() { Timeout = EsperaMs });
        return fila;
    }

    private static async Task SubirAlturaAsync(ILocator fila, IPage moncayo, string archivo, DateOnly vencimiento)
    {
        await fila.GetByRole(AriaRole.Button, new() { Name = "Subir", Exact = true }).ClickAsync();
        var subida = moncayo.GetByRole(AriaRole.Dialog);
        var pdf = Ayudas.GenerarPdfDePruebaEnDisco(archivo);
        try
        {
            await subida.GetByLabel("Arrastra aquí el archivo o selecciónalo").SetInputFilesAsync(pdf);
            await Expect(subida).ToContainTextAsync(Path.GetFileName(pdf), new() { Timeout = EsperaMs });
            await subida.GetByLabel("Fecha de emisión").FillAsync(Ayudas.HoyDeNegocio().AddDays(-5).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            await subida.GetByLabel("Fecha de vencimiento").FillAsync(vencimiento.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            await BotonDelDialogo(moncayo, "Subir").ClickAsync();
            await Expect(subida.GetByRole(AriaRole.Heading, new() { Name = "Documento subido" })).ToBeVisibleAsync(new() { Timeout = EsperaMs });
            await Expect(subida).ToContainTextAsync("Pendiente de validar", new() { Timeout = EsperaMs });
        }
        finally
        {
            File.Delete(pdf);
        }
    }

    private async Task AbrirDocumentoDeTeruelAsync(IPage gestora, string tipo)
    {
        await AbrirAsync(gestora, "validacion");
        await gestora.GetByRole(AriaRole.Button, new() { Name = "Sin agrupar", Exact = true }).ClickAsync();
        var fila = gestora.GetByRole(AriaRole.Row, new() { Name = tipo })
            .Filter(new() { Has = gestora.GetByRole(AriaRole.Cell, new() { Name = CentroTeruel, Exact = true }) });
        await fila.GetByRole(AriaRole.Link, new() { Name = tipo == Altura ? TrabajadoraTeruel : EmpresaContratista }).ClickAsync();
        await Expect(gestora.GetByRole(AriaRole.Region, new() { Name = "Documento", Exact = true })).ToContainTextAsync(tipo, new() { Timeout = EsperaMs });
        await gestora.GetByLabel("Al terminar, pasar al siguiente").UncheckAsync();
    }

    private static ILocator AvisoVeredicto(IPage gestora) =>
        gestora.GetByRole(AriaRole.Status).Filter(new() { Has = gestora.GetByRole(AriaRole.Button, new() { Name = "Deshacer" }) });

    private async Task EsperarVeredictoFirmeAsync(IPage gestora)
    {
        await Expect(AvisoVeredicto(gestora)).ToBeHiddenAsync(new() { Timeout = EsperaMs });
        // La lectura de la cola materializa las decisiones cuyo plazo de Deshacer ya venció.
        await AbrirAsync(gestora, "validacion");
        await Expect(gestora.GetByRole(AriaRole.Button, new() { Name = "Sin agrupar", Exact = true })).ToBeVisibleAsync(new() { Timeout = EsperaMs });
    }

    private async Task<string> EmitirCarneDeTeruelAsync(IPage gestora, IPage moncayo, string contrato, string centro)
    {
        await AbrirAsync(gestora, $"centros/{centro}");
        var aptitud = gestora.Locator("[data-pieza=aptos-hoy]").GetByRole(AriaRole.Row, new() { Name = TrabajadoraTeruel });
        await Expect(aptitud).ToContainTextAsync("Puede entrar hoy", new() { Timeout = EsperaMs });
        await Expect(aptitud).ToContainTextAsync("Todo validado", new() { Timeout = EsperaMs });

        await AbrirTrabajadoresAsync(gestora, contrato);
        var fila = gestora.Locator("[data-pieza=credenciales-contrato]").GetByRole(AriaRole.Row, new() { Name = TrabajadoraTeruel });
        await fila.GetByRole(AriaRole.Button, new() { Name = "Emitir credencial" }).ClickAsync();
        await BotonDelDialogo(gestora, "Emitir credencial").ClickAsync();
        await Expect(gestora.Locator("[data-pieza=credencial-emitida]")).ToContainTextAsync(TrabajadoraTeruel, new() { Timeout = EsperaMs });

        await AbrirAsync(moncayo, "credenciales");
        var carne = moncayo.GetByRole(AriaRole.Row, new() { Name = TrabajadoraTeruel });
        await Expect(carne).ToContainTextAsync(CentroTeruel, new() { Timeout = EsperaMs });
        return await LeerQrAsync(moncayo, carne);
    }

    private async Task CambiarTeruelEnPorteriaAsync(IPage administracion, bool asignar)
    {
        await Ayudas.NavegarYEsperarAsync(administracion, $"{fixture.BaseUrl}/usuarios");
        var cuenta = administracion.GetByRole(AriaRole.Row, new() { Name = EmailPorteriaTce });
        await cuenta.GetByRole(AriaRole.Button, new() { Name = "Más acciones" }).ClickAsync();
        await cuenta.GetByRole(AriaRole.Menuitem, new() { Name = "Asignar Centros" }).ClickAsync();
        await Expect(administracion.GetByRole(AriaRole.Checkbox, new() { Name = CentroZaragoza })).ToBeCheckedAsync(new() { Timeout = EsperaMs });
        var teruel = administracion.GetByRole(AriaRole.Checkbox, new() { Name = CentroTeruel });
        await Expect(teruel).ToBeCheckedAsync(new() { Checked = !asignar, Timeout = EsperaMs });
        await teruel.SetCheckedAsync(asignar);
        await BotonDelDialogo(administracion, "Guardar").ClickAsync();
        await administracion.WaitForURLAsync($"{fixture.BaseUrl}/usuarios", new() { Timeout = EsperaMs });
    }

    private async Task RegistrarVisitaAsync(IPage porteria, string centro, string token)
    {
        var resultado = await LeerEnPorteriaAsync(porteria, centro, token);
        await Expect(resultado).ToHaveAttributeAsync("data-estado", "verde", new() { Timeout = EsperaMs });
        await Expect(resultado.Locator("[data-dato=nombre]")).ToHaveTextAsync(TrabajadoraTeruel, new() { Timeout = EsperaMs });
        var confirmacion = porteria.Locator("[data-pieza=porteria-confirmacion]");
        await porteria.Locator("[data-accion=registrar-entrada]").ClickAsync();
        await Expect(confirmacion).ToHaveTextAsync($"Entrada de {TrabajadoraTeruel} registrada.", new() { Timeout = EsperaMs });

        await LeerEnPorteriaAsync(porteria, centro, token);
        await porteria.Locator("[data-accion=registrar-salida]").ClickAsync();
        await Expect(confirmacion).ToHaveTextAsync($"Salida de {TrabajadoraTeruel} registrada.", new() { Timeout = EsperaMs });
    }

    private async Task ComprobarRegistrosAsync(IPage gestora, IPage moncayo)
    {
        await AbrirAsync(gestora, "bitacora");
        var registro = gestora.GetByRole(AriaRole.Row, new() { Name = TrabajadoraTeruel });
        await Expect(registro).ToContainTextAsync(CentroTeruel, new() { Timeout = EsperaMs });
        await Expect(registro).ToContainTextAsync(EmpresaContratista, new() { Timeout = EsperaMs });
        var horas = registro.GetByRole(AriaRole.Cell, new() { NameRegex = new Regex(@"^\d{2}:\d{2}$") });
        await Expect(horas).ToHaveCountAsync(2, new() { Timeout = EsperaMs });
        var entradaYSalida = await horas.AllInnerTextsAsync();

        await AbrirAsync(moncayo, "mis-ingresos");
        var propio = moncayo.GetByRole(AriaRole.Row, new() { Name = TrabajadoraTeruel });
        await Expect(propio).ToContainTextAsync(CentroTeruel, new() { Timeout = EsperaMs });
        // Ambas vistas dan la hora peninsular. La salida puede ser de otro día si se cruza la medianoche.
        var marcas = propio.GetByRole(AriaRole.Cell, new() { Name = "Portería" });
        var esperadas = entradaYSalida.Select(hora => new Regex(@"^\d{2}\x2F\d{2}\x2F\d{4} · " + hora + @"\s*Portería$"));
        await Expect(marcas).ToHaveTextAsync(esperadas, new() { UseInnerText = true, Timeout = EsperaMs });
    }

    private async Task FinalizarYComprobarCierreAsync(IPage gestora, IPage moncayo, IPage porteria, string contrato, string centro, string token)
    {
        // Tras la salida todavía puede volver a entrar. Solo cambia el estado del contrato entre las dos lecturas.
        var antes = await LeerEnPorteriaAsync(porteria, centro, token);
        await Expect(antes).ToHaveAttributeAsync("data-estado", "verde", new() { Timeout = EsperaMs });
        await Expect(porteria.Locator("[data-accion=registrar-entrada]")).ToBeEnabledAsync(new() { Timeout = EsperaMs });

        await AbrirAsync(gestora, $"contratos/{contrato}");
        await gestora.GetByRole(AriaRole.Button, new() { Name = "Finalizar", Exact = true }).ClickAsync();
        await BotonDelDialogo(gestora, "Finalizar").ClickAsync();
        await Expect(gestora.Locator("[data-pieza=datos-contrato]")).ToContainTextAsync("Finalizado", new() { Timeout = EsperaMs });

        var resultado = await LeerEnPorteriaAsync(porteria, centro, token);
        await Expect(resultado).ToHaveAttributeAsync("data-estado", "rojo", new() { Timeout = EsperaMs });
        await Expect(porteria.Locator("[data-accion=registrar-entrada]")).ToHaveCountAsync(0, new() { Timeout = EsperaMs });

        await AbrirAsync(moncayo, "mis-contratos-acceso");
        var finalizado = moncayo.Locator($"[data-contrato='{contrato}'][data-estado=Finalizado]");
        await Expect(finalizado).ToContainTextAsync(CentroTeruel, new() { Timeout = EsperaMs });
        await Expect(finalizado).ToContainTextAsync("Finalizado", new() { Timeout = EsperaMs });
    }
}
