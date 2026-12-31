using System.Globalization;
using System.Text.RegularExpressions;
using CaeManager.Infrastructure.Persistence.Seed;
using Microsoft.Playwright;
using PdfSharp.Pdf.IO;
using static Microsoft.Playwright.Assertions;

namespace CaeManager.E2ETests;

public partial class AccesoFisicoRecorridoE2ETests
{
    private const string CentroTeruel = "Centro de cross-docking Teruel";
    private const string TrabajadoraTeruel = "Inés Valero Gil";
    private const string FaltaFirma = "Falta la firma o el sello";
    private const string ExplicacionFirma = "Debe firmar la entidad formadora en la última página.";
    private const string MotivoSeguro = "Falta la póliza con cobertura de 600.000 € por siniestro.";
    private const string CriterioSeguro = "Cobertura mínima de 600.000 € por siniestro.";

    [Fact]
    public async Task Tras_subsanar_el_documento_incompleto_se_registran_entrada_y_salida_y_al_finalizar_el_contrato_el_carne_deja_de_dar_acceso()
    {
        // Decide documentos: sin lector de PDF el visor no los pide, y sin recibirlos no se puede decidir.
        await using var navegadorConLector = await fixture.LanzarChromiumConLectorDePdfAsync();
        await using var contextoGestora = await navegadorConLector.NewContextAsync();
        await using var contextoMoncayo = await fixture.Browser.NewContextAsync(new() { AcceptDownloads = true });
        var gestora = await EntrarAsync(contextoGestora, EmailGestoraTce);
        var moncayo = await EntrarAsync(contextoMoncayo, EmailUsuarioMoncayo);

        await ComprobarLecturaAsync(moncayo, EmpresaPropiaTceDeltaSur, CentroZaragoza);

        // Teruel no tiene plantilla de Centro y su contrato sembrado no está vinculado.
        var (contrato, centro) = await CrearContratoDeTeruelAsync(gestora);
        await ExigirAlturaEnTeruelAsync(gestora);
        await PublicarYAcusarAsync(gestora, moncayo, CentroTeruel, "Normas de acceso", "Otra instrucción");
        await DarDeAltaYAsignarAsync(moncayo, gestora, contrato);

        var hoy = Ayudas.HoyDeNegocio();
        await RenovarDocumentosDeEmpresaAsync(gestora, moncayo, hoy);
        var pendiente = await ConsultarAlturaAsync(moncayo, "Pendiente de subir");
        await SubirDocumentoAsync(pendiente, moncayo, PdfDemo("altura-sin-firma.pdf", "Altura sin firma"), hoy.AddDays(-5), hoy.AddMonths(2));
        await AbrirDocumentoAsync(gestora, CentroTeruel, Altura, TrabajadoraTeruel);
        var urlAltura = gestora.Url;
        // Con el paso al siguiente, el aviso sigue ahí con el nombre del documento decidido y «Deshacer» vuelve a él.
        await gestora.GetByLabel("Al terminar, pasar al siguiente").CheckAsync();
        await MarcarIncompletoAsync(gestora);
        await Expect(gestora).Not.ToHaveURLAsync(urlAltura, new() { Timeout = EsperaMs });
        await Expect(BotonMarcarIncompleto(gestora)).ToBeVisibleAsync(new() { Timeout = EsperaMs });
        var referencia = Guid.Parse(contrato).ToString("N")[^8..];
        var nombreDecision = $"{TrabajadoraTeruel} · {Altura} · {CentroTeruel} · Contrato {referencia}";
        await Expect(AvisoVeredicto(gestora)).ToContainTextAsync(nombreDecision);
        await AvisoVeredicto(gestora).GetByRole(AriaRole.Button, new() { Name = "Deshacer" }).ClickAsync();
        await Expect(gestora).ToHaveURLAsync(urlAltura, new() { Timeout = EsperaMs });
        // La dirección cambia antes que la ficha: se espera a la suya para no actuar sobre la anterior.
        await Expect(gestora.GetByRole(AriaRole.Region, new() { Name = "Datos a verificar", Exact = true }))
            .ToContainTextAsync(TrabajadoraTeruel, new() { Timeout = EsperaMs });
        await Expect(gestora.Locator(".vd-pendientes-boton .vd-requerimiento")).ToHaveTextAsync(Altura, new() { Timeout = EsperaMs });
        await Expect(gestora.GetByRole(AriaRole.Region, new() { Name = "Documento", Exact = true })
            .GetByRole(AriaRole.Group, new() { Name = Altura, Exact = true })).ToBeVisibleAsync(new() { Timeout = EsperaMs });
        await Expect(BotonMarcarIncompleto(gestora)).ToBeEnabledAsync(new() { Timeout = EsperaMs });
        await gestora.GetByLabel("Al terminar, pasar al siguiente").UncheckAsync();

        await MarcarIncompletoAsync(gestora);
        await AvisoVeredicto(gestora).GetByRole(AriaRole.Button, new() { Name = "Deshacer" }).ClickAsync();
        await Expect(AvisoVeredicto(gestora)).ToBeHiddenAsync(new() { Timeout = EsperaMs });
        await Expect(BotonMarcarIncompleto(gestora), "Tras pulsar «Deshacer», «Marcar documento incompleto» debe volver a estar habilitado.")
            .ToBeEnabledAsync(new() { Timeout = EsperaMs });

        // Volver a abrir desde la cola comprueba que se recuperó el mismo documento del contrato.
        await AbrirDocumentoAsync(gestora, CentroTeruel, Altura, TrabajadoraTeruel);
        await Expect(gestora).ToHaveURLAsync(urlAltura, new() { Timeout = EsperaMs });
        var sinVeredicto = await ConsultarAlturaAsync(moncayo, "Pendiente de validar");
        await Expect(sinVeredicto).Not.ToContainTextAsync("Rechazado");
        await Expect(sinVeredicto).Not.ToContainTextAsync("Incompleto");
        // Las filas no llevan motivos: donde podría quedar uno es en la ficha.
        await sinVeredicto.GetByRole(AriaRole.Button, new() { Name = Altura, Exact = true }).ClickAsync();
        var ficha = moncayo.GetByRole(AriaRole.Dialog);
        await Expect(ficha).ToContainTextAsync("Pendiente de validar", new() { Timeout = EsperaMs });
        await Expect(ficha).Not.ToContainTextAsync("Motivo:");
        await Expect(ficha).Not.ToContainTextAsync(FaltaFirma);

        // La decisión se aplica a su hora aunque ya se vea otro documento.
        await gestora.GetByLabel("Al terminar, pasar al siguiente").CheckAsync();
        await MarcarIncompletoAsync(gestora);
        await Expect(gestora).Not.ToHaveURLAsync(urlAltura, new() { Timeout = EsperaMs });
        await Expect(gestora.Locator(".anfitrion-toasts"))
            .ToContainTextAsync($"{nombreDecision}. La decisión ya está aplicada.", new() { Timeout = EsperaMs });
        await EsperarVeredictoFirmeAsync(gestora);
        var incompleto = await ConsultarAlturaAsync(moncayo, "Incompleto");
        var vencimiento = hoy.AddMonths(4);
        await SubirDocumentoAsync(incompleto, moncayo, PdfDemo("altura-firmada.pdf", "Altura con firma simulada"), hoy.AddDays(-5), vencimiento,
            motivo: $"{FaltaFirma}. {ExplicacionFirma}");

        await ValidarDocumentosDeTeruelAsync(gestora, hoy);
        var validado = await ConsultarAlturaAsync(moncayo, "Validado");
        await Expect(validado.Locator("td[data-celda=vence]")).ToContainTextAsync(Fecha(vencimiento), new() { Timeout = EsperaMs });
        await Expect(validado).Not.ToContainTextAsync(ExplicacionFirma, new() { Timeout = EsperaMs });
        await Expect(validado).Not.ToContainTextAsync(FaltaFirma, new() { Timeout = EsperaMs });
        await ComprobarDocumentosDeEmpresaAsync(moncayo, hoy, "Validado");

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
        var hoy = Ayudas.HoyDeNegocio();
        var (id, centro) = await DarDeAltaEnTeruelAsync(gestora, hoy, hoy.AddMonths(6), notas);
        await AltaContratoE2E.AbrirFichaAsync(gestora.Locator($"tr[data-contrato='{id}']"));
        await Expect(gestora.Locator("[data-pieza=notas-contrato]")).ToHaveTextAsync(notas, new() { Timeout = EsperaMs });
        await gestora.GetByRole(AriaRole.Button, new() { Name = "Vincular contrato" }).ClickAsync();
        await Expect(gestora.Locator("[data-pieza=dialogo-vincular][data-fase=Atajo]")).ToContainTextAsync(EmpresaContratista, new() { Timeout = EsperaMs });
        await BotonDelDialogo(gestora, "Vincular contrato").ClickAsync();
        await Expect(gestora.Locator("[data-pieza=vinculo-contrato]")).ToContainTextAsync("Vinculado", new() { Timeout = EsperaMs });
        return (id, centro);
    }

