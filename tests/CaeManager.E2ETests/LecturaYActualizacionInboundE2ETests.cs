using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace CaeManager.E2ETests;

[Collection("AppCollectionAccesoFisico")]
public sealed class LecturaYActualizacionInboundE2ETests(WebAppFixtureAccesoFisico fixture)
{
    private const string AdministradorTec = "usuario.moncayo.inbound@caemanager.local";
    private const string GestoraTce = "gestora.deltasur.inbound@caemanager.local";
    private const string Zaragoza = "Plataforma logística Zaragoza Norte";
    private const string Laura = "Laura Gimeno Royo";
    private const string Nombre = "Nuria";
    private const string Apellidos = "Soler Vidal";
    private const string Nuria = Nombre + " " + Apellidos;
    private const string Pendiente = "Pendiente de confirmar";
    private const int EsperaMs = 30_000;

    private string _paso = "Preparar las sesiones";
    private readonly List<Func<Task>> _limpiezas = [];

    [Fact]
    public Task El_Administrador_del_Tenant_TEC_ve_la_autorizacion_concedida_y_que_el_Tenant_TCE_lee() =>
        SinDatosSensiblesAsync(async () =>
        {
            _paso = "Comprobar la autorización y la lectura efectiva en el Tenant TEC";
            var (_, tenantTce, _) = await ContratoZaragozaAsync();
            var propias = await fixture.LeerValorSqlAsync(
                """
                SELECT count(*) FROM "Empresas"
                 WHERE "TenantId" = CAST(@tce AS uuid) AND "EsPropia" AND NOT "EstaEliminado"
                """, ("tce", tenantTce));
            await using var contextoTec = await fixture.Browser.NewContextAsync();
            var tec = await EntrarAsync(contextoTec, AdministradorTec);
            await Ayudas.NavegarYEsperarAsync(tec, $"{fixture.BaseUrl}/inbound/quien-lee");
            var autorizacion = tec.Locator(".ql-autorizacion-cabecera [data-pieza=pastilla]");
            await Expect(autorizacion).ToBeVisibleAsync(new() { Timeout = EsperaMs });
            await Expect(autorizacion).ToHaveTextAsync("Concedida");
            // data-cliente identifica al Tenant TCE incluso si aún no tiene Empresa propia.
            var fila = tec.Locator($"tr[data-cliente='{tenantTce}']");
            await Expect(fila).ToContainTextAsync(Zaragoza);
            var rotulo = propias == "0" ? "Cliente sin nombre disponible" : "Logística Delta Sur S.A.";
            await Expect(fila.GetByRole(AriaRole.Button, new() { Name = rotulo, Exact = propias != "0" })).ToBeVisibleAsync();
            await Expect(fila).ToHaveAttributeAsync("data-estado", "Lee");
            var lectura = fila.Locator("[data-pieza=pastilla]");
            await Expect(lectura).ToBeVisibleAsync();
            await Expect(lectura).ToHaveTextAsync("Puede leer");
        });

