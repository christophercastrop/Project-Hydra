using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace CaeManager.E2ETests;

[Collection("AppCollectionAccesoFisico")]
public sealed partial class CarneYPorteriaInboundE2ETests(WebAppFixtureAccesoFisico fixture)
{
    private const string Zaragoza = "Plataforma logística Zaragoza Norte";
    private const string Teruel = "Centro de cross-docking Teruel";
    private const string NombreInicial = "Laura Gimeno Royo";
    private const string NombreCorregido = "Elena Gimeno Royo";
    private const string Formacion = "Formación PRL del puesto";
    private const string Reemision = "La credencial de acceso ya no permite entrar. Revócala o regenérala.";
    private const string Regenerar = "Regenerar credencial";
    private const int EsperaMs = 30_000;

    private string _paso = "Preparar los datos del recorrido";
    private readonly List<Func<Task>> _limpiezas = [];

    private Task SinDatosSensiblesAsync(Func<Task> recorrido) =>
        RecorridoInbound.EjecutarAsync(recorrido, () => _paso, _limpiezas);

    private Task ConIdentidadDeLauraAsync(Func<string, string, string, int, Task> recorrido) =>
        SinDatosSensiblesAsync(async () =>
        {
            // La otra prueba de regeneración puede haber avanzado ya la serie de Laura.
            var datos = await fixture.LeerValorSqlAsync(
                """
                SELECT concat_ws('|', count(*) OVER (), c."Id", e."TrabajadorOrigenId", e."DocumentoOrigenId",
                                 e."Id", cr."Serie", coalesce(f."MarcaExtranjeroCobrable"::text, ''))
                  FROM "EvidenciasInbound" e JOIN "TiposDocumento" t ON t."Id" = e."TipoDocumentoId"
                  JOIN "ContratosAcceso" c ON c."Id" = e."ContratoAccesoId"
                  JOIN "Centros" z ON z."Id" = c."CentroId"
                  JOIN "Trabajadores" f ON f."TenantId" = e."TenantOrigenId" AND f."Id" = e."TrabajadorOrigenId"
                  JOIN "Documentos" d ON d."TenantId" = f."TenantId" AND d."TrabajadorId" = f."Id" AND d."Id" = e."DocumentoOrigenId"
                  JOIN "CredencialesAcceso" cr ON cr."TenantId" = e."TenantId" AND cr."TenantOrigenId" = e."TenantOrigenId"
                       AND cr."TrabajadorOrigenId" = e."TrabajadorOrigenId" AND cr."Estado" = 'Emitida'
                 WHERE e."SujetoNombre" = @nombre AND t."Nombre" = @tipo AND z."Nombre" = @centro
                   AND NOT e."EstaEliminado" AND NOT cr."EstaEliminado" AND NOT d."EstaEliminado" AND d."SustituidoEnUtc" IS NULL
                   AND f."Nombre" = 'Laura' AND f."Nombre" || ' ' || f."Apellidos" = e."SujetoNombre"
                   AND f."Dni" = e."SujetoDocumentoIdentidad" AND NOT f."EstaEliminado" AND f."AnonimizadoEnUtc" IS NULL
                   AND c."Estado" = 'Activo' AND c."FechaCierreReal" IS NULL AND e."Estado" = 'Aceptada'
                """, ("nombre", NombreInicial), ("tipo", Formacion), ("centro", Zaragoza));
            if (datos.Split('|') is not ["1", var contrato, var trabajadora, var original, var evidencia, var serie, var marca])
                throw new InvalidOperationException();
            _limpiezas.Add(() => RestaurarIdentidadAsync(evidencia, marca));
            await recorrido(contrato, trabajadora, original, int.Parse(serie, CultureInfo.InvariantCulture));
        });