    private async Task<(string Contrato, string Centro)> DarDeAltaEnTeruelAsync(IPage gestora, DateOnly hoy, DateOnly fin, string notas)
    {
        await AbrirAsync(gestora, "contratos");
        var alta = await AltaContratoE2E.AbrirAsync(gestora);
        await AltaContratoE2E.ElegirEmpresaAsync(alta, EmpresaContratista);
        await AltaContratoE2E.RellenarContactoAsync(alta, "Ana Montes", EmailUsuarioMoncayo);
        await AltaContratoE2E.ContinuarAlContratoAsync(alta);
        // Moncayo ya tiene un contrato en vigor en Teruel: el nombre los distingue y aquí es obligatorio.
        var centro = await AltaContratoE2E.TerminarAsync(alta, CentroTeruel, hoy, fin, nombre: notas, notas: notas);

        var fila = FilaDeMoncayo(gestora, CentroTeruel, $"{Fecha(hoy)} – {Fecha(fin)}");
        await Expect(fila).ToContainTextAsync("Activo", new() { Timeout = EsperaMs });
        return (await IdContratoAsync(fila), centro);
    }

    private async Task ComprobarLecturaAsync(IPage tec, string cliente, string centro)
    {
        await AbrirAsync(tec, "quien-lee");
        var autorizacion = tec.Locator(".ql-autorizacion-cabecera [data-pieza=pastilla]");
        await Expect(autorizacion).ToBeVisibleAsync(new() { Timeout = EsperaMs });
        await Expect(autorizacion).ToHaveTextAsync("Concedida");

        var empresa = BotonExacto(tec, cliente);
        var fila = tec.GetByRole(AriaRole.Row).Filter(new() { Has = empresa });
        await Expect(empresa).ToBeVisibleAsync(new() { Timeout = EsperaMs });
        await Expect(fila).ToContainTextAsync(centro, new() { UseInnerText = true });
        var lectura = fila.Locator("[data-pieza=pastilla]");
        await Expect(lectura).ToBeVisibleAsync();
        await Expect(lectura).ToHaveTextAsync("Puede leer");
    }

    private static async Task<string> IdContratoAsync(ILocator fila) =>
        await fila.GetAttributeAsync("data-contrato", new() { Timeout = EsperaMs })
            ?? throw new InvalidOperationException("Falta el identificador del contrato.");

    private static ILocator FilaDeMoncayo(IPage gestora, string centro, string? vigencia = null)
    {
        var filas = AltaContratoE2E.Filas(gestora, EmpresaContratista, centro);
        return vigencia is null ? filas : filas.Filter(new() { Has = gestora.GetByRole(AriaRole.Cell, new() { Name = vigencia }) });
    }

    private static async Task ComprobarFilaAsync(ILocator fila, string id, string estado)
    {
        await Expect(fila).ToHaveAttributeAsync("data-contrato", id, new() { Timeout = EsperaMs });
        await AltaContratoE2E.EsperarEstadoAsync(fila, estado);
    }