    [Fact]
    public Task Actualizar_la_lista_trae_la_asignacion_pendiente_hecha_en_el_Tenant_TEC() =>
        SinDatosSensiblesAsync(async () =>
        {
            var (contrato, _, tenantTec) = await ContratoZaragozaAsync();
            await using var contextoTce = await fixture.Browser.NewContextAsync();
            await using var contextoTec = await fixture.Browser.NewContextAsync();
            var ficha = await AbrirTrabajadoresAsync(contextoTce, contrato);
            var documento = await DocumentoAsync(ficha);
            var asignaciones = ficha.Locator("[data-pieza=asignaciones]");
            var nueva = asignaciones.GetByRole(AriaRole.Row, new() { Name = Nuria });
            await Expect(asignaciones.GetByRole(AriaRole.Row, new() { Name = Laura })).ToBeVisibleAsync();
            await Expect(nueva).ToHaveCountAsync(0);

            _paso = "Dar de alta a Nuria en el Tenant TEC";
            var identidadNuria = Ayudas.GenerarDniValido(88_100_974);
            await ComprobarAusenciaDeNuriaAsync(tenantTec, identidadNuria);
            _limpiezas.Add(() => EliminarNuriaAsync(tenantTec, contrato, identidadNuria));
            var tec = await EntrarAsync(contextoTec, AdministradorTec);
            await Ayudas.NavegarYEsperarAsync(tec, $"{fixture.BaseUrl}/trabajadores");
            await Boton(tec.Locator(".cabecera-listado-primaria"), "+ Nuevo trabajador").ClickAsync();
            var panel = tec.GetByRole(AriaRole.Dialog);
            await Ayudas.SeleccionarEmpresaEnDrawerTrabajadorAsync(panel, "Montajes Moncayo S.L.");
            await panel.GetByLabel("Documento de identidad (DNI, NIE, TIE o pasaporte)").FillAsync(identidadNuria);
            await panel.GetByLabel("Nombre", new() { Exact = true }).FillAsync(Nombre);
            await panel.GetByLabel("Apellidos").FillAsync(Apellidos);
            await Boton(panel.Locator(".drawer-pie"), "Guardar y terminar").ClickAsync();
            await Expect(panel).ToBeHiddenAsync(new() { Timeout = EsperaMs });

            _paso = "Asignar a Nuria desde el Tenant TEC";
            await Ayudas.NavegarYEsperarAsync(tec, $"{fixture.BaseUrl}/inbound/mis-contratos-acceso/{contrato}");
            await tec.GetByRole(AriaRole.Button, new() { Name = "Asignar Trabajadores", Exact = true }).ClickAsync();
            var alta = tec.GetByRole(AriaRole.Dialog);
            var casillaNuria = $"Seleccionar a {Nuria} · DNI ****{identidadNuria[^4..]} · Montajes Moncayo S.L.";
            await alta.GetByRole(AriaRole.Checkbox, new() { Name = casillaNuria, Exact = true }).CheckAsync();
            await Boton(alta, "Asignar 1 Trabajador").ClickAsync();
            var listaTec = tec.Locator(".ct-lista");
            var filaTec = listaTec.GetByRole(AriaRole.Row, new() { Name = Nuria });
            await Expect(filaTec).ToContainTextAsync(Pendiente, new() { Timeout = EsperaMs });

            _paso = "Actualizar la lista y comprobar la asignación pendiente";
            await ActualizarListaAsync(asignaciones);
            await Expect(nueva).ToContainTextAsync(Pendiente, new() { Timeout = EsperaMs });
            await Expect(Boton(nueva, $"Confirmar asignación de {Nuria}")).ToBeEnabledAsync();
            Assert.Equal(documento, await DocumentoAsync(ficha));

            _paso = "Retirar la asignación de Nuria desde el Tenant TEC";
            await Boton(filaTec, $"Retirar asignación de {Nuria}").ClickAsync();
            var dialogo = tec.GetByRole(AriaRole.Dialog, new() { Name = $"¿Retirar a {Nuria} de este contrato?", Exact = true });
            await Boton(dialogo, "Retirar asignación").ClickAsync();
            await Expect(dialogo).ToBeHiddenAsync(new() { Timeout = EsperaMs });
            await Expect(listaTec).ToContainTextAsync(Laura, new() { Timeout = EsperaMs });
            await Expect(filaTec).ToHaveCountAsync(0, new() { Timeout = EsperaMs });
        });

    [Fact]
    public Task Actualizar_la_lista_trae_la_nueva_serie_de_la_credencial_regenerada_en_otra_sesion() =>
        SinDatosSensiblesAsync(async () =>
        {
            var (contrato, _, _) = await ContratoZaragozaAsync();
            await using var contextoFicha = await fixture.Browser.NewContextAsync();
            await using var contextoCambio = await fixture.Browser.NewContextAsync();
            var ficha = await AbrirTrabajadoresAsync(contextoFicha, contrato);
            var documento = await DocumentoAsync(ficha);
            var estado = CredencialDeLaura(ficha).Locator("[data-pieza=estado-credencial]");
            var actual = (await estado.InnerTextAsync(new() { Timeout = EsperaMs })).Trim();
            var serie = Regex.Match(actual, @"^Emitida · serie ([1-9][0-9]*)$");
            Assert.True(serie.Success);
            var siguiente = $"Emitida · serie {int.Parse(serie.Groups[1].Value, CultureInfo.InvariantCulture) + 1}";

            // El Usuario del Tenant TEC descarga el carné de la serie vigente al empezar cada recorrido.
            _paso = "Regenerar la credencial desde otra sesión del Tenant TCE";
            var otra = await AbrirTrabajadoresAsync(contextoCambio, contrato);
            var original = CredencialDeLaura(otra);
            var estadoOriginal = original.Locator("[data-pieza=estado-credencial]");
            await Expect(estadoOriginal).ToHaveTextAsync(actual, new() { Timeout = EsperaMs });
            await Ayudas.PulsarAccionDeMenuAsync(original.Locator(".menu-acciones-disparador"), "Regenerar credencial");
            await Boton(otra.GetByRole(AriaRole.Dialog), "Regenerar credencial").ClickAsync();
            await Expect(estadoOriginal).ToHaveTextAsync(siguiente, new() { Timeout = EsperaMs });

            _paso = "Actualizar la lista y comprobar la nueva serie";
            await ActualizarListaAsync(ficha.Locator("[data-pieza=asignaciones]"));
            await Expect(estado).ToHaveTextAsync(siguiente, new() { Timeout = EsperaMs });
            Assert.Equal(documento, await DocumentoAsync(ficha));
        });