    [Fact]
    public Task El_nombre_conserva_el_carne_y_el_cambio_de_documento_exige_validar_y_regenerar() =>
        ConIdentidadDeLauraAsync(async (contrato, trabajadora, original, serie) =>
        {
            await using var contextoTec = await fixture.Browser.NewContextAsync(new() { AcceptDownloads = true });
            await using var navegadorConLector = await fixture.LanzarChromiumConLectorDePdfAsync();
            await using var contextoTce = await navegadorConLector.NewContextAsync();
            await using var contextoPorteria = await fixture.Browser.NewContextAsync();
            var tec = await EntrarAsync(contextoTec, "usuario.moncayo.inbound@caemanager.local");
            var gestora = await EntrarAsync(contextoTce, "gestora.deltasur.inbound@caemanager.local");
            var porteria = await EntrarAsync(contextoPorteria, "porteria.deltasur.inbound@caemanager.local");

            _paso = "Descargar el carné inicial y comprobar la aptitud en Zaragoza";
            await AbrirAsync(porteria, "inbound/control-acceso");
            var centro = await porteria.GetByRole(AriaRole.Link, new() { Name = Zaragoza, Exact = true })
                .GetAttributeAsync("href") ?? throw new InvalidOperationException();
            var anterior = await DescargarAsync(tec, NombreInicial);
            await ComprobarVerdeAsync(porteria, centro, anterior, NombreInicial);

            _paso = "Cambiar solo el nombre y comprobar que el carné sigue disponible";
            await AbrirAsync(tec, $"trabajadores/{trabajadora}");
            var cabecera = tec.Locator("[data-pieza=cabecera-identidad]");
            await Ayudas.SeleccionarPestanaAsync(tec, tec.GetByRole(AriaRole.Tab, new() { Name = "Ficha", Exact = true }), "Ficha");
            await Boton(tec.Locator("[data-caja=altas-plataforma]"), "Editar →").ClickAsync();
            var panel = tec.GetByRole(AriaRole.Dialog);
            var nombre = panel.GetByLabel("Nombre", new() { Exact = true });
            await Expect(nombre).ToHaveValueAsync("Laura");
            await nombre.FillAsync("Elena");
            await Boton(panel, "Guardar y terminar").ClickAsync();
            await Expect(panel).ToBeHiddenAsync();
            await Expect(cabecera.Locator("h1")).ToHaveTextAsync(NombreCorregido);
            await Expect(Boton(await CarneAsync(tec, NombreCorregido), "Descargar carné")).ToBeEnabledAsync();
            // La portería muestra la instantánea de la emisión, incluso tras corregir solo el nombre.
            await ComprobarVerdeAsync(porteria, centro, anterior, NombreInicial);
            var fila = gestora.Locator($"[data-pieza=credenciales-contrato] tr[data-trabajador='{trabajadora}']");
            var estado = fila.Locator("[data-pieza=estado-credencial]");
            await AbrirTrabajadoresAsync(gestora, contrato);
            await Expect(estado).ToHaveTextAsync($"Emitida · serie {serie}", new() { Timeout = EsperaMs });
            await Expect(estado).Not.ToContainTextAsync(Reemision);

            _paso = "Corregir el documento de identidad en el Tenant TEC";
            await AbrirAsync(tec, $"trabajadores/{trabajadora}");
            var acciones = Boton(cabecera, "Más acciones");
            await Ayudas.PulsarAccionDeMenuAsync(acciones, "Corregir documento de identidad");
            await panel.GetByLabel("Documento de identidad").FillAsync(Ayudas.GenerarDniValido(78_314_602));
            await Boton(panel, "Guardar documento").ClickAsync();
            await Expect(panel).ToBeHiddenAsync();

            _paso = "Exigir una evidencia actual antes de regenerar en el Tenant TCE";
            var menu = fila.Locator(".menu-acciones-disparador");
            await AbrirTrabajadoresAsync(gestora, contrato);
            await Expect(estado).ToContainTextAsync(Reemision, new() { Timeout = EsperaMs });
            await Expect(estado).ToContainTextAsync("Primero hay que validar una evidencia");
            var opciones = await Ayudas.AbrirMenuAccionesAsync(menu);
            await Expect(opciones.GetByRole(AriaRole.Menuitem, new() { Name = Regenerar })).ToBeDisabledAsync();

            _paso = "Bloquear la descarga y denegar la entrada con el QR anterior";
            var carne = await CarneAsync(tec, NombreCorregido);
            await Expect(carne).ToContainTextAsync("No disponible");
            await Expect(Boton(carne, "Descargar carné")).ToHaveCountAsync(0);
            var rojo = await LeerEnPorteriaAsync(porteria, centro, anterior);
            await Expect(rojo).ToHaveAttributeAsync("data-estado", "rojo");
            await Expect(rojo).ToContainTextAsync("La credencial de acceso ya no permite entrar.");
            await Expect(porteria.Locator("[data-accion=registrar-entrada]")).ToHaveCountAsync(0);

            _paso = "Renovar el original de formación en el Tenant TEC";
            await RenovarFormacionAsync(tec, original);
            _paso = "Validar la formación de la Trabajadora con su identidad actual";
            await ValidarFormacionAsync(gestora);

            _paso = "Regenerar la credencial y comprobar el cambio de serie";
            await AbrirTrabajadoresAsync(gestora, contrato);
            await Expect(fila).ToContainTextAsync(NombreCorregido, new() { Timeout = EsperaMs });
            await Expect(estado).ToContainTextAsync(Reemision);
            await Ayudas.PulsarAccionDeMenuAsync(menu, Regenerar);
            await Boton(gestora.GetByRole(AriaRole.Dialog), Regenerar).ClickAsync();
            await Expect(estado).ToHaveTextAsync($"Emitida · serie {serie + 1}", new() { Timeout = EsperaMs });
            await Expect(estado).Not.ToContainTextAsync(Reemision);

            _paso = "Descargar el nuevo carné y comprobar la entrada en Zaragoza";
            var nuevo = await DescargarAsync(tec, NombreCorregido);
            await ComprobarVerdeAsync(porteria, centro, nuevo, NombreCorregido);
            _paso = "Comprobar que regenerar no rehabilita el QR anterior";
            await Expect(await LeerEnPorteriaAsync(porteria, centro, anterior)).ToHaveAttributeAsync("data-estado", "rojo");
            await Expect(porteria.Locator("[data-accion=registrar-entrada]")).ToHaveCountAsync(0);
        });

