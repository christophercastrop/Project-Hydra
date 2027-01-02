using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace CaeManager.E2ETests;

public partial class AccesoFisicoRecorridoE2ETests
{
    [Fact]
    public Task La_lista_de_evacuacion_conserva_la_entrada_al_cancelar_y_se_vacia_tras_la_salida_sin_carne() =>
        ConEntradaEnZaragozaAsync(async (porteria, centro, _) =>
        {
            await porteria.Locator("[data-accion=ver-quien-esta-dentro]").ClickAsync();
            var lista = porteria.Locator("[data-pieza=presentes-lista]");
            await Expect(lista.Locator("[data-dato=nombre]")).ToHaveTextAsync(Trabajador);
            await Expect(lista.Locator("[data-dato=empresa]")).ToContainTextAsync(EmpresaContratista);
            await lista.Locator("[data-accion=elegir-persona]").ClickAsync();
            var confirmar = porteria.Locator("[data-pieza=presentes-confirmar]");
            await Expect(confirmar.Locator("[data-dato=nombre]")).ToHaveTextAsync(Trabajador);
            var salidas = await SalidasDeLauraAsync(centro, "Manual");
            await confirmar.Locator("[data-accion=volver-sin-registrar]").ClickAsync();
            await Expect(confirmar).ToHaveCountAsync(0);
            await Expect(porteria.Locator("[data-zona=con-conexion]")).ToBeFocusedAsync();
            await Expect(lista.Locator("[data-dato=nombre]")).ToHaveTextAsync(Trabajador);

            // La descarga vuelve a consultar el registro, incluso si la pantalla conserva la lista anterior.
            var descarga = await porteria.RunAndWaitForDownloadAsync(
                () => porteria.Locator("[data-accion=descargar-evacuacion]").ClickAsync(), new() { Timeout = EsperaMs });
            Assert.Matches(@"^evacuacion-\d{8}-\d{6}Z\.txt$", descarga.SuggestedFilename);
            var ruta = await descarga.PathAsync() ?? throw new InvalidOperationException("Falta la lista de evacuación.");
            var contenido = await File.ReadAllTextAsync(ruta);
            Assert.Contains($"Centro de Trabajo · {CentroZaragoza}", contenido);
            Assert.Contains("Total de personas · 1", contenido);
            Assert.Contains($"Empresa contratista · {EmpresaContratista} · 1", contenido);
            Assert.Contains($"[ ] 1. {Trabajador} · Entrada ", contenido);
            Assert.Matches(@"Fin de lista · 1 personas\s*\z", contenido);
            Assert.Equal(salidas, await SalidasDeLauraAsync(centro, "Manual"));

            await RegistrarSalidaManualAsync(porteria);
            Assert.Equal(salidas + 1, await SalidasDeLauraAsync(centro, "Manual"));
            await AbrirAsync(porteria, $"porteria/{centro}/dentro");
            await Expect(porteria.Locator("[data-pieza=presentes-vacio]")).ToBeVisibleAsync();
            await Expect(lista).ToHaveCountAsync(0);
            await Expect(porteria.Locator("[data-accion=descargar-evacuacion]")).ToHaveCountAsync(0);
        });