    private static async Task ActualizarListaAsync(ILocator asignaciones)
    {
        // RecargarAsync vuelve a «Todas» aunque otra lectura haya traído ya los datos.
        var filtros = asignaciones.GetByRole(AriaRole.Group, new() { Name = "Filtrar por estado de la asignación" });
        var confirmadas = filtros.GetByRole(AriaRole.Button, new() { Name = "Confirmadas" });
        await confirmadas.ClickAsync();
        await Expect(confirmadas).ToHaveAttributeAsync("aria-pressed", "true");
        await Boton(asignaciones, "Actualizar la lista").ClickAsync();
        await Expect(filtros.GetByRole(AriaRole.Button, new() { Name = "Todas" })).ToHaveAttributeAsync("aria-pressed", "true");
        await Expect(asignaciones).ToHaveAttributeAsync("aria-busy", "false", new() { Timeout = EsperaMs });
    }

    private async Task ComprobarAusenciaDeNuriaAsync(string tenantTec, string identidadNuria)
    {
        var filas = await fixture.LeerValorSqlAsync(
            """
            SELECT count(*) FROM "Trabajadores"
             WHERE "TenantId" = CAST(@tec AS uuid) AND "Dni" = @documento
            """, ("tec", tenantTec), ("documento", identidadNuria));
        Assert.Equal("0", filas);
    }

    private async Task EliminarNuriaAsync(string tenantTec, string contrato, string identidadNuria)
    {
        _paso = "Eliminar la asignación y la ficha de prueba de Nuria en el Tenant TEC";
        // También si el alta llegó al servidor pero falló la espera o la retirada en la interfaz.
        await fixture.EjecutarSqlAsync(
            """
            WITH nuria AS (
                SELECT "TenantId", "Id" FROM "Trabajadores"
                 WHERE "TenantId" = CAST(@tec AS uuid) AND "Dni" = @documento AND "Nombre" = @nombre AND "Apellidos" = @apellidos
            ), asignacion AS (
                DELETE FROM "AsignacionesTrabajadorContratoAcceso" a USING nuria n
                 WHERE a."TenantId" = n."TenantId" AND a."TrabajadorId" = n."Id" AND a."ContratoAccesoId" = CAST(@contrato AS uuid)
            )
            DELETE FROM "Trabajadores" t USING nuria n WHERE t."TenantId" = n."TenantId" AND t."Id" = n."Id"
            """, ("tec", tenantTec), ("documento", identidadNuria), ("nombre", Nombre), ("apellidos", Apellidos), ("contrato", contrato));
        await ComprobarAusenciaDeNuriaAsync(tenantTec, identidadNuria);
    }

    private async Task<(string Contrato, string TenantTce, string TenantTec)> ContratoZaragozaAsync()
    {
        // Moncayo también tiene un contrato finalizado y puede tener otro activo en Huesca.
        var datos = await fixture.LeerValorSqlAsync(
            """
            SELECT concat_ws('|', count(*) OVER (), c."Id", c."TenantId", c."TenantContratistaId")
              FROM "ContratosAcceso" c JOIN "Centros" z ON z."Id" = c."CentroId"
             WHERE z."Nombre" = @centro AND c."Estado" = 'Activo' AND c."FechaCierreReal" IS NULL
               AND c."Notas" = @notas
            """, ("centro", Zaragoza), ("notas", "Montaje y revisión de estanterías de la nave 2."));
        if (datos.Split('|') is not ["1", var contrato, var tce, var tec])
            throw new InvalidOperationException();
        return (contrato, tce, tec);
    }

    private async Task<IPage> AbrirTrabajadoresAsync(IBrowserContext contexto, string contrato)
    {
        var ficha = await EntrarAsync(contexto, GestoraTce);
        await Ayudas.NavegarYEsperarAsync(ficha, $"{fixture.BaseUrl}/inbound/contratos/{contrato}");
        await Ayudas.SeleccionarPestanaAsync(ficha, ficha.GetByRole(AriaRole.Tab, new() { Name = "Trabajadores" }), "Trabajadores");
        await Expect(Boton(ficha.Locator("[data-pieza=asignaciones]"), "Actualizar la lista"))
            .ToBeEnabledAsync(new() { Timeout = EsperaMs });
        return ficha;
    }

    private async Task<IPage> EntrarAsync(IBrowserContext contexto, string correo)
    {
        var pagina = await contexto.NewPageAsync();
        await Ayudas.IniciarSesionAsync(pagina, fixture.BaseUrl, correo, Ayudas.ContrasenaUsuariosPrueba);
        return pagina;
    }

    private static ILocator CredencialDeLaura(IPage ficha) =>
        ficha.Locator("[data-pieza=credenciales-contrato]").GetByRole(AriaRole.Row, new() { Name = Laura });

    private static ILocator Boton(ILocator panel, string nombre) =>
        panel.GetByRole(AriaRole.Button, new() { Name = nombre, Exact = true });

    // El origen temporal del documento cambia incluso al recargar la misma URL.
    private static Task<double> DocumentoAsync(IPage ficha) => ficha.EvaluateAsync<double>("performance.timeOrigin");

    private Task SinDatosSensiblesAsync(Func<Task> recorrido) =>
        RecorridoInbound.EjecutarAsync(recorrido, () => _paso, _limpiezas);
}