    private async Task RestaurarIdentidadAsync(string evidenciaInicial, string marca)
    {
        _paso = "Restaurar la identidad de Laura y la formación inicial sin retroceder la serie";
        // La evidencia sembrada conserva el documento inicial. La renovación puede haber llegado
        // solo al Tenant TEC, estar pendiente de validación o haber servido ya para regenerar.
        var nuevo = await fixture.LeerValorSqlAsync(
            """
            WITH inicial AS (
                SELECT e.*, d."SustituidoPorDocumentoId" AS nuevo
                  FROM "EvidenciasInbound" e JOIN "Documentos" d ON d."TenantId" = e."TenantOrigenId"
                   AND d."Id" = e."DocumentoOrigenId" AND d."TrabajadorId" = e."TrabajadorOrigenId"
                 WHERE e."Id" = CAST(@evidencia AS uuid)
            ), ficha AS (
                UPDATE "Trabajadores" t SET "Nombre" = 'Laura', "Dni" = i."SujetoDocumentoIdentidad",
                       "MarcaExtranjeroCobrable" = nullif(@marca, '')::boolean
                  FROM inicial i WHERE t."Id" = i."TrabajadorOrigenId" AND t."TenantId" = i."TenantOrigenId"
                RETURNING t."Id", t."TenantId", t."Nombre", t."Apellidos", t."Dni"
            ), original AS (
                UPDATE "Documentos" d SET "SustituidoPorDocumentoId" = NULL, "SustituidoEnUtc" = NULL, "MotivoSustitucion" = NULL
                  FROM inicial i WHERE d."TenantId" = i."TenantOrigenId" AND d."Id" = i."DocumentoOrigenId" AND i.nuevo IS NOT NULL
            ), renovacion AS (
                UPDATE "Documentos" d SET "EstaEliminado" = true, "EliminadoEnUtc" = now()
                  FROM inicial i WHERE d."TenantId" = i."TenantOrigenId" AND d."Id" = i.nuevo AND d."TrabajadorId" = i."TrabajadorOrigenId"
            ), veredictosRenovacion AS (
                DELETE FROM "VeredictosInbound" v USING inicial i
                 WHERE v."TenantId" = i."TenantId" AND v."TenantOrigenId" = i."TenantOrigenId"
                   AND v."DocumentoOrigenId" = i.nuevo
            ), evidenciaRenovada AS (
                UPDATE "EvidenciasInbound" e
                   SET "EstaEliminado" = true, "EliminadoEnUtc" = now(),
                       "SujetoNombre" = i."SujetoNombre", "SujetoDocumentoIdentidad" = i."SujetoDocumentoIdentidad"
                  FROM inicial i WHERE e."TenantId" = i."TenantId" AND e."TenantOrigenId" = i."TenantOrigenId"
                   AND e."ContratoAccesoId" = i."ContratoAccesoId" AND e."TrabajadorOrigenId" = i."TrabajadorOrigenId"
                   AND e."DocumentoOrigenId" = i.nuevo
            )
            UPDATE "CredencialesAcceso" cr
               SET "SujetoNombre" = f."Nombre" || ' ' || f."Apellidos", "SujetoDocumentoIdentidad" = f."Dni"
              FROM inicial i JOIN ficha f ON f."Id" = i."TrabajadorOrigenId" AND f."TenantId" = i."TenantOrigenId"
             WHERE cr."TenantId" = i."TenantId" AND cr."TenantOrigenId" = f."TenantId" AND cr."TrabajadorOrigenId" = f."Id"
               AND cr."Estado" = 'Emitida' AND NOT cr."EstaEliminado"
            RETURNING coalesce(i.nuevo::text, '')
            """, ("evidencia", evidenciaInicial), ("marca", marca));

        // Tras restaurar el DNI ya ha actuado el disparador de la ficha. Una serie anterior
        // no recupera la vigencia al volver al DNI original.
        await fixture.EjecutarSqlAsync("""
            UPDATE "CredencialesAcceso" cr SET "Serie" = cr."Serie" + 1
              FROM "EvidenciasInbound" e
              JOIN "GeneracionesIdentidad" g ON g."TenantId" = e."TenantOrigenId" AND g."TrabajadorId" = e."TrabajadorOrigenId"
             WHERE e."Id" = CAST(@evidencia AS uuid) AND cr."TenantId" = e."TenantId"
               AND cr."TenantOrigenId" = e."TenantOrigenId" AND cr."TrabajadorOrigenId" = e."TrabajadorOrigenId"
               AND cr."Estado" = 'Emitida' AND NOT cr."EstaEliminado"
               AND NOT EXISTS (SELECT FROM "GeneracionesCarne" s WHERE s."TenantId" = cr."TenantId"
                   AND s."CredencialId" = cr."Id" AND s."Serie" = cr."Serie" AND s."Generacion" = g."Generacion")
            """, ("evidencia", evidenciaInicial));

        _paso = "Comprobar la ficha de Laura, su única credencial emitida y la ausencia de veredictos de la renovación";
        var coincide = await fixture.LeerValorSqlAsync(
            """
            SELECT count(*) = 1 AND bool_and(
                   NOT cr."EstaEliminado" AND NOT f."EstaEliminado" AND f."AnonimizadoEnUtc" IS NULL
                   AND f."MarcaExtranjeroCobrable" IS NOT DISTINCT FROM nullif(@marca, '')::boolean
                   AND f."Dni" = e."SujetoDocumentoIdentidad" AND cr."SujetoDocumentoIdentidad" = f."Dni"
                   AND coalesce(g."Generacion", 0) = coalesce(s."Generacion", 0)
                   AND cr."SujetoNombre" = f."Nombre" || ' ' || f."Apellidos" AND cr."SujetoNombre" = @nombre
                   AND NOT e."EstaEliminado" AND e."Estado" = 'Aceptada' AND NOT d."EstaEliminado" AND d."SustituidoEnUtc" IS NULL
                   AND NOT EXISTS (
                       SELECT 1 FROM "VeredictosInbound" v
                        WHERE v."TenantId" = e."TenantId" AND v."DocumentoOrigenId" = CAST(nullif(@nuevo, '') AS uuid)))
              FROM "EvidenciasInbound" e
              JOIN "Trabajadores" f ON f."TenantId" = e."TenantOrigenId" AND f."Id" = e."TrabajadorOrigenId"
              JOIN "Documentos" d ON d."TenantId" = f."TenantId" AND d."Id" = e."DocumentoOrigenId"
              JOIN "CredencialesAcceso" cr ON cr."TenantId" = e."TenantId" AND cr."TenantOrigenId" = f."TenantId"
               AND cr."TrabajadorOrigenId" = f."Id" AND cr."Estado" = 'Emitida'
              LEFT JOIN "GeneracionesIdentidad" g ON g."TenantId" = f."TenantId" AND g."TrabajadorId" = f."Id"
              LEFT JOIN "GeneracionesCarne" s ON s."TenantId" = cr."TenantId" AND s."CredencialId" = cr."Id" AND s."Serie" = cr."Serie"
             WHERE e."Id" = CAST(@evidencia AS uuid)
            """, ("evidencia", evidenciaInicial), ("marca", marca), ("nombre", NombreInicial), ("nuevo", nuevo));
        Assert.Equal(bool.TrueString, coincide);
    }