    [Fact]
    public async Task La_Gestora_CAE_del_Tenant_TCE_busca_por_CIF_y_razon_social_y_finaliza_solo_el_contrato_de_Teruel_con_fin()
    {
        await using var contexto = await fixture.Browser.NewContextAsync();
        var paso = "Dar de alta el contrato de Teruel con fecha de fin";
        var limpiezas = new List<Func<Task>>();
        await RecorridoInbound.EjecutarAsync(async () =>
        {
            var gestora = await EntrarAsync(contexto, EmailGestoraTce);
            var hoy = Ayudas.HoyDeNegocio();
            var fin = hoy.AddMonths(5);
            var vigencia = $"{Fecha(hoy)} – {Fecha(fin)}";
            var notas = $"Inspección de canalones en Teruel {Guid.NewGuid():N}";
            var (id, _) = await DarDeAltaEnTeruelAsync(gestora, hoy, fin, notas);
            limpiezas.Add(async () =>
            {
                // Un contrato ya iniciado solo se puede cerrar. La fixture retira su historial con la base de la colección.
                paso = "Cerrar el contrato de prueba si el recorrido se interrumpió";
                await AbrirAsync(gestora, $"contratos/{id}");
                await Expect(gestora.Locator("[data-pieza=notas-contrato]")).ToHaveTextAsync(notas, new() { Timeout = EsperaMs });
                if (await gestora.GetByRole(AriaRole.Button, new() { Name = "Finalizar", Exact = true }).IsVisibleAsync())
                    await FinalizarContratoAsync(gestora);
                else
                    await Expect(gestora.Locator("[data-pieza=datos-contrato]")).ToContainTextAsync("Finalizado", new() { Timeout = EsperaMs });
            });

            var buscador = gestora.Locator("[data-filtro-pantalla]");
            var otras = gestora.Locator("tr[data-contrato]").Filter(new()
            {
                HasNot = gestora.GetByRole(AriaRole.Cell, new() { Name = EmpresaContratista }),
            });
            var nuevo = FilaDeMoncayo(gestora, CentroTeruel, vigencia);
            var indefinido = FilaDeMoncayo(gestora, CentroTeruel, "Desde");
            var zaragoza = FilaDeMoncayo(gestora, CentroZaragoza);

            async Task BuscarAsync(string texto)
            {
                // Cada búsqueda parte de la lista sin filtrar para detectar si se ignora el criterio.
                await Expect(buscador).ToHaveValueAsync(string.Empty, new() { Timeout = EsperaMs });
                await Expect(otras).Not.ToHaveCountAsync(0, new() { Timeout = EsperaMs });
                await buscador.FillAsync(texto);
                await Expect(otras).ToHaveCountAsync(0, new() { Timeout = EsperaMs });
            }

            paso = "Filtrar por el CIF de la Empresa contratista principal";
            var cif = Ayudas.GenerarCifValido(8_300_001);
            await BuscarAsync(cif);
            paso = "Identificar los contratos sembrados de Zaragoza y Teruel";
            var idIndefinido = await IdContratoAsync(indefinido);
            var idZaragoza = await IdContratoAsync(zaragoza);

            async Task ComprobarListaAsync(string estadoNuevo)
            {
                await ComprobarFilaAsync(nuevo, id, estadoNuevo);
                await ComprobarFilaAsync(indefinido, idIndefinido, "Activo");
                await ComprobarFilaAsync(zaragoza, idZaragoza, "Activo");
            }

            await ComprobarListaAsync("Activo");
            paso = "Filtrar por la razón social de la Empresa contratista";
            await buscador.FillAsync(string.Empty);
            await BuscarAsync(EmpresaContratista);
            await ComprobarListaAsync("Activo");

            paso = "Abrir y cotejar el contrato de Teruel con las fechas del alta";
            await AltaContratoE2E.AbrirFichaAsync(nuevo);
            await Expect(gestora).ToHaveURLAsync($"{fixture.BaseUrl}/inbound/contratos/{id}", new() { Timeout = EsperaMs });
            var datos = gestora.Locator("[data-pieza=datos-contrato]");
            await Expect(datos).ToContainTextAsync(cif, new() { Timeout = EsperaMs });
            await Expect(datos).ToContainTextAsync(CentroTeruel);
            await Expect(datos).ToContainTextAsync(vigencia);
            await Expect(gestora.Locator("[data-pieza=notas-contrato]")).ToHaveTextAsync(notas);

            paso = "Finalizar solo el contrato de prueba";
            await FinalizarContratoAsync(gestora);
            limpiezas.Clear();
            paso = "Comprobar el cierre y los contratos activos al reabrir la lista del Tenant TCE";
            await AbrirAsync(gestora, "contratos");
            await BuscarAsync(cif);
            await ComprobarListaAsync("Finalizado");
        }, () => paso, limpiezas);
    }

    private Task ExigirAlturaEnTeruelAsync(IPage gestora) => CrearPlantillaDeCentroAsync(gestora, CentroTeruel, Altura);

    private async Task CrearPlantillaDeCentroAsync(IPage gestora, string centro, params string[] tipos)
    {
        await AbrirAsync(gestora, "plantillas");
        await gestora.Locator("[data-keytip-contenedor=N]").GetByRole(AriaRole.Button, new() { Name = "Añadir" }).ClickAsync();
        var alta = gestora.GetByRole(AriaRole.Dialog);
        await alta.GetByRole(AriaRole.Radio, new() { Name = "Centro", Exact = true }).CheckAsync();
        await alta.GetByRole(AriaRole.Combobox).SelectOptionAsync(new SelectOptionValue { Label = centro });
        await BotonDelDialogo(gestora, "Añadir").ClickAsync();
        await Expect(gestora.GetByRole(AriaRole.Heading, new() { Name = centro })).ToBeVisibleAsync(new() { Timeout = EsperaMs });
        await gestora.GetByRole(AriaRole.Link, new() { Name = "Añadir", Exact = true }).ClickAsync();
        var requisitos = gestora.Locator("[data-requisito]");
        foreach (var tipo in tipos)
        {
            // El primero se añade desde el enlace de la plantilla, que ya trae el panel abierto.
            if (tipo != tipos[0])
                await gestora.Locator("[data-keytip-contenedor=N]").GetByRole(AriaRole.Button, new() { Name = "Añadir requisito", Exact = true }).ClickAsync();
            await alta.Locator("#cfg-elegir").ClickAsync();
            await alta.GetByRole(AriaRole.Searchbox).FillAsync(tipo);
            await alta.GetByRole(AriaRole.Option, new() { Name = tipo }).ClickAsync();
            await BotonDelDialogo(gestora, "Guardar").ClickAsync();
            await Expect(alta).ToBeHiddenAsync(new() { Timeout = EsperaMs });
            await Expect(requisitos).ToHaveCountAsync(Array.IndexOf(tipos, tipo) + 1, new() { Timeout = EsperaMs });
        }
        await Expect(requisitos).ToContainTextAsync(tipos, new() { Timeout = EsperaMs });
    }

