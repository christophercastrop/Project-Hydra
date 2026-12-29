using Microsoft.Playwright;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace CaeManager.E2ETests;

public partial class VisitasFilaSinMenuE2ETests
{
    [Fact]
    public async Task Cambiar_de_Cliente_empresarial_desvincula_la_conversacion_y_reabrir_la_sugerencia_lleva_a_la_misma_Visita()
    {
        await using var contexto = await fixture.Browser.NewContextAsync();
        var page = await contexto.NewPageAsync();
        await Ayudas.IniciarSesionAsync(page, fixture.BaseUrl, Ayudas.EmailPrueba("gestorcae", 1), Ayudas.ContrasenaUsuariosPrueba);
        await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}/visitas");
        await page.GetByRole(AriaRole.Button, new() { Name = "+ Nueva visita", Exact = true }).ClickAsync();
        var alta = page.GetByRole(AriaRole.Dialog, new() { Name = "Nueva visita", Exact = true });
        var centro = alta.GetByLabel("Centro", new() { Exact = true });
        // El alta ya ha cargado los Centros de Trabajo de la cartera cuando muestra el selector.
        await Expect(centro).ToBeVisibleAsync();
        var visibles = await centro.Locator("option[value]:not([value=''])")
            .EvaluateAllAsync<string[]>("opciones => opciones.map(o => o.value)");
        // Dos Clientes empresariales distintos y un Trabajador asignado al destino, con nombre inequívoco en el selector.
        var datos = await fixture.LeerValorSqlAsync("""
            WITH visibles AS (
                SELECT * FROM "Centros" WHERE "Id" = ANY(string_to_array(@visibles, ',')::uuid[])
            )
            SELECT concat_ws('|', origen."Id", destino."Id", t."Nombre" || ' ' || t."Apellidos")
            FROM visibles destino
            JOIN visibles origen ON origen."TenantId" = destino."TenantId" AND origen."ClienteId" <> destino."ClienteId"
            JOIN "Asignaciones" a ON a."TenantId" = destino."TenantId" AND a."CentroId" = destino."Id" AND a."FechaBaja" IS NULL
            JOIN "Trabajadores" t ON t."TenantId" = a."TenantId" AND t."Id" = a."TrabajadorId"
            WHERE t."EmpresaId" = destino."EmpresaId" AND NOT t."EstaEliminado"
              AND NOT EXISTS (
                  SELECT 1 FROM "Trabajadores" otro WHERE otro."TenantId" = t."TenantId" AND otro."Id" <> t."Id"
                    AND NOT otro."EstaEliminado" AND otro."Nombre" = t."Nombre" AND otro."Apellidos" = t."Apellidos")
            ORDER BY destino."Id", origen."Id", t."Id" LIMIT 1
            """, ("visibles", string.Join(",", visibles)));
        if (datos.Split('|', 3) is not [var origen, var destino, var trabajador])
            throw new InvalidOperationException("Faltan datos de la Visita de prueba.");
        await alta.GetByRole(AriaRole.Button, new() { Name = "Cancelar", Exact = true }).ClickAsync();
        await Expect(alta).ToBeHiddenAsync();

        var sugerencia = Guid.NewGuid().ToString();
        var fecha = Ayudas.HoyDeNegocio().AddDays(400 + Random.Shared.Next(100_000)).ToString("yyyy-MM-dd");
        var insertadas = await fixture.EjecutarSqlAsync("""
            WITH conversacion AS (
                INSERT INTO "Conversaciones" ("Id", "TenantId", "ClienteId", "Asunto", "Canal", "CreadoEnUtc",
                    "EstaEliminado", "Estado", "EstadoDesdeUtc", "FechaUltimoMensajeUtc", "Prioridad", "Version")
                SELECT gen_random_uuid(), "TenantId", "ClienteId", 'Petición de visita', 0, now(),
                    false, 0, now(), now(), 0, gen_random_uuid() FROM "Centros" WHERE "Id" = @origen::uuid
                RETURNING "Id", "TenantId"
            ), mensaje AS (
                INSERT INTO "Mensajes" ("Id", "TenantId", "ConversacionId", "Canal", "Direccion",
                    "CuerpoHtml", "EsAutomatico", "FechaUtc", "Remitente")
                SELECT gen_random_uuid(), "TenantId", "Id", 0, 0, 'Visita', false, now(), 'obra@example.test'
                FROM conversacion RETURNING "Id", "TenantId"
            )
            INSERT INTO "SugerenciasVisitaCorreo" ("Id", "TenantId", "MensajeId", "CentroId", "Confianza",
                "ConfianzaCentro", "ConfianzaFechas", "CreadaEnUtc", "Resuelta", "Resumen", "FechaInicioSugerida", "FechaFinSugerida")
            SELECT @id::uuid, "TenantId", "Id", @origen::uuid, 90, 90, 90, now(), false, 'Visita de obra',
                @fecha::date, @fecha::date FROM mensaje
            """, ("origen", origen), ("id", sugerencia), ("fecha", fecha));
        Assert.Equal(1, insertadas);

        var enlace = $"{fixture.BaseUrl}/visitas?sugerenciaId={sugerencia}";
        await Ayudas.NavegarYEsperarAsync(page, enlace);
        await Expect(centro).ToHaveValueAsync(origen);
        var aviso = alta.Locator("[role=status][data-pieza=centro-de-otro-cliente]");
        await Expect(aviso).ToHaveTextAsync("");
        // Vaciar primero la selección evita confundir los relacionados del origen con los del destino.
        await centro.SelectOptionAsync("");
        var relacionados = alta.GetByRole(AriaRole.Checkbox, new() { Name = "Solo mostrar relacionados", Exact = true });
        await Expect(alta.Locator("input[type=checkbox]:checked")).ToHaveCountAsync(0);
        await centro.SelectOptionAsync(destino);
        await Expect(aviso).ToContainTextAsync("La visita se creará sin enviar el paquete documental a esa conversación ni enlazarla con ella");
        await Expect(relacionados).ToBeCheckedAsync();
        await alta.GetByLabel("Buscar en la lista", new() { Exact = true }).FillAsync(trabajador);
        await alta.GetByRole(AriaRole.Checkbox, new() { Name = trabajador, Exact = true }).CheckAsync();
        await Ayudas.EsperarVistaPreviaDeVisitaCalculadaAsync(alta);
        await alta.GetByRole(AriaRole.Button, new() { Name = "Guardar", Exact = true }).ClickAsync();
        await Expect(alta).ToBeHiddenAsync();

        await Ayudas.NavegarYEsperarAsync(page, enlace);
        await Expect(page).ToHaveURLAsync($"{fixture.BaseUrl}/visitas/{sugerencia}");
        await Expect(alta).ToHaveCountAsync(0);
        var coincidentes = await fixture.LeerValorSqlAsync("""
            SELECT count(*) FROM "Visitas" WHERE "CentroId" = @destino::uuid AND "FechaInicio" = @fecha::date
            HAVING bool_and("Id" = @id::uuid AND "ConversacionOrigenId" IS NULL)
            """, ("destino", destino), ("fecha", fecha), ("id", sugerencia));
        Assert.Equal("1", coincidentes);
    }
}