    private async Task<ILocator> CarneAsync(IPage tec, string nombre)
    {
        await AbrirAsync(tec, "inbound/credenciales");
        // Con una sola Empresa empleadora el carné omite su nombre. Comprobamos la Empresa por el filtro y la celda por separado.
        const string empresa = "Montajes Moncayo S.L.";
        await tec.Locator("input[data-filtro-pantalla]").FillAsync(empresa);
        await Expect(tec.Locator(".barra-filtros-pastillas .chip-filtro")).ToContainTextAsync($"Búsqueda: {empresa}", new() { Timeout = EsperaMs });
        var fila = tec.Locator("tr[data-credencial]").Filter(new()
        {
            Has = tec.GetByRole(AriaRole.Cell, new() { Name = nombre, Exact = true }),
        }).Filter(new() { Has = tec.GetByRole(AriaRole.Cell, new() { Name = Zaragoza }) });
        await Expect(fila).ToContainTextAsync(Zaragoza, new() { Timeout = EsperaMs });
        return fila;
    }

    private async Task<string> DescargarAsync(IPage tec, string nombre)
    {
        var descargar = Boton(await CarneAsync(tec, nombre), "Descargar carné");
        var descarga = await tec.RunAndWaitForDownloadAsync(() => descargar.ClickAsync());
        var ruta = await descarga.PathAsync() ?? throw new InvalidOperationException();
        return LectorQrDeCarnePdf.LeerToken(await File.ReadAllBytesAsync(ruta));
    }

    private async Task<ILocator> LeerEnPorteriaAsync(IPage porteria, string centro, string lectura)
    {
        // La navegación completa descarta el veredicto anterior, también al repetir un verde.
        await AbrirAsync(porteria, centro.TrimStart('/'));
        await Expect(porteria.Locator("[data-pieza=porteria-lectura]")).ToBeVisibleAsync(new() { Timeout = EsperaMs });
        var campo = porteria.Locator("[data-pieza=porteria-codigo]");
        await campo.FillAsync(lectura);
        await campo.PressAsync("Enter");
        var resultado = porteria.Locator("[data-pieza=porteria-resultado]");
        await Expect(resultado).ToBeVisibleAsync(new() { Timeout = EsperaMs });
        return resultado;
    }