    private async Task DarDeAltaTrabajadorAsync(IPage tec, string razonSocial, string dni, string nombre, string apellidos)
    {
        await Ayudas.NavegarYEsperarAsync(tec, $"{fixture.BaseUrl}/trabajadores");
        await tec.Locator("[data-keytip-contenedor=N]").GetByRole(AriaRole.Button, new() { Name = "+ Nuevo trabajador" }).ClickAsync();
        var alta = tec.GetByRole(AriaRole.Dialog);
        await Expect(alta.GetByLabel("Nombre", new() { Exact = true })).ToBeVisibleAsync(new() { Timeout = EsperaMs });
        var empresa = alta.GetByRole(AriaRole.Combobox, new() { Name = "Empresa" });
        if (await empresa.IsVisibleAsync())
            await empresa.SelectOptionAsync(new SelectOptionValue { Label = razonSocial });
        else
            await Expect(alta).ToContainTextAsync(razonSocial, new() { Timeout = EsperaMs });
        await alta.GetByLabel("Documento de identidad (DNI, NIE, TIE o pasaporte)").FillAsync(dni);
        await alta.GetByLabel("Nombre", new() { Exact = true }).FillAsync(nombre);
        await alta.GetByLabel("Apellidos").FillAsync(apellidos);
        await Ayudas.RellenarFechaAsync(alta.GetByLabel("Fecha de nacimiento"), new DateOnly(1992, 4, 17));
        await BotonDelDialogo(tec, "Guardar y terminar").ClickAsync();
        await Expect(alta).ToBeHiddenAsync(new() { Timeout = EsperaMs });
    }

    private async Task DarDeAltaYAsignarAsync(IPage moncayo, IPage gestora, string contrato)
    {
        await DarDeAltaTrabajadorAsync(moncayo, EmpresaContratista, Ayudas.GenerarDniValido(88_100_973), "Inés", "Valero Gil");
        var alta = moncayo.GetByRole(AriaRole.Dialog);

        await AbrirAsync(moncayo, "mis-contratos-acceso");
        await Expect(moncayo.GetByRole(AriaRole.Row, new() { Name = EmpresaPropiaTceDeltaSur })).ToBeVisibleAsync(new() { Timeout = EsperaMs });
        var propio = moncayo.Locator($"[data-contrato='{contrato}'][data-estado=Activo]");
        await Expect(propio).ToContainTextAsync(CentroTeruel, new() { Timeout = EsperaMs });
        await propio.Locator("[data-enlace-contrato]").ClickAsync();
        var asignar = moncayo.GetByRole(AriaRole.Button, new() { Name = "Asignar Trabajadores" });
        await Expect(asignar).ToBeVisibleAsync(new() { Timeout = EsperaMs });
        var ventana = moncayo.ViewportSize!;
        await moncayo.SetViewportSizeAsync(375, 812);
        Assert.True(await asignar.EvaluateAsync<bool>("""
            async asignar => {
                await document.fonts.ready;
                const ficha = asignar.closest('.ct-ficha');
                const cabecera = ficha.querySelector('header[data-pieza=cabecera-identidad]');
                const recargar = ficha.querySelector('.ct-pie button[aria-label="Volver a cargar"]');
                const cabe = e => e.getBoundingClientRect().width > 0 && e.getBoundingClientRect().height > 0
                    && e.getBoundingClientRect().left >= 0 && e.getBoundingClientRect().right <= innerWidth;
                return cabecera.scrollWidth <= cabecera.clientWidth && cabe(cabecera)
                    && cabe(recargar) && cabe(asignar) && asignar.closest('.ct-lista') !== null
                    && asignar.getBoundingClientRect().top >= recargar.getBoundingClientRect().bottom;
            }
            """), "A 375 px la cabecera debe caber y las acciones deben quedar en líneas distintas.");
        await moncayo.SetViewportSizeAsync(ventana.Width, ventana.Height);

        // Ambas fichas permanecen abiertas mientras la otra persona cambia la asignación.
        await AbrirTrabajadoresAsync(gestora, contrato);
        var asignaciones = gestora.Locator("[data-pieza=asignaciones]");
        await Expect(asignaciones).ToContainTextAsync("No hay asignaciones que mostrar", new() { Timeout = EsperaMs });
        await asignar.ClickAsync();
        await alta.GetByRole(AriaRole.Checkbox, new() { Name = $"Seleccionar a {TrabajadoraTeruel}" }).CheckAsync();
        await BotonDelDialogo(moncayo, "Asignar 1 Trabajador").ClickAsync();
        var filaTec = moncayo.Locator(".ct-lista").GetByRole(AriaRole.Row, new() { Name = TrabajadoraTeruel });
        await Expect(filaTec).ToContainTextAsync("Pendiente de confirmar", new() { Timeout = EsperaMs });

        await asignaciones.GetByRole(AriaRole.Button, new() { Name = "Actualizar la lista", Exact = true }).ClickAsync();
        var fila = asignaciones.GetByRole(AriaRole.Row, new() { Name = TrabajadoraTeruel });
        await Expect(fila).ToContainTextAsync("Pendiente de confirmar", new() { Timeout = EsperaMs });
        await fila.GetByRole(AriaRole.Button, new() { Name = $"Confirmar asignación de {TrabajadoraTeruel}" }).ClickAsync();
        await Expect(fila.Locator(".asig-confirmada")).ToHaveTextAsync("Confirmada", new() { Timeout = EsperaMs });

        await BotonExacto(moncayo, "Volver a cargar").ClickAsync();
        await Expect(filaTec.GetByRole(AriaRole.Cell, new() { Name = "Asignado", Exact = true }))
            .ToBeVisibleAsync(new() { Timeout = EsperaMs });
    }

    private async Task<ILocator> ConsultarAlturaAsync(IPage moncayo, string estado)
    {
        await AbrirAsync(moncayo, "requerimientos");
        await Ayudas.VerTodosLosRequerimientosAsync(moncayo);
        var fila = moncayo.GetByRole(AriaRole.Row, new() { Name = TrabajadoraTeruel })
            .Filter(new() { Has = moncayo.GetByRole(AriaRole.Button, new() { Name = Altura, Exact = true }) });
        await Expect(fila).ToContainTextAsync(CentroTeruel, new() { Timeout = EsperaMs });
        await Expect(fila.Locator("td[data-celda=estado] [data-pieza]")).ToHaveTextAsync(estado, new() { Timeout = EsperaMs });
        return fila;
    }

    private static FilePayload PdfDemo(string nombre, string texto) =>
        new() { Name = nombre, MimeType = "application/pdf", Buffer = InboundDemoPdf.Generar($"Demo · {texto}") };

    private static async Task ComprobarPdfAsync(IPage pagina, ILocator descargar, byte[] esperado)
    {
        var descarga = await pagina.RunAndWaitForDownloadAsync(() => descargar.ClickAsync(), new() { Timeout = EsperaMs });
        var ruta = await descarga.PathAsync() ?? throw new InvalidOperationException("No se descargó el PDF.");
        // La subida unifica PDF y regenera los metadatos. Comparamos el contenido de la página.
        Assert.Equal(ContenidoPagina(esperado), ContenidoPagina(await File.ReadAllBytesAsync(ruta)));

        static byte[] ContenidoPagina(byte[] pdf)
        {
            using var flujo = new MemoryStream(pdf);
            using var documento = PdfReader.Open(flujo, PdfDocumentOpenMode.Import);
            Assert.Equal(1, documento.PageCount);
            return documento.Pages[0].Contents.CreateSingleContent().Stream!.Value;
        }
    }