    [Fact]
    public Task El_Centro_de_Trabajo_de_baja_desaparece_del_informe_y_porteria_solo_puede_registrar_la_ultima_salida() =>
        ConEntradaEnZaragozaAsync(async (porteria, centro, lectura) =>
        {
            await using var contexto = await fixture.Browser.NewContextAsync();
            var administracion = await EntrarAsync(contexto, "admin.deltasur.inbound@caemanager.local");
            var informe = administracion.Locator("[data-pieza=informe-cumplimiento]");
            var grupos = informe.Locator("tbody");
            await AbrirInformeAsync();
            var centros = informe.Locator("tbody th[scope=rowgroup]");
            await Expect(centros).ToContainTextAsync(new[] { CentroZaragoza });
            var total = await grupos.CountAsync();

            // Simulamos la baja en la base de esta colección. La portería conserva su asignación.
            await fixture.EjecutarSqlAsync("""
                UPDATE "Centros" SET "EstaEliminado" = true WHERE "Id" = @id::uuid AND NOT "EstaEliminado"
                """, "id", centro);
            try
            {
                await AbrirInformeAsync();
                // Cada Centro tiene un grupo. Ocultar solo el nombre dejaría sus cifras en el total.
                if (total == 1)
                    await Expect(informe.Locator("h3")).ToHaveTextAsync("No hay datos que mostrar en el informe de hoy.");
                await Expect(grupos).ToHaveCountAsync(total - 1);
                await Expect(informe).Not.ToContainTextAsync(CentroZaragoza);

                var usuarios = await contexto.NewPageAsync();
                await Ayudas.NavegarYEsperarAsync(usuarios, $"{fixture.BaseUrl}/usuarios");
                await usuarios.Locator("input[data-keytip=F]").FillAsync(EmailPorteriaTce);
                var cuenta = usuarios.Locator("tr:has(button[aria-haspopup=menu])");
                await Expect(cuenta).ToHaveCountAsync(1);
                await Expect(cuenta).ToContainTextAsync(EmailPorteriaTce);
                await cuenta.Locator("button[aria-haspopup=menu]").ClickAsync();
                await usuarios.Locator("[role=menuitem]:has([data-accion=asignar-centros-control-acceso])").ClickAsync();
                var panel = usuarios.GetByRole(AriaRole.Dialog);
                var aviso = panel.Locator("label:has(strong)");
                await Expect(aviso).ToContainTextAsync(CentroZaragoza);
                var asignado = aviso.GetByRole(AriaRole.Checkbox);
                await Expect(asignado).ToBeCheckedAsync();
                await Expect(aviso).ToContainTextAsync("Todavía hay personas dentro.");
                await Expect(aviso).ToContainTextAsync("De baja. Si lo desmarcas, no podrás volver a marcarlo.");
                await asignado.UncheckAsync();
                await Expect(asignado).ToBeDisabledAsync();
                await Expect(asignado).Not.ToBeCheckedAsync();

                // No guardamos la retirada. La asignación subsiste hasta la última salida.
                await AbrirAsync(porteria, $"porteria/{centro}/dentro");
                await Expect(porteria.Locator("[data-pieza=presentes-centro-cerrado]")).ToBeVisibleAsync();
                await Expect(porteria.Locator("[data-accion=descargar-evacuacion]")).ToHaveCountAsync(0);
                await AbrirAsync(porteria, "control-acceso");
                var fila = porteria.Locator($"[data-pieza=mis-centros] [data-centro='{centro}']");
                await Expect(fila.GetByRole(AriaRole.Link)).ToHaveTextAsync(CentroZaragoza);
                var resultado = await LeerEnPorteriaAsync(porteria, centro, lectura);
                await Expect(porteria.Locator("[data-pieza=porteria-centro-cerrado]")).ToBeVisibleAsync();
                await Expect(resultado.Locator("[data-pieza=porteria-solo-salida]")).ToBeVisibleAsync();
                await Expect(resultado.Locator("[data-dato=nombre]")).ToHaveTextAsync(Trabajador);
                await Expect(porteria.Locator("[data-accion=registrar-entrada]")).ToHaveCountAsync(0);
                var salidas = await SalidasDeLauraAsync(centro, "PorteriaWeb");
                await resultado.Locator("[data-accion=registrar-salida]").ClickAsync();
                await Expect(porteria.Locator("[data-pieza=porteria-confirmacion]"))
                    .ToHaveTextAsync($"Salida de {Trabajador} registrada.", new() { Timeout = EsperaMs });
                Assert.Equal(salidas + 1, await SalidasDeLauraAsync(centro, "PorteriaWeb"));

                await AbrirAsync(porteria, "control-acceso");
                await Expect(porteria.GetByRole(AriaRole.Main).GetByRole(AriaRole.Heading, new() { Level = 3 }))
                    .ToHaveTextAsync("Todavía no tienes ningún Centro asignado");
                await Expect(fila).ToHaveCountAsync(0);
                await AbrirAsync(porteria, $"porteria/{centro}");
                await Expect(porteria.Locator("[data-pieza=porteria-no-asignado]")).ToBeVisibleAsync();
                await Expect(porteria.Locator("[data-pieza=porteria-lectura]")).ToHaveCountAsync(0);
            }
            finally
            {
                await fixture.EjecutarSqlAsync("""
                    UPDATE "Centros" SET "EstaEliminado" = false WHERE "Id" = @id::uuid AND "EstaEliminado"
                    """, "id", centro);
            }
            await AbrirAsync(porteria, "control-acceso");
            await Expect(porteria.Locator($"[data-pieza=mis-centros] [data-centro='{centro}']")).ToContainTextAsync(CentroZaragoza);
            await AbrirInformeAsync();
            await Expect(grupos).ToHaveCountAsync(total);
            await Expect(centros).ToContainTextAsync(new[] { CentroZaragoza });

            async Task AbrirInformeAsync()
            {
                await AbrirAsync(administracion, "contratos");
                await administracion.Locator("[data-keytip=M]").ClickAsync();
                await administracion.GetByRole(AriaRole.Menuitem).ClickAsync();
            }
        });