    private async Task ComprobarVerdeAsync(IPage porteria, string centro, string lectura, string nombre)
    {
        var resultado = await LeerEnPorteriaAsync(porteria, centro, lectura);
        await Expect(resultado).ToHaveAttributeAsync("data-estado", "verde");
        await Expect(resultado.Locator("[data-dato=nombre]")).ToHaveTextAsync(nombre);
        await Expect(porteria.Locator("[data-accion=registrar-entrada]")).ToBeEnabledAsync();
    }

    private async Task AbrirTrabajadoresAsync(IPage gestora, string contrato)
    {
        await AbrirAsync(gestora, $"inbound/contratos/{contrato}");
        await Ayudas.SeleccionarPestanaAsync(gestora, gestora.GetByRole(AriaRole.Tab, new() { Name = "Trabajadores" }), "Trabajadores");
    }

    private async Task RenovarFormacionAsync(IPage tec, string original)
    {
        // El requisito vigente ya validado no ofrece «Subir». Renovar con otro PDF crea una nueva versión.
        await AbrirAsync(tec, $"documentos/{original}");
        await tec.GetByRole(AriaRole.Button, new() { Name = "Renovar", Exact = true }).ClickAsync();
        var panel = tec.GetByRole(AriaRole.Dialog);
        var pdf = Ayudas.GenerarPdfDePruebaEnDisco("formacion.pdf");
        _limpiezas.Add(() =>
        {
            _paso = "Eliminar el PDF temporal de formación";
            File.Delete(pdf);
            return Task.CompletedTask;
        });
        await panel.Locator(".zona-soltar-archivo-input").SetInputFilesAsync(pdf);
        await Expect(panel.Locator(".zona-soltar-archivo-fila-nombre")).ToHaveTextAsync(Path.GetFileName(pdf), new() { Timeout = EsperaMs });
        // Adjuntar el archivo borra la fecha anterior. El tipo calcula su propio vencimiento.
        await Ayudas.RellenarFechaAsync(panel.GetByLabel("Fecha de emisión", new() { Exact = true }), Ayudas.HoyDeNegocio().AddDays(-1));
        await Boton(panel, "Guardar").ClickAsync();
        await Expect(panel).ToBeHiddenAsync(new() { Timeout = EsperaMs });
    }

    private async Task ValidarFormacionAsync(IPage gestora)
    {
        await AbrirAsync(gestora, "inbound/validacion");
        await Ayudas.ElegirAgrupacionAsync(gestora, "Sin agrupar", new System.Text.RegularExpressions.Regex("^Agrupar: no$"));
        var fila = gestora.GetByRole(AriaRole.Row, new() { Name = Formacion })
            .Filter(new() { Has = gestora.GetByRole(AriaRole.Link, new() { Name = NombreCorregido, Exact = true }) })
            .Filter(new() { Has = Ayudas.CeldaConTexto(gestora, Zaragoza) });
        await fila.Locator("a.dpv-titular").ClickAsync();
        await Expect(gestora.Locator(".vd-pendientes-boton .vd-requerimiento")).ToHaveTextAsync(Formacion, new() { Timeout = EsperaMs });
        await Expect(gestora.Locator(".vd-archivo")).ToHaveTextAsync("Documento", new() { Timeout = EsperaMs });
        var documento = await ComprobarDocumentoEntregadoAlVisorAsync(gestora);
        await Expect(gestora.GetByRole(AriaRole.Button, new() { Name = "Validar documento", Exact = true })).ToBeDisabledAsync();
        await Ayudas.ConfirmarLecturaDelOriginalAsync(gestora);
        await gestora.GetByLabel("Al terminar, pasar al siguiente").UncheckAsync();
        await gestora.GetByRole(AriaRole.Button, new() { Name = "Validar documento", Exact = true }).ClickAsync();
        await Expect(Boton(gestora.GetByRole(AriaRole.Dialog), "Validar documento")).ToBeVisibleAsync(new() { Timeout = EsperaMs });
        // Se vuelve a contar aquí y no tras decidir: registrar la decisión lee el original en el servidor y deja su propia apertura.
        Assert.Equal("1", await AperturasAsync(documento));
        await Boton(gestora.GetByRole(AriaRole.Dialog), "Validar documento").ClickAsync();
        var aviso = gestora.Locator(".avd-mensaje");
        await Expect(aviso).ToContainTextAsync("Decisión registrada.", new() { Timeout = EsperaMs });
        // Una lectura de la cola tras vencer «Deshacer» materializa el veredicto.
        await Expect(aviso).ToBeHiddenAsync(new() { Timeout = EsperaMs });
        await AbrirAsync(gestora, "inbound/validacion");
        await Expect(Ayudas.DesplegableAgrupar(gestora)).ToBeVisibleAsync(new() { Timeout = EsperaMs });
    }