    private async Task RenovarDocumentosDeEmpresaAsync(IPage gestora, IPage moncayo, DateOnly hoy)
    {
        await AbrirDocumentoAsync(gestora, CentroTeruel, SeguroResponsabilidadCivil, EmpresaContratista);
        await ComprobarPdfAsync(gestora, gestora.GetByRole(AriaRole.Link, new() { Name = "Descargar" }),
            InboundDemoPdf.Generar(InboundDemoPdf.TextoGeneral));
        await RechazarAsync(gestora, "Documento equivocado", MotivoSeguro);

        await AbrirAsync(moncayo, "requerimientos");
        var seguro = await ConsultarDocumentoDeEmpresaAsync(moncayo, SeguroResponsabilidadCivil, "Rechazado");
        await SubirDocumentoAsync(seguro, moncayo, SeguroNuevo(), hoy, hoy.AddYears(1), CriterioSeguro, MotivoSeguro);

        await VencerCertificadoDeMoncayoAsync(hoy);
        await AbrirAsync(moncayo, "requerimientos");
        var certificado = await ConsultarDocumentoDeEmpresaAsync(moncayo, SeguridadSocial, "Pendiente de subir");
        await SubirDocumentoAsync(certificado, moncayo, CertificadoNuevo(), hoy, hoy.AddMonths(1));
        await AbrirAsync(moncayo, "requerimientos");
        await ComprobarDocumentosDeEmpresaAsync(moncayo, hoy, "Pendiente de validar");
    }

