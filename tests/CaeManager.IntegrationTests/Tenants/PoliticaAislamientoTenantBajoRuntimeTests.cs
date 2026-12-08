using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Tenants;

/// <summary>
/// La política base <c>aislamiento_tenant</c> probada con SQL real bajo <c>cae_app_runtime</c>, no por su texto.
/// <c>CoberturaRlsDelModeloTests</c> comprueba que la expresión menciona la columna de Tenant y
/// <c>app_ctx_tenant_id()</c>, y eso lo conserva también una expresión relajada (auditoría RLS estática del
/// 2026-12-07): <c>"TenantId" IS NOT NULL AND app_ctx_tenant_id() IS NOT NULL</c>, o un
/// <c>COALESCE(app_ctx_tenant_id(), "TenantId")</c> que abra la tabla sin contexto. Aquí se comprueba lo que la
/// política hace, para una muestra de tablas de orígenes distintos:
/// <list type="bullet">
/// <item><c>MacrosRespuesta</c>: línea base compactada, entidad con <c>TenantId</c>;</item>
/// <item><c>FiltrosGuardados</c>: política añadida en octubre al añadir la columna;</item>
/// <item><c>OrdenesCajasFicha</c>: tabla nueva de octubre con su propia migración de RLS;</item>
/// <item><c>ReclamacionesBuzonIntegracion</c>: columna equivalente <c>TenantPropietarioId</c>, fuera de
/// <c>EntidadConTenant</c>.</item>
/// </list>
/// X e Y son dos Tenants propietarios. Para cada tabla: la fila propia se ve y se escribe; la ajena no se ve, no se
/// actualiza ni se borra; sin contexto, o con un contexto firmado sin Tenant, no se ve nada ni se inserta nada; y una
/// fila con el Tenant de otro no entra ni por INSERT ni por UPDATE. Ninguna de las cuatro tiene FK ni triggers que
/// intervengan, así que lo que se observa es solo la política.
///
/// Es una muestra, no el inventario: las demás tablas con <c>aislamiento_tenant</c> no se prueban aquí. Lo que las
/// cubre es que su política tiene la misma forma que la de estas cuatro, una vez quitado el nombre de la columna de
/// Tenant (<c>CoberturaRlsDelModeloTests.Toda_politica_aislamiento_tenant_tiene_la_forma_de_la_muestra_probada_bajo_runtime</c>).
/// </summary>
public class PoliticaAislamientoTenantBajoRuntimeTests : IAsyncLifetime
{
    private const string Runtime = "cae_app_runtime";

    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Guid _tenantX = Guid.NewGuid();
    private readonly Guid _tenantY = Guid.NewGuid();

    /// <summary>
    /// Por tabla: la columna que discrimina el Tenant y un INSERT con todas las columnas NOT NULL, con parámetros
    /// <c>@id</c> y <c>@tenant</c>. Los valores únicos salen de <c>@id</c> para no chocar entre filas. Interna porque
    /// <c>CoberturaRlsDelModeloTests</c> toma de estas tablas la forma canónica de la política y exige que todas las
    /// demás <c>aislamiento_tenant</c> del catálogo la tengan: lo que aquí se prueba sobre la muestra vale para las
    /// otras por equivalencia de forma.
    /// </summary>
    internal static readonly Dictionary<string, (string ColumnaTenant, string Insercion)> Muestra = new()
    {
        ["MacrosRespuesta"] = ("TenantId", """
            INSERT INTO public."MacrosRespuesta" ("Id", "Titulo", "CuerpoHtml", "TenantId", "Version", "CreadoEnUtc", "EstaEliminado")
            VALUES (@id, 'Macro', '<p>Macro</p>', @tenant, gen_random_uuid(), now(), false);
            """),
        ["FiltrosGuardados"] = ("TenantId", """
            INSERT INTO public."FiltrosGuardados" ("Id", "UsuarioId", "Pantalla", "Nombre", "ValoresJson", "CreadoEnUtc", "TenantId")
            VALUES (@id, gen_random_uuid(), 'Pantalla', @id::text, '{}', now(), @tenant);
            """),
        ["OrdenesCajasFicha"] = ("TenantId", """
            INSERT INTO public."OrdenesCajasFicha" ("Id", "UsuarioId", "TipoFicha", "Claves", "ActualizadoEnUtc", "TenantId")
            VALUES (@id, gen_random_uuid(), 'Ficha', ARRAY['caja'], now(), @tenant);
            """),
        ["ReclamacionesBuzonIntegracion"] = ("TenantPropietarioId", """
            INSERT INTO public."ReclamacionesBuzonIntegracion" ("Id", "BuzonEmail", "TenantPropietarioId", "ConexionIntegracionId", "ReclamadoEnUtc")
            VALUES (@id, @id::text || '@example.com', @tenant, gen_random_uuid(), now());
            """),
    };