    /// <summary>
    /// El documento se pide y se entrega al visor sin descargarlo, y eso deja una única apertura en el Tenant propietario. No
    /// comprueba que el navegador llegue a dibujar el PDF.
    /// </summary>
    private async Task<string> ComprobarDocumentoEntregadoAlVisorAsync(IPage gestora)
    {
        var visor = gestora.Locator(".vdv");
        await Expect(visor.Locator("iframe")).ToBeVisibleAsync(new() { Timeout = EsperaMs });
        // «Cargando documento…» se quita cuando el servidor empieza a entregar; si no puede mostrarse, sale un aviso.
        await Expect(visor.GetByRole(AriaRole.Status)).ToHaveCountAsync(0, new() { Timeout = EsperaMs });
        await Expect(visor.GetByRole(AriaRole.Alert)).ToHaveCountAsync(0);

        var descarga = await gestora.Locator("a.vd-descargar").GetAttributeAsync("href") ?? throw new InvalidOperationException();
        var documento = Regex.Match(descarga, "/documentos/([0-9a-fA-F-]{36})/archivo").Groups[1].Value;
        Assert.Equal("1", await AperturasAsync(documento));
        return documento;
    }

    private Task<string> AperturasAsync(string documento) => fixture.LeerValorSqlAsync(
        """SELECT count(*) FROM "AccesosLecturaInbound" WHERE "Tipo" = 'Apertura' AND "DocumentoId" = CAST(@documento AS uuid)""",
        ("documento", documento));

    [Fact]
    public Task La_porteria_activada_solo_ve_su_Centro_y_cancelar_conserva_la_asignacion() =>
        SinDatosSensiblesAsync(async () =>
        {
            _paso = "Crear la cuenta de portería como Administrador del Tenant TCE";
            await using var contextoTce = await fixture.Browser.NewContextAsync();
            await contextoTce.GrantPermissionsAsync(["clipboard-write", "clipboard-read"]);
            await using var contextoPorteria = await fixture.Browser.NewContextAsync();
            var administracion = await EntrarAsync(contextoTce, "admin.deltasur.inbound@caemanager.local");
            var correo = $"porteria.{Guid.NewGuid():N}@caemanager.local";
            _limpiezas.Add(() => EliminarCuentaPorteriaAsync(correo));
            await AbrirAsync(administracion, "usuarios");
            await Boton(administracion.Locator(".cabecera-listado-primaria"), "+ Nuevo usuario").ClickAsync();
            var panel = administracion.Locator(".drawer-panel");
            await panel.GetByLabel("Correo").FillAsync(correo);
            const string nombrePorteria = "Portería de Teruel";
            await panel.GetByLabel("Nombre completo").FillAsync(nombrePorteria);
            await panel.GetByLabel("Rol").SelectOptionAsync(new SelectOptionValue { Value = "ControlAcceso" });
            await Boton(panel.Locator(".drawer-pie"), "Crear y enviar enlace").ClickAsync();
            await Expect(panel).ToBeHiddenAsync(new() { Timeout = EsperaMs });

            _paso = "Comprobar el fallo del envío y generar un enlace nuevo para la cuenta pendiente";
            var enlace = await RegenerarYCopiarEnlaceAsync(administracion, correo);

            _paso = "Activar la cuenta con el enlace nuevo e iniciar sesión en un navegador independiente";
            var porteria = await contextoPorteria.NewPageAsync();
            await porteria.GotoAsync(enlace);
            await EnviarContrasenaAsync(porteria);
            await Expect(porteria.GetByRole(AriaRole.Heading, new() { Name = "Contraseña actualizada", Exact = true }))
                .ToBeVisibleAsync(new() { Timeout = EsperaMs });
            await Ayudas.IniciarSesionAsync(porteria, fixture.BaseUrl, correo, Ayudas.ContrasenaUsuariosPrueba);
            await AbrirAsync(porteria, "inbound/control-acceso");
            var terminos = porteria.GetByRole(AriaRole.Dialog, new() { Name = "Términos y Condiciones", Exact = true });
            await terminos.GetByRole(AriaRole.Checkbox).CheckAsync();
            await Boton(terminos, "Aceptar y continuar").ClickAsync();
            await Expect(terminos).ToBeHiddenAsync();
            await Expect(porteria.GetByRole(AriaRole.Heading, new() { Name = "Todavía no tienes ningún Centro asignado", Exact = true }))
                .ToBeVisibleAsync();

            _paso = "Asignar solo el Centro de Trabajo de Teruel";
            var dialogo = administracion.GetByRole(AriaRole.Dialog, new() { Name = $"Centros de {nombrePorteria}", Exact = true });
            var teruel = dialogo.GetByRole(AriaRole.Checkbox, new() { Name = Teruel });
            var zaragoza = dialogo.GetByRole(AriaRole.Checkbox, new() { Name = Zaragoza });
            await AbrirAsignacionAsync(administracion, correo);
            await Expect(teruel).Not.ToBeCheckedAsync();
            await Expect(zaragoza).Not.ToBeCheckedAsync();
            await teruel.CheckAsync();
            await Boton(dialogo, "Guardar").ClickAsync();
            await Expect(administracion).ToHaveURLAsync($"{fixture.BaseUrl}/usuarios", new() { Timeout = EsperaMs });

            _paso = "Cambiar Teruel por Zaragoza y cancelar";
            await AbrirAsignacionAsync(administracion, correo);
            await Expect(teruel).ToBeCheckedAsync();
            await Expect(zaragoza).Not.ToBeCheckedAsync();
            await teruel.UncheckAsync();
            await zaragoza.CheckAsync();
            await Expect(teruel).Not.ToBeCheckedAsync();
            await Expect(zaragoza).ToBeCheckedAsync();
            await Boton(dialogo, "Cancelar").ClickAsync();
            var descarte = administracion.GetByRole(AriaRole.Dialog, new() { Name = "¿Descartar cambios?", Exact = true });
            await Expect(descarte).ToBeVisibleAsync(new() { Timeout = EsperaMs });
            await Boton(descarte, "Descartar cambios").ClickAsync();
            await Expect(administracion).ToHaveURLAsync($"{fixture.BaseUrl}/usuarios", new() { Timeout = EsperaMs });

            _paso = "Comprobar que Mis Centros conserva únicamente Teruel";
            await AbrirAsync(porteria, "inbound/control-acceso");
            await Expect(porteria.Locator("[data-pieza=mis-centros] tr[data-centro]")).ToHaveTextAsync(new[] { Teruel }, new() { Timeout = EsperaMs });

            _paso = "Denegar la apertura directa de la portería de Zaragoza";
            var centro = await fixture.LeerValorSqlAsync(
                """
                SELECT min(z."Id"::text) FROM "Centros" z JOIN "AspNetUsers" u ON u."TenantId" = z."TenantId"
                 WHERE u."NormalizedEmail" = upper(@correo) AND z."Nombre" = @centro AND NOT z."EstaEliminado"
                HAVING count(*) = 1
                """, ("correo", correo), ("centro", Zaragoza));
            await AbrirAsync(porteria, $"inbound/porteria/{centro}");
            await Expect(porteria.Locator("[data-pieza=porteria-no-asignado]")).ToBeVisibleAsync(new() { Timeout = EsperaMs });
            await Expect(porteria.Locator("[data-pieza=porteria-lectura]")).ToHaveCountAsync(0);
        });

