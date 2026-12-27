using System.Text.RegularExpressions;
using Microsoft.Playwright;

namespace CaeManager.E2ETests;

/// <summary>
/// Las pantallas de quien gestiona muchas Empresas arrancan su circuito. El navegador devuelve al servidor, en un solo mensaje,
/// los descriptores de los componentes de la página y el estado del prerenderizado; por encima de 32 KB el hub cierra la
/// conexión y la pantalla se queda sin contenido, sin ningún error visible para la persona. Aquí se mide el mensaje entero, tal
/// como sale del navegador, y se comprueba que la pantalla se pinta.
///
/// <para>
/// La siembra de demo da al Operador CAE externo dos o tres Tenants beneficiarios. La prueba añade
/// las de <see cref="EmpresasAnadidas"/> copiando por SQL uno de los que ya opera, con su delegación y su Asignación de Operación, y
/// al acabar los retira: las demás clases de la colección no los ven.
/// </para>
/// </summary>
[Collection("AppCollectionEncargoAdministracion")]
public class ArranqueDelCircuitoE2ETests(WebAppFixtureEncargoAdministracion fixture)
{
    /// <summary>
    /// Las que añade la prueba, de menos a más. Con una caben en el estado las dos listas de Empresas y el mensaje es el mayor;
    /// con nueve, solo la del marco. Con más, ninguna: el mensaje es menor y la pantalla las lee otra vez.
    /// </summary>
    private static readonly int[] EmpresasAnadidas = [1, 9];

    /// <summary>Por debajo no es el mensaje de arranque: solo sus descriptores ya ocupan más.</summary>
    private const int MinimoBytesDelArranque = 10 * 1024;

    /// <summary>4 KB por debajo del corte: avisa antes de que una pantalla se quede en blanco.</summary>
    private const int MaximoBytes = 28 * 1024;

    private static readonly string[] Pantallas =
        ["/", "/documentos", "/clientes", "/centros", "/trabajadores", "/comunicaciones", "/calendario", "/usuarios", "/configuracion/params"];

    [Fact]
    public async Task Con_muchas_Empresas_operadas_cada_pantalla_arranca_con_margen_y_se_pinta()
    {
        await fixture.AsegurarEncargoAsync();
        var marca = $"Empresa operada {Guid.NewGuid().ToString("N")[..8]}";
        try
        {
            var anadidas = 0;
            foreach (var total in EmpresasAnadidas)
            {
                await SembrarEmpresasOperadasAsync(marca, desde: anadidas + 1, hasta: total);
                anadidas = total;
                await MedirPantallasAsync(marca, total);
            }
        }
        finally
        {
            await RetirarEmpresasOperadasAsync(marca);
        }
    }

    private async Task MedirPantallasAsync(string marca, int anadidas)
    {
        await using var contexto = await fixture.Browser.NewContextAsync();
        var page = await contexto.NewPageAsync();
        var mayor = 0;
        var arranque = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        page.WebSocket += (_, conexion) => conexion.FrameSent += (_, trama) =>
        {
            mayor = Math.Max(mayor, trama.Binary?.Length ?? 0);
            if (mayor > MinimoBytesDelArranque) arranque.TrySetResult();
        };
        await Ayudas.IniciarSesionAsync(page, fixture.BaseUrl, Ayudas.EmailAdministradorConsultora, Ayudas.ContrasenaUsuariosPrueba);

        // La precondición: las Empresas añadidas están en el marco de esta cuenta, que es lo que hace crecer el mensaje.
        await Ayudas.AbrirSelectorTenantAsync(page);
        await Assertions.Expect(page.GetByRole(AriaRole.Option, new() { NameRegex = new Regex(Regex.Escape(marca)) })).ToHaveCountAsync(anadidas);
        await page.Keyboard.PressAsync("Escape");

        foreach (var pantalla in Pantallas)
        {
            // Fuera de la página anterior: lo que aún enviara su circuito no cuenta para esta.
            await page.GotoAsync("about:blank");
            mayor = 0;
            arranque = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}{pantalla}");
            await arranque.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.DoesNotContain("/acceso-denegado", page.Url);

            // En «/» el título ya viene del prerenderizado: allí solo cuenta el tamaño. En las demás lo pinta el circuito.
            await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Level = 1 })).ToBeVisibleAsync(new() { Timeout = 15_000 });
            Assert.True(mayor < MaximoBytes, $"{pantalla}, con {anadidas} añadidas: el mensaje de arranque ocupa {mayor} bytes, más de {MaximoBytes}.");
        }
    }

    private async Task SembrarEmpresasOperadasAsync(string marca, int desde, int hasta)
    {
        for (var i = desde; i <= hasta; i++)
        {
            var filas = await fixture.EjecutarSqlAsync(
                """
                WITH modelo AS (
                    SELECT o."Id" AS operacion, o."OrigenId" AS delegacion, o."PropietarioTenantId" AS propietario
                    FROM "AsignacionesOperacion" o
                    JOIN "Tenants" propietario ON propietario."Id" = o."PropietarioTenantId"
                    JOIN "Tenants" operador ON operador."Id" = o."OperadorTenantId"
                    WHERE propietario."Nombre" = @modelo AND operador."Nombre" = @operador
                      AND NOT o."EsRaiz" AND o."Estado" = 'Vigente' AND o."Servicio" = 'Outbound'
                ), tenant AS (
                    INSERT INTO "Tenants"
                    SELECT (jsonb_populate_record(t, jsonb_build_object('Id', @tenant, 'Nombre', @nombre))).*
                    FROM "Tenants" t JOIN modelo ON t."Id" = modelo.propietario
                    RETURNING "Id"
                ), delegacion AS (
                    INSERT INTO "DelegacionesTenant"
                    SELECT (jsonb_populate_record(d, jsonb_build_object('Id', @delegacion, 'TenantClienteId', @tenant))).*
                    FROM "DelegacionesTenant" d JOIN modelo ON d."Id" = modelo.delegacion CROSS JOIN tenant
                    RETURNING "Id"
                )
                INSERT INTO "AsignacionesOperacion"
                SELECT (jsonb_populate_record(o, jsonb_build_object(
                    'Id', @operacion, 'PropietarioTenantId', @tenant, 'OrigenId', @delegacion))).*
                FROM "AsignacionesOperacion" o JOIN modelo ON o."Id" = modelo.operacion CROSS JOIN delegacion
                """,
                ("modelo", WebAppFixtureEncargoAdministracion.TenantSinEncargo),
                ("operador", Ayudas.NombreTenantConsultora),
                ("tenant", Guid.CreateVersion7().ToString()),
                ("nombre", $"{marca} número {i:00} S.L."),
                ("delegacion", Guid.CreateVersion7().ToString()),
                ("operacion", Guid.CreateVersion7().ToString()));
            Assert.Equal(1, filas);
        }
    }

    /// <summary>Lo que añadió <see cref="SembrarEmpresasOperadasAsync"/>, sin nada debajo, sale de la base.</summary>
    private async Task RetirarEmpresasOperadasAsync(string marca)
    {
        foreach (var sql in new[]
                 {
                     """DELETE FROM "AsignacionesOperacion" o USING "Tenants" t WHERE t."Id" = o."PropietarioTenantId" AND starts_with(t."Nombre", @marca)""",
                     """DELETE FROM "DelegacionesTenant" d USING "Tenants" t WHERE t."Id" = d."TenantClienteId" AND starts_with(t."Nombre", @marca)""",
                     """DELETE FROM "Tenants" WHERE starts_with("Nombre", @marca)""",
                 })
            await fixture.EjecutarSqlAsync(sql, ("marca", marca));
    }
}