    public async Task InitializeAsync()
    {
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadena, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .Options;
        await using var contexto = new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), new TenantActualAmbiental());
        await contexto.Database.MigrateAsync();
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    /// <summary>
    /// Control del instrumento: la tabla tiene RLS forzada con <c>aislamiento_tenant</c> y el runtime tiene los
    /// privilegios de tabla que usan los demás casos. Sin esto, un 42501 de abajo podría ser un permiso que falta y no
    /// la política, y un cero podría ser una tabla sin RLS que está vacía.
    /// </summary>
    [Theory]
    [InlineData("MacrosRespuesta")]
    [InlineData("FiltrosGuardados")]
    [InlineData("OrdenesCajasFicha")]
    [InlineData("ReclamacionesBuzonIntegracion")]
    public async Task La_tabla_de_la_muestra_tiene_RLS_forzada_y_el_runtime_la_lee_y_la_escribe(string tabla)
    {
        await using var propietario = await AbrirPropietarioAsync();
        await using var orden = new NpgsqlCommand(
            """
            SELECT c.relrowsecurity, c.relforcerowsecurity,
                   EXISTS (SELECT 1 FROM pg_policy p WHERE p.polrelid = c.oid AND p.polname = 'aislamiento_tenant'),
                   has_table_privilege(@rol, c.oid, 'SELECT'),
                   has_table_privilege(@rol, c.oid, 'INSERT'),
                   has_table_privilege(@rol, c.oid, 'UPDATE'),
                   has_table_privilege(@rol, c.oid, 'DELETE')
            FROM pg_class c
            JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = 'public' AND c.relname = @tabla;
            """, propietario);
        orden.Parameters.AddWithValue("rol", Runtime);
        orden.Parameters.AddWithValue("tabla", tabla);
        await using var lector = await orden.ExecuteReaderAsync();
        (await lector.ReadAsync()).Should().BeTrue($"{tabla} existe en la base migrada");

        lector.GetBoolean(0).Should().BeTrue($"{tabla} tiene RLS");
        lector.GetBoolean(1).Should().BeTrue($"{tabla} tiene FORCE");
        lector.GetBoolean(2).Should().BeTrue($"{tabla} tiene aislamiento_tenant");
        string[] privilegios = ["SELECT", "INSERT", "UPDATE", "DELETE"];
        for (var i = 0; i < privilegios.Length; i++)
            lector.GetBoolean(3 + i).Should().BeTrue($"el runtime necesita {privilegios[i]} en {tabla} para que los casos prueben la política");
    }

    [Theory]
    [InlineData("MacrosRespuesta")]
    [InlineData("FiltrosGuardados")]
    [InlineData("OrdenesCajasFicha")]
    [InlineData("ReclamacionesBuzonIntegracion")]
    public async Task La_fila_propia_se_ve_y_la_ajena_no(string tabla)
    {
        var deX = await InsertarComoRuntimeAsync(tabla, _tenantX);
        var deY = await InsertarComoRuntimeAsync(tabla, _tenantY);

        // Control: como propietario están las dos, así que lo que no se vea abajo lo oculta la política.
        (await IdsVisiblesAsync(await AbrirPropietarioAsync(), tabla, deX, deY)).Should().BeEquivalentTo([deX, deY]);

        (await IdsVisiblesAsync(await AbrirRuntimeAsync(_tenantX), tabla, deX, deY))
            .Should().Equal([deX], $"{tabla}: el Tenant X ve su fila y no la del Y");
        (await IdsVisiblesAsync(await AbrirRuntimeAsync(_tenantY), tabla, deX, deY))
            .Should().Equal([deY], $"{tabla}: el Tenant Y ve su fila y no la del X");
    }

    [Theory]
    [InlineData("MacrosRespuesta")]
    [InlineData("FiltrosGuardados")]
    [InlineData("OrdenesCajasFicha")]
    [InlineData("ReclamacionesBuzonIntegracion")]
    public async Task Sin_contexto_o_sin_Tenant_en_el_contexto_no_se_ve_ni_se_inserta_nada(string tabla)
    {
        var deX = await InsertarComoRuntimeAsync(tabla, _tenantX);
        var deY = await InsertarComoRuntimeAsync(tabla, _tenantY);

        // Sin ningún token en app.contexto, y con un contexto firmado válido pero sin Tenant: dos estados distintos, y
        // los dos tienen que fallar cerrados.
        foreach (var (caso, abrir) in new (string, Func<Task<NpgsqlConnection>>)[]
                 {
                     ("sin contexto", () => AbrirRuntimeAsync(null, firmar: false)),
                     ("contexto firmado sin Tenant", () => AbrirRuntimeAsync(null)),
                 })
        {
            (await IdsVisiblesAsync(await abrir(), tabla, deX, deY)).Should().BeEmpty($"{tabla}, {caso}: no se ve ninguna fila");

            await using (var conexion = await abrir())
            {
                var insertar = () => InsertarAsync(conexion, tabla, Guid.NewGuid(), _tenantX);
                (await insertar.Should().ThrowAsync<PostgresException>($"{tabla}, {caso}: el WITH CHECK no admite ninguna fila"))
                    .Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
            }
        }
    }

    [Theory]
    [InlineData("MacrosRespuesta")]
    [InlineData("FiltrosGuardados")]
    [InlineData("OrdenesCajasFicha")]
    [InlineData("ReclamacionesBuzonIntegracion")]
    public async Task La_escritura_cruzada_entre_Tenants_se_rechaza(string tabla)
    {
        var columna = Muestra[tabla].ColumnaTenant;
        var deX = await InsertarComoRuntimeAsync(tabla, _tenantX);
        var deY = await InsertarComoRuntimeAsync(tabla, _tenantY);

        await using (var conexion = await AbrirRuntimeAsync(_tenantX))
        {
            // INSERT con el Tenant del otro: lo para el WITH CHECK.
            var insertarAjena = () => InsertarAsync(conexion, tabla, Guid.NewGuid(), _tenantY);
            (await insertarAjena.Should().ThrowAsync<PostgresException>($"{tabla}: X no inserta filas del Tenant Y"))
                .Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
        }

        await using (var conexion = await AbrirRuntimeAsync(_tenantX))
        {
            // UPDATE y DELETE de la fila del otro: el USING no la deja alcanzar.
            (await EjecutarAsync(conexion, $"UPDATE public.\"{tabla}\" SET \"{columna}\" = \"{columna}\" WHERE \"Id\" = @id", deY))
                .Should().Be(0, $"{tabla}: X no actualiza la fila del Tenant Y");
            (await EjecutarAsync(conexion, $"DELETE FROM public.\"{tabla}\" WHERE \"Id\" = @id", deY))
                .Should().Be(0, $"{tabla}: X no borra la fila del Tenant Y");

            // UPDATE de la propia que la traslada al otro: lo para el WITH CHECK.
            var trasladar = () => EjecutarAsync(conexion, $"UPDATE public.\"{tabla}\" SET \"{columna}\" = @tenant WHERE \"Id\" = @id", deX, _tenantY);
            (await trasladar.Should().ThrowAsync<PostgresException>($"{tabla}: X no pasa su fila al Tenant Y"))
                .Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);

            // Control: la propia sí se actualiza, así que el cero de arriba no es falta de privilegio.
            (await EjecutarAsync(conexion, $"UPDATE public.\"{tabla}\" SET \"{columna}\" = \"{columna}\" WHERE \"Id\" = @id", deX))
                .Should().Be(1, $"{tabla}: X actualiza su fila");
        }

        // Como propietario: las dos filas siguen ahí y cada una en su Tenant.
        await using var propietario = await AbrirPropietarioAsync();
        await using var orden = new NpgsqlCommand(
            $"SELECT \"Id\", \"{columna}\" FROM public.\"{tabla}\" WHERE \"Id\" = ANY(@ids)", propietario);
        orden.Parameters.AddWithValue("ids", new[] { deX, deY });
        var tenantPorFila = new Dictionary<Guid, Guid>();
        await using (var lector = await orden.ExecuteReaderAsync())
            while (await lector.ReadAsync())
                tenantPorFila[lector.GetGuid(0)] = lector.GetGuid(1);

        tenantPorFila.Should().BeEquivalentTo(new Dictionary<Guid, Guid> { [deX] = _tenantX, [deY] = _tenantY },
            $"{tabla}: ninguna escritura cruzada ha movido, borrado ni creado filas");
    }

    private async Task<Guid> InsertarComoRuntimeAsync(string tabla, Guid tenant)
    {
        var id = Guid.NewGuid();
        await using var conexion = await AbrirRuntimeAsync(tenant);
        (await InsertarAsync(conexion, tabla, id, tenant)).Should().Be(1, $"{tabla}: el Tenant escribe su propia fila");
        return id;
    }

    private static async Task<int> InsertarAsync(NpgsqlConnection conexion, string tabla, Guid id, Guid tenant)
    {
        await using var orden = new NpgsqlCommand(Muestra[tabla].Insercion, conexion);
        orden.Parameters.AddWithValue("id", id);
        orden.Parameters.AddWithValue("tenant", tenant);
        return await orden.ExecuteNonQueryAsync();
    }

    private static async Task<int> EjecutarAsync(NpgsqlConnection conexion, string sql, Guid id, Guid? tenant = null)
    {
        await using var orden = new NpgsqlCommand(sql, conexion);
        orden.Parameters.AddWithValue("id", id);
        if (tenant is { } valor)
            orden.Parameters.AddWithValue("tenant", valor);
        return await orden.ExecuteNonQueryAsync();
    }

    private static async Task<List<Guid>> IdsVisiblesAsync(NpgsqlConnection conexion, string tabla, params Guid[] ids)
    {
        await using (conexion)
        {
            await using var orden = new NpgsqlCommand($"SELECT \"Id\" FROM public.\"{tabla}\" WHERE \"Id\" = ANY(@ids)", conexion);
            orden.Parameters.AddWithValue("ids", ids);
            var visibles = new List<Guid>();
            await using var lector = await orden.ExecuteReaderAsync();
            while (await lector.ReadAsync())
                visibles.Add(lector.GetGuid(0));
            return visibles;
        }
    }

    private async Task<NpgsqlConnection> AbrirPropietarioAsync()
    {
        var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        return conexion;
    }

    /// <summary>
    /// Conexión con <c>SET ROLE cae_app_runtime</c>. Con <paramref name="firmar"/>, el contexto firmado lleva
    /// <paramref name="tenant"/> (o ningún Tenant si es <c>null</c>); sin él, <c>app.contexto</c> queda vacío.
    /// </summary>
    private async Task<NpgsqlConnection> AbrirRuntimeAsync(Guid? tenant, bool firmar = true)
    {
        var conexion = await AbrirPropietarioAsync();
        if (firmar)
            await ContextoRlsDePruebas.FijarAsync(conexion, tenantId: tenant);
        await using var orden = conexion.CreateCommand();
        orden.CommandText = $"SET ROLE {Runtime};";
        await orden.ExecuteNonQueryAsync();
        return conexion;
    }
}