    private async Task VencerCertificadoDeMoncayoAsync(DateOnly hoy)
    {
        // AccesoFisicoDemoSeeder deja vigente el certificado para el verde de Zaragoza. Simulamos
        // el vencimiento solo en el original de Moncayo, sin cambiar las evidencias de otros contratos.
        var filas = await fixture.EjecutarSqlAsync(
            """
            UPDATE "Documentos" d SET "FechaVencimiento" = CAST(@ayer AS date)
              FROM "EvidenciasInbound" e
              JOIN "ContratosAcceso" c ON c."Id" = e."ContratoAccesoId"
              JOIN "Centros" centro ON centro."Id" = c."CentroId"
              JOIN "TiposDocumento" t ON t."Id" = e."TipoDocumentoId"
             WHERE d."TenantId" = e."TenantOrigenId" AND d."Id" = e."DocumentoOrigenId"
               AND e."TrabajadorOrigenId" IS NULL AND centro."Nombre" = @centro AND t."Nombre" = @tipo
               AND d."EmpresaId" IN (SELECT "Id" FROM "Empresas" WHERE "EsPropia" AND "RazonSocial" = @empresa)
            """,
            ("ayer", hoy.AddDays(-1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
            ("centro", CentroZaragoza), ("tipo", SeguridadSocial), ("empresa", EmpresaContratista));
        Assert.Equal(1, filas);
    }

    private static FilePayload SeguroNuevo() => PdfDemo("seguro-rc.pdf", "Seguro RC · Cobertura de 600.000 EUR por siniestro");
    private static FilePayload CertificadoNuevo() => PdfDemo("seguridad-social.pdf", "Certificado renovado de la Seguridad Social");

    private static async Task<ILocator> ConsultarDocumentoDeEmpresaAsync(IPage moncayo, string tipo, string estado)
    {
        await Ayudas.VerTodosLosRequerimientosAsync(moncayo);
        // «De quién es» precede a «Cliente y Centro»: el nombre de la fila lleva la Empresa antes que el Centro.
        var filaDeEmpresaEnTeruel = new Regex($"{Regex.Escape(EmpresaContratista)}.*{Regex.Escape(CentroTeruel)}");
        var fila = moncayo.GetByRole(AriaRole.Row, new() { NameRegex = filaDeEmpresaEnTeruel })
            .Filter(new() { Has = moncayo.GetByRole(AriaRole.Button, new() { Name = tipo, Exact = true }) });
        await Expect(fila.Locator("td[data-celda=estado] [data-viaja=estado]")).ToHaveTextAsync(estado, new() { Timeout = EsperaMs });
        return fila;
    }

    private static async Task ComprobarDocumentosDeEmpresaAsync(IPage moncayo, DateOnly hoy, string estado)
    {
        var seguro = await ConsultarDocumentoDeEmpresaAsync(moncayo, SeguroResponsabilidadCivil, estado);
        await Expect(seguro.Locator("td[data-celda=vence]")).ToContainTextAsync(Fecha(hoy.AddYears(1)));
        await Expect(seguro).Not.ToContainTextAsync(MotivoSeguro);
        var certificado = await ConsultarDocumentoDeEmpresaAsync(moncayo, SeguridadSocial, estado);
        await Expect(certificado.Locator("td[data-celda=vence]")).ToContainTextAsync(Fecha(hoy.AddMonths(1)));
    }

    private static string Fecha(DateOnly fecha) => fecha.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);

    private static async Task SubirDocumentoAsync(
        ILocator fila, IPage moncayo, FilePayload pdf, DateOnly emision, DateOnly vencimiento, string? criterio = null,
        string? motivo = null)
    {
        await fila.GetByRole(AriaRole.Button, new() { NameRegex = new Regex("^Gestionar ") }).ClickAsync();
        var subida = moncayo.Locator(".sub-gestion");
        var subir = subida.GetByRole(AriaRole.Button, new() { Name = "Subir documento", Exact = true });
        await Expect(subir).ToBeVisibleAsync(new() { Timeout = EsperaMs });
        var ventana = moncayo.ViewportSize!;
        try
        {
            foreach (var (ancho, alto) in new[] { (1440, 1000), (1366, 657), (1000, 800), (390, 844) })
            {
                await moncayo.SetViewportSizeAsync(ancho, alto);
                Assert.True(await subir.EvaluateAsync<bool>("""
                    async boton => {
                        await document.fonts.ready;
                        const r = boton.getBoundingClientRect();
                        const vega = document.querySelector('.boton-asistente-ia')?.getBoundingClientRect();
                        return r.height > 0 && r.top >= 0 && r.bottom <= innerHeight && r.left >= 0 && r.right <= innerWidth
                            && (!vega || r.right <= vega.left || r.bottom <= vega.top || r.top >= vega.bottom);
                    }
                    """), $"Subir documento debe verse entero y sin solaparse con Vega a {ancho} × {alto}.");
            }
        }
        finally
        {
            await moncayo.SetViewportSizeAsync(ventana.Width, ventana.Height);
        }
        if (motivo is not null)
            await Expect(subida).ToContainTextAsync(motivo, new() { Timeout = EsperaMs });
        if (criterio is not null)
            await Expect(subida).ToContainTextAsync(criterio, new() { Timeout = EsperaMs });
        await subida.GetByLabel("Añadir archivos").SetInputFilesAsync(pdf);
        await Expect(subida).ToContainTextAsync(pdf.Name, new() { Timeout = EsperaMs });
        await subida.GetByLabel("Fecha de emisión").FillAsync(emision.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        await subida.GetByLabel("Fecha de vencimiento").FillAsync(vencimiento.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        await subir.ClickAsync();
        await Expect(subida.GetByRole(AriaRole.Heading, new() { Name = "Documento subido" })).ToBeVisibleAsync(new() { Timeout = EsperaMs });
        await Expect(subida).ToContainTextAsync("Pendiente de validar", new() { Timeout = EsperaMs });
    }

    private static ILocator EnlacesDeLaCola(IPage gestora, string centro, string tipo, string sujeto) =>
        gestora.GetByRole(AriaRole.Row, new() { Name = tipo })
            .Filter(new() { Has = Ayudas.CeldaConTexto(gestora, centro) })
            .GetByRole(AriaRole.Link, new() { Name = sujeto, Exact = true });

    private async Task AbrirDocumentoAsync(IPage gestora, string centro, string tipo, string sujeto)
    {
        await AbrirAsync(gestora, "validacion");
        await Ayudas.ElegirAgrupacionAsync(gestora, "Sin agrupar", new System.Text.RegularExpressions.Regex("^Agrupar: no$"));
        var enlaces = EnlacesDeLaCola(gestora, centro, tipo, sujeto);
        if (tipo == SeguridadSocial)
            await AbrirCertificadoVigenteAsync(gestora, enlaces);
        else
            await enlaces.ClickAsync();
        await Expect(gestora.Locator(".vd-pendientes-boton .vd-requerimiento")).ToHaveTextAsync(tipo, new() { Timeout = EsperaMs });
        await Expect(gestora.GetByRole(AriaRole.Region, new() { Name = "Documento", Exact = true })
            .GetByRole(AriaRole.Group, new() { Name = tipo, Exact = true })).ToBeVisibleAsync(new() { Timeout = EsperaMs });
        await gestora.GetByLabel("Al terminar, pasar al siguiente").UncheckAsync();
    }

    private static async Task<DateOnly> LeerFechaDelOriginalAsync(IPage gestora, string termino)
    {
        // Cada div agrupa el término y su fecha, independientemente del orden de los pares.
        var pares = gestora.Locator("#vd-fechas-original > div");
        var patron = new Regex($@"^\s*{Regex.Escape(termino)}\s*(?<fecha>\d{{2}}/\d{{2}}/\d{{4}})\s*(?<vencido>Vencido)?\s*$");
        await Expect(pares).ToContainTextAsync(new[] { patron }, new() { Timeout = EsperaMs });
        var par = Assert.Single(await pares.AllTextContentsAsync(), texto => patron.IsMatch(texto));
        var coincidencia = patron.Match(par);
        var fecha = DateOnly.ParseExact(coincidencia.Groups["fecha"].Value, "dd/MM/yyyy", CultureInfo.InvariantCulture);
        Assert.Equal(termino == "Vencimiento" && fecha < Ayudas.HoyDeNegocio(), coincidencia.Groups["vencido"].Success);
        return fecha;
    }

    private async Task AbrirCertificadoVigenteAsync(IPage gestora, ILocator enlaces)
    {
        // El certificado vencido sigue en la cola junto a la renovación, también si Huesca se ejecuta después.
        // La cola ya muestra el vencimiento. Comprobamos la fecha del original en la ficha sin depender del orden de la cola.
        await Expect(enlaces).Not.ToHaveCountAsync(0, new() { Timeout = EsperaMs });
        var rutas = new List<string>();
        foreach (var enlace in await enlaces.AllAsync())
            rutas.Add(await enlace.GetAttributeAsync("href") ?? throw new InvalidOperationException("Falta el enlace al certificado."));

        foreach (var ruta in rutas)
        {
            await Ayudas.NavegarYEsperarAsync(gestora, $"{fixture.BaseUrl}{ruta}");
            var vencimiento = await LeerFechaDelOriginalAsync(gestora, "Vencimiento");
            if (vencimiento >= Ayudas.HoyDeNegocio())
                return;
        }
        throw new InvalidOperationException("Falta el certificado vigente de la Seguridad Social en la cola.");
    }

    private static async Task ComprobarTamanoDeLaFichaAsync(IPage gestora, int botones)
    {
        var ventana = gestora.ViewportSize!;
        var ficha = gestora.Locator(".vd");
        await Expect(ficha.Locator(".vd-botones button")).ToHaveCountAsync(botones);
        try
        {
            foreach (var (ancho, alto) in new[] { (1366, 657), (1440, 1000), (390, 844) })
            {
                await gestora.SetViewportSizeAsync(ancho, alto);
                Assert.True(await ficha.EvaluateAsync<bool>("""
                    async ficha => {
                        await document.fonts.ready;
                        const main = ficha.closest('main');
                        const columnas = [...ficha.querySelectorAll('.vd-columnas > *')].map(e => e.getBoundingClientRect());
                        if ([document.documentElement, main, ficha].some(e => e.scrollWidth > e.clientWidth + 1)) return false;
                        if (innerWidth < 1000) {
                            const barra = ficha.querySelector('.vd-botones');
                            return columnas[0].bottom <= columnas[1].top && columnas[1].bottom <= columnas[2].top
                                && getComputedStyle(barra).position === 'fixed'
                                && [...barra.querySelectorAll('button')].every(b => {
                                    const r = b.getBoundingClientRect();
                                    return r.height > 0 && r.top >= 0 && r.bottom <= innerHeight
                                        && r.left >= 0 && r.right <= innerWidth && b.scrollWidth <= b.clientWidth + 1;
                                });
                        }
                        if (main.scrollHeight > main.clientHeight + 1 || main.scrollTop !== 0 ||
                            columnas[0].right > columnas[1].left || columnas[1].right > columnas[2].left) return false;
                        const pie = ficha.querySelector('.vd-pie-decision').getBoundingClientRect();
                        return [...ficha.querySelectorAll('.vd-botones button')].every(b => {
                            const r = b.getBoundingClientRect();
                            return r.height > 0 && r.top >= pie.top && r.bottom <= Math.min(innerHeight, pie.bottom)
                                && r.right <= innerWidth && b.scrollWidth <= b.clientWidth + 1;
                        });
                    }
                    """), $"La ficha con {botones} botones debe caber a {ancho} × {alto}.");
            }
        }
        finally
        {
            await gestora.SetViewportSizeAsync(ventana.Width, ventana.Height);
        }
    }

    private async Task RechazarAsync(IPage gestora, string causa, string motivo)
    {
        var rechazar = gestora.GetByRole(AriaRole.Button, new() { Name = "Rechazar documento", Exact = true });
        await ComprobarTamanoDeLaFichaAsync(gestora, 3);
        await rechazar.ClickAsync();
        await ComprobarTamanoDeLaFichaAsync(gestora, 2);
        var elegido = gestora.Locator($".vd-motivo[data-motivo='{causa}']");
        await elegido.ClickAsync();
        // La explicación propuesta llega en el mismo repintado que la marca: escribir antes lo dejaría pisado.
        await Expect(elegido).ToHaveAttributeAsync("aria-pressed", "true", new() { Timeout = EsperaMs });
        await gestora.GetByLabel("Qué tiene que corregir").FillAsync(motivo);
        await rechazar.ClickAsync();
        await Expect(AvisoVeredicto(gestora)).ToContainTextAsync("Rechazo registrado. Al aplicarse, vuelve a la Empresa contratista", new() { Timeout = EsperaMs });
        await EsperarVeredictoFirmeAsync(gestora);
    }

    private static ILocator BotonMarcarIncompleto(IPage gestora) =>
        gestora.GetByRole(AriaRole.Button, new() { Name = "Marcar documento incompleto", Exact = true });

    private static async Task MarcarIncompletoAsync(IPage gestora)
    {
        var marcar = BotonMarcarIncompleto(gestora);
        await marcar.ClickAsync();
        await gestora.GetByRole(AriaRole.Combobox, new() { Name = "Qué falta", Exact = true })
            .SelectOptionAsync(new SelectOptionValue { Label = FaltaFirma });
        await gestora.GetByLabel("Qué tiene que completar").FillAsync(ExplicacionFirma);
        await marcar.ClickAsync();
        await Expect(AvisoVeredicto(gestora)).ToContainTextAsync(
            $"Incompleto registrado. Al aplicarse, vuelve a la Empresa contratista. {FaltaFirma}", new() { Timeout = EsperaMs });
    }

    private async Task ValidarDocumentosDeTeruelAsync(IPage gestora, DateOnly hoy)
    {
        foreach (var tipo in new[] { SeguroResponsabilidadCivil, SeguridadSocial, Altura })
        {
            await AbrirDocumentoAsync(gestora, CentroTeruel, tipo, tipo == Altura ? TrabajadoraTeruel : EmpresaContratista);
            if (tipo != Altura)
            {
                var seguro = tipo == SeguroResponsabilidadCivil;
                Assert.Equal(hoy, await LeerFechaDelOriginalAsync(gestora, "Emisión"));
                Assert.Equal(seguro ? hoy.AddYears(1) : hoy.AddMonths(1), await LeerFechaDelOriginalAsync(gestora, "Vencimiento"));
                await ComprobarPdfAsync(gestora, gestora.GetByRole(AriaRole.Link, new() { Name = "Descargar" }),
                    (seguro ? SeguroNuevo() : CertificadoNuevo()).Buffer);
            }
            await Ayudas.ConfirmarLecturaDelOriginalAsync(gestora);
            await gestora.GetByRole(AriaRole.Button, new() { Name = "Validar documento", Exact = true }).ClickAsync();
            await BotonDelDialogo(gestora, "Validar documento").ClickAsync();
            await Expect(AvisoVeredicto(gestora)).ToContainTextAsync("Decisión registrada.", new() { Timeout = EsperaMs });
        }
        await EsperarVeredictoFirmeAsync(gestora);
        await Ayudas.ElegirAgrupacionAsync(gestora, "Sin agrupar", new System.Text.RegularExpressions.Regex("^Agrupar: no$"));
        // Queda pendiente el certificado antiguo. «Aptos hoy» comprueba el efecto de los tres veredictos.
        await Expect(EnlacesDeLaCola(gestora, CentroTeruel, SeguridadSocial, EmpresaContratista)).ToHaveCountAsync(1, new() { Timeout = EsperaMs });
        await Expect(EnlacesDeLaCola(gestora, CentroTeruel, SeguroResponsabilidadCivil, EmpresaContratista)).ToHaveCountAsync(0);
        await Expect(EnlacesDeLaCola(gestora, CentroTeruel, Altura, TrabajadoraTeruel)).ToHaveCountAsync(0);
    }

    private static ILocator AvisoVeredicto(IPage gestora) =>
        gestora.GetByRole(AriaRole.Status).Filter(new() { Has = gestora.GetByRole(AriaRole.Button, new() { Name = "Deshacer" }) });

    private async Task EsperarVeredictoFirmeAsync(IPage gestora)
    {
        // El aviso lo cuenta la pantalla y el plazo lo hace valer el servidor (10 s): el margen evita leer la cola antes de que venza.
        var plazoDelServidor = Task.Delay(TimeSpan.FromSeconds(12));
        await Expect(AvisoVeredicto(gestora)).ToBeHiddenAsync(new() { Timeout = EsperaMs });
        await plazoDelServidor;
        // La lectura de la cola materializa las decisiones cuyo plazo de Deshacer ya venció.
        await AbrirAsync(gestora, "validacion");
        await Expect(Ayudas.DesplegableAgrupar(gestora)).ToBeVisibleAsync(new() { Timeout = EsperaMs });
    }

    private async Task<string> EmitirCarneDeTeruelAsync(IPage gestora, IPage moncayo, string contrato, string centro)
    {
        await AbrirAsync(gestora, $"centros/{centro}");
        var aptitud = gestora.Locator("[data-pieza=aptos-hoy]").GetByRole(AriaRole.Row, new() { Name = TrabajadoraTeruel });
        await Expect(aptitud).ToContainTextAsync("Puede entrar hoy", new() { Timeout = EsperaMs });
        await Expect(aptitud).ToContainTextAsync("Sin requisitos que impidan la entrada", new() { Timeout = EsperaMs });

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
        await Expect(administracion).ToHaveURLAsync($"{fixture.BaseUrl}/usuarios", new() { Timeout = EsperaMs });
    }

    private async Task RegistrarVisitaAsync(IPage porteria, string centro, string token, string trabajador = TrabajadoraTeruel)
    {
        var resultado = await LeerEnPorteriaAsync(porteria, centro, token);
        await Expect(resultado).ToHaveAttributeAsync("data-estado", "verde", new() { Timeout = EsperaMs });
        await Expect(resultado.Locator("[data-dato=nombre]")).ToHaveTextAsync(trabajador, new() { Timeout = EsperaMs });
        var confirmacion = porteria.Locator("[data-pieza=porteria-confirmacion]");
        await porteria.Locator("[data-accion=registrar-entrada]").ClickAsync();
        await Expect(confirmacion).ToHaveTextAsync($"Entrada de {trabajador} registrada.", new() { Timeout = EsperaMs });

        await LeerEnPorteriaAsync(porteria, centro, token);
        await Expect(porteria.Locator("[data-accion=registrar-entrada]")).ToHaveCountAsync(0);
        await porteria.Locator("[data-accion=registrar-salida]").ClickAsync();
        await Expect(confirmacion).ToHaveTextAsync($"Salida de {trabajador} registrada.", new() { Timeout = EsperaMs });
    }

    private static ILocator VisitaDeTeruel(IPage moncayo) =>
        moncayo.GetByRole(AriaRole.Row, new() { Name = TrabajadoraTeruel })
            .Filter(new() { Has = moncayo.GetByRole(AriaRole.Cell, new() { Name = CentroTeruel, Exact = true }) });

    private async Task ComprobarRegistrosAsync(IPage gestora, IPage moncayo)
    {
        await AbrirAsync(gestora, "bitacora");
        var registro = gestora.GetByRole(AriaRole.Row, new() { Name = TrabajadoraTeruel });
        await Expect(registro).ToContainTextAsync(CentroTeruel, new() { Timeout = EsperaMs });
        await Expect(registro).ToContainTextAsync(EmpresaContratista, new() { Timeout = EsperaMs });
        var fechaEntrada = await registro.GetByRole(AriaRole.Cell, new() { NameRegex = new Regex(@"^\d{2}\x2F\d{2}\x2F\d{4}$") }).InnerTextAsync();
        var formato = new Regex(@"^(?:(?<dia>\d{2}\x2F\d{2}\x2F\d{4}) )?(?<hora>\d{2}:\d{2})(?: UTC(?<desfase>[+-]\d{2}:\d{2}))?$");
        var horas = registro.GetByRole(AriaRole.Cell, new() { NameRegex = formato });
        await Expect(horas).ToHaveCountAsync(2, new() { Timeout = EsperaMs });
        var entradaYSalida = await horas.AllInnerTextsAsync();

        await AbrirAsync(moncayo, "mis-ingresos");
        var propio = VisitaDeTeruel(moncayo);
        await Expect(propio).ToBeVisibleAsync(new() { Timeout = EsperaMs });
        // Ambas vistas dan la hora peninsular. La salida puede ser de otro día si se cruza la medianoche.
        var marcas = propio.GetByRole(AriaRole.Cell, new() { Name = "Portería" });
        var zona = TimeZoneInfo.FindSystemTimeZoneById("Europe/Madrid");
        var esperadas = entradaYSalida.Select((valor, indice) =>
        {
            var datos = formato.Match(valor);
            Assert.True(datos.Success, valor);
            var dia = datos.Groups["dia"].Success ? datos.Groups["dia"].Value : fechaEntrada;
            Assert.Equal(indice == 1 && dia != fechaEntrada, datos.Groups["dia"].Success);
            var hora = datos.Groups["hora"].Value;
            var local = DateTime.ParseExact($"{dia} {hora}", "dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture);
            var desfase = datos.Groups["desfase"];
            Assert.Equal(zona.IsAmbiguousTime(local), desfase.Success);
            if (desfase.Success)
            {
                var instante = DateTimeOffset.ParseExact($"{dia} {hora} {desfase.Value}", "dd/MM/yyyy HH:mm zzz", CultureInfo.InvariantCulture);
                Assert.Contains(instante.Offset, zona.GetAmbiguousTimeOffsets(local));
            }
            return new Regex($"^{dia} · {hora}" + @"\s*Portería$");
        }).ToArray();
        await Expect(marcas).ToHaveTextAsync(esperadas, new() { UseInnerText = true, Timeout = EsperaMs });
    }

    private async Task FinalizarYComprobarCierreAsync(IPage gestora, IPage moncayo, IPage porteria, string contrato, string centro, string token)
    {
        // Tras la salida todavía puede volver a entrar. Solo cambia el estado del contrato entre las dos lecturas.
        var antes = await LeerEnPorteriaAsync(porteria, centro, token);
        await Expect(antes).ToHaveAttributeAsync("data-estado", "verde", new() { Timeout = EsperaMs });
        await Expect(porteria.Locator("[data-accion=registrar-entrada]")).ToBeEnabledAsync(new() { Timeout = EsperaMs });

        await AbrirAsync(gestora, $"contratos/{contrato}");
        await FinalizarContratoAsync(gestora);

        var resultado = await LeerEnPorteriaAsync(porteria, centro, token);
        await Expect(resultado).ToHaveAttributeAsync("data-estado", "rojo", new() { Timeout = EsperaMs });
        await Expect(porteria.Locator("[data-accion=registrar-entrada]")).ToHaveCountAsync(0, new() { Timeout = EsperaMs });

        await AbrirAsync(moncayo, "mis-contratos-acceso");
        var finalizado = moncayo.Locator($"[data-contrato='{contrato}'][data-estado=Finalizado]");
        await Expect(finalizado).ToContainTextAsync(CentroTeruel, new() { Timeout = EsperaMs });
        await Expect(finalizado).ToContainTextAsync("Finalizado", new() { Timeout = EsperaMs });

        await AbrirAsync(moncayo, "mis-ingresos");
        // El contador solo aparece tras una consulta correcta, también si quedan visitas de otros Centros.
        await Expect(moncayo.Locator(".cabecera-listado-contador")).ToBeVisibleAsync(new() { Timeout = EsperaMs });
        await Expect(VisitaDeTeruel(moncayo)).ToHaveCountAsync(0);
    }

    private static async Task FinalizarContratoAsync(IPage gestora)
    {
        await gestora.GetByRole(AriaRole.Button, new() { Name = "Finalizar", Exact = true }).ClickAsync();
        await BotonDelDialogo(gestora, "Finalizar").ClickAsync();
        await Expect(gestora.Locator("[data-pieza=datos-contrato]")).ToContainTextAsync("Finalizado", new() { Timeout = EsperaMs });
    }
}