    private async Task<int> SalidasDeLauraAsync(string centro, string medio)
    {
        var cantidad = await fixture.LeerValorSqlAsync("""
            SELECT count(*) FROM "RegistrosAcceso"
             WHERE "CentroId" = @centro::uuid AND "SujetoNombre" = @persona
               AND "Tipo" = 'Salida' AND "Medio" = @medio
            """, ("centro", centro), ("persona", Trabajador), ("medio", medio));
        return int.Parse(cantidad, System.Globalization.CultureInfo.InvariantCulture);
    }

    private async Task ConEntradaEnZaragozaAsync(Func<IPage, string, string, Task> recorrido)
    {
        var paso = "Preparar la portería de Zaragoza";
        await RecorridoInbound.EjecutarAsync(async () =>
        {
            var centro = await fixture.LeerValorSqlAsync(
                """SELECT "Id"::text FROM "Centros" WHERE "Nombre" = @nombre""", ("nombre", CentroZaragoza));
            await using var contexto = await fixture.Browser.NewContextAsync(new() { AcceptDownloads = true });
            var porteria = await EntrarAsync(contexto, EmailPorteriaTce);

            // El recorrido de la bitácora puede haber dejado a Laura dentro, incluso con una serie anterior del carné.
            await AbrirAsync(porteria, $"porteria/{centro}/dentro");
            await CerrarEntradaPendienteAsync(porteria);

            paso = "Registrar una entrada con el carné vigente";
            var lectura = await DescargarCarneYLeerTokenAsync();
            var resultado = await LeerEnPorteriaAsync(porteria, centro, lectura);
            await Expect(resultado).ToHaveAttributeAsync("data-estado", "verde");
            var terminada = false;
            try
            {
                await resultado.Locator("[data-accion=registrar-entrada]").ClickAsync();
                await Expect(porteria.Locator("[data-pieza=porteria-confirmacion]"))
                    .ToHaveTextAsync($"Entrada de {Trabajador} registrada.", new() { Timeout = EsperaMs });
                paso = "Comprobar el registro de personas presentes y cerrar la entrada";
                await recorrido(porteria, centro, lectura);
                terminada = true;
            }
            finally
            {
                if (!terminada)
                {
                    var limpieza = await contexto.NewPageAsync();
                    await AbrirAsync(limpieza, $"porteria/{centro}/dentro");
                    await CerrarEntradaPendienteAsync(limpieza);
                }
            }
        }, () => paso, []);
    }

    private static async Task CerrarEntradaPendienteAsync(IPage porteria)
    {
        var lista = porteria.Locator("[data-pieza=presentes-lista]");
        await Expect(lista.Or(porteria.Locator("[data-pieza=presentes-vacio]"))).ToBeVisibleAsync();
        if (await lista.IsVisibleAsync())
            await RegistrarSalidaManualAsync(porteria);
    }

    private static async Task RegistrarSalidaManualAsync(IPage porteria)
    {
        await porteria.Locator("[data-pieza=presentes-lista] [data-accion=elegir-persona]").ClickAsync();
        var panel = porteria.Locator("[data-pieza=presentes-confirmar]");
        await Expect(panel).ToBeFocusedAsync();
        await Expect(panel.Locator("[data-dato=nombre]")).ToHaveTextAsync(Trabajador);
        await Expect(panel.Locator("[data-dato=empresa]")).ToContainTextAsync(EmpresaContratista);
        await panel.Locator("[data-accion=registrar-salida-sin-carne]").ClickAsync();
        await Expect(porteria.Locator("[data-pieza=presentes-resultado]"))
            .ToHaveAttributeAsync("data-resultado", "Registrada", new() { Timeout = EsperaMs });
        await Expect(porteria.Locator("[data-pieza=presentes-resultado] h3")).ToHaveTextAsync("Salida registrada");
        await Expect(porteria.Locator("[data-pieza=presentes-resultado]")).ToBeFocusedAsync();
        await porteria.Locator("[data-accion=volver-a-la-lista]").ClickAsync();
        await Expect(porteria.Locator("[data-zona=con-conexion]")).ToBeFocusedAsync();
    }
}