    private async Task EliminarCuentaPorteriaAsync(string correo)
    {
        _paso = "Eliminar la cuenta de portería de prueba y sus Centros asignados";
        await fixture.EjecutarSqlAsync(
            """
            WITH cuenta AS (
                DELETE FROM "AspNetUsers" WHERE "NormalizedEmail" = upper(@correo) RETURNING "TenantId", "Id"
            )
            DELETE FROM "UsuariosControlAccesoCentro" a USING cuenta c
             WHERE a."TenantId" = c."TenantId" AND a."UsuarioId" = c."Id"
            """, ("correo", correo));
    }

    private static async Task EnviarContrasenaAsync(IPage pagina)
    {
        await pagina.Locator("#password-nueva").FillAsync(Ayudas.ContrasenaUsuariosPrueba);
        await pagina.Locator("#password-confirmar").FillAsync(Ayudas.ContrasenaUsuariosPrueba);
        await pagina.Locator("button[type=submit]").ClickAsync();
    }

    private async Task<string> RegenerarYCopiarEnlaceAsync(IPage administracion, string correo)
    {
        var fallo = administracion.GetByRole(AriaRole.Dialog, new() { Name = "No pudimos enviar el correo", Exact = true });
        await Expect(fallo).ToBeVisibleAsync(new() { Timeout = EsperaMs });
        var anterior = await LeerEnlaceAsync(fallo);
        await Boton(fallo.Locator(".modal-pie"), "Cerrar").ClickAsync();
        await Expect(fallo).ToBeHiddenAsync();

        // Tras regenerar el enlace, la página ya no ofrece el formulario. Lo abrimos antes para probar también el envío.
        await using var contextoAnterior = await fixture.Browser.NewContextAsync();
        var paginaAnterior = await contextoAnterior.NewPageAsync();
        await paginaAnterior.GotoAsync(anterior);
        await Expect(paginaAnterior.Locator("#password-nueva")).ToBeVisibleAsync(new() { Timeout = EsperaMs });

        var fila = await BuscarCuentaAsync(administracion, correo);
        await Expect(fila).ToContainTextAsync("Pendiente de activar", new() { Timeout = EsperaMs });
        await Ayudas.PulsarAccionDeMenuAsync(fila.Locator(".menu-acciones-disparador"), "Editar");
        await Boton(administracion.Locator(".drawer-panel"), "Generar enlace nuevo").ClickAsync();

        var entrega = administracion.GetByRole(AriaRole.Dialog, new() { Name = "Enlace de activación", Exact = true });
        await Expect(entrega).ToContainTextAsync("El enlace anterior deja de valer.", new() { Timeout = EsperaMs });
        var nuevo = await LeerEnlaceAsync(entrega);
        Assert.True(nuevo != anterior, "La ficha sigue mostrando el enlace anterior.");

        _paso = "Comprobar que el enlace anterior ya no permite fijar la contraseña";
        await EnviarContrasenaAsync(paginaAnterior);
        await ComprobarRechazoAsync();
        await paginaAnterior.GotoAsync(anterior);
        await ComprobarRechazoAsync();

        _paso = "Copiar el enlace nuevo de portería";
        await administracion.BringToFrontAsync();
        await Boton(entrega, "Copiar enlace").ClickAsync();
        var copiado = await Ayudas.EsperarPortapapelesAsync(administracion, nuevo, timeoutMs: EsperaMs);
        Assert.True(copiado == nuevo, "El portapapeles no contiene el enlace nuevo.");
        return copiado;

        async Task ComprobarRechazoAsync()
        {
            await Expect(paginaAnterior.GetByRole(AriaRole.Heading, new() { Name = "Enlace no válido", Exact = true }))
                .ToBeVisibleAsync(new() { Timeout = EsperaMs });
            await Expect(paginaAnterior.Locator(".acceso-explica")).ToHaveTextAsync(
                "Este enlace para restablecer la contraseña no es válido o ya caducó. Pide uno nuevo.", new() { Timeout = EsperaMs });
        }

        async Task<string> LeerEnlaceAsync(ILocator dialogo)
        {
            var enlace = (await dialogo.Locator(".enlace-activacion").InnerTextAsync()).Trim();
            if (!enlace.StartsWith($"{fixture.BaseUrl}/cuenta/restablecer-contrasena?", StringComparison.Ordinal))
                throw new InvalidOperationException();
            return enlace;
        }
    }

    private async Task<ILocator> BuscarCuentaAsync(IPage administracion, string correo)
    {
        await AbrirAsync(administracion, "usuarios");
        await administracion.GetByPlaceholder("Filtrar esta pantalla: nombre o correo").FillAsync(correo);
        return administracion.GetByRole(AriaRole.Row, new() { Name = correo });
    }

    private async Task AbrirAsignacionAsync(IPage administracion, string correo)
    {
        var fila = await BuscarCuentaAsync(administracion, correo);
        await Ayudas.PulsarAccionDeMenuAsync(fila.Locator(".menu-acciones-disparador"), "Asignar Centros");
        await Expect(administracion.GetByRole(AriaRole.Checkbox, new() { Name = Teruel })).ToBeVisibleAsync(new() { Timeout = EsperaMs });
    }

    private async Task<IPage> EntrarAsync(IBrowserContext contexto, string correo)
    {
        var pagina = await contexto.NewPageAsync();
        await Ayudas.IniciarSesionAsync(pagina, fixture.BaseUrl, correo, Ayudas.ContrasenaUsuariosPrueba);
        return pagina;
    }

    private Task AbrirAsync(IPage pagina, string ruta) =>
        Ayudas.NavegarYEsperarAsync(pagina, $"{fixture.BaseUrl}/{ruta}");

    private static ILocator Boton(ILocator contenedor, string nombre) =>
        contenedor.GetByRole(AriaRole.Button, new() { Name = nombre, Exact = true });
}

// Los contextos no graban trazas. Los mensajes de Playwright pueden incluir el DOM, la URL o valores de campos: de un fallo solo se
// publican el paso, el tipo de la excepción y en qué método, fichero y línea de las pruebas ocurrió.
internal static class RecorridoInbound
{
    internal static async Task EjecutarAsync(Func<Task> recorrido, Func<string> paso, IEnumerable<Func<Task>> limpiezas)
    {
        var fallos = new List<string>();
        try
        {
            await IntentarAsync(recorrido);
        }
        finally
        {
            foreach (var limpieza in limpiezas)
                await IntentarAsync(limpieza);
        }
        if (fallos.Count > 0)
            throw new InvalidOperationException(string.Join(" ", fallos));

        async Task IntentarAsync(Func<Task> accion)
        {
            try
            {
                await accion();
            }
            catch (Exception error)
            {
                fallos.Add($"Falló el paso «{paso()}» ({error.GetType().Name}) en {Lugar(error)}.");
            }
        }
    }

    /// <summary>De la comprobación que falló hacia quien la pidió, con los marcos de estas pruebas y sin argumentos ni mensajes.</summary>
    private static string Lugar(Exception error)
    {
        var marcos = new StackTrace(error, fNeedFileInfo: true).GetFrames()
            .Where(m => Path.GetFileName(m.GetFileName())?.Contains("E2ETests", StringComparison.Ordinal) == true)
            .Select(m => $"{Metodo(m)} ({Path.GetFileName(m.GetFileName())}:{m.GetFileLineNumber()})")
            .Distinct().ToList();
        return marcos.Count == 0 ? "un lugar sin información de línea" : string.Join(" ← ", marcos);
    }

    // Un método asíncrono aparece en la pila como MoveNext de un tipo «<Nombre>d__N».
    private static string Metodo(StackFrame marco)
    {
        var metodo = marco.GetMethod();
        var nombre = metodo?.Name == "MoveNext" ? metodo.DeclaringType?.Name : metodo?.Name;
        return nombre is null ? "?" : Regex.Match(nombre, @"<+(\w+)>") is { Success: true } hallado ? hallado.Groups[1].Value : nombre;
    }
}
