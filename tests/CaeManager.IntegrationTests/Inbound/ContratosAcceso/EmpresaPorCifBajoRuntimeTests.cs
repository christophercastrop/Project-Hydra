using CaeManager.Domain.AltaAutonoma;
using CaeManager.Domain.Comercial;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.ContratosAcceso;

/// <summary>
/// Cotejo de CIF del alta de una Empresa contratista (B-07, Q-2, cruce X-5): <c>app_inbound_empresa_por_cif(p_cif)</c> bajo
/// <c>cae_app_runtime</c> con el contexto firmado. Un Tenant TCE con la línea Inbound vigente recibe solo razón social, CIF y
/// domicilio fiscal de la Empresa propia única de un Tenant TEC activo, o nada; cada cotejo deja traza en su Tenant y, si hay
/// coincidencia, también en el Tenant TEC, que solo ve la suya; y pasado el límite de frecuencia el cotejo se rechaza.
/// </summary>
public class EmpresaPorCifBajoRuntimeTests : IAsyncLifetime
{
    private const string Funcion = "public.app_inbound_empresa_por_cif(text)";
    private const string CifTec = "B10380194";
    private const string CifSuspendido = "B10380210";
    private const string CifNoParticipante = "B10380228";
    private const string CifDosPropias = "B10380236";
    private const string CifOtroTec = "B10380244";
    private const string CifSinTenant = "B10380251";
    private const string CifSoloDelTce = "B10380277";
    private const string CifEliminada = "B10380285";
    private const string DniAutonomo = "12345678Z";

    // Contactos de la Empresa propia del Tenant TEC: ninguno puede salir del cotejo.
    private static readonly string[] Contactos =
        ["prevencion@moncayo.test", "600111222", "Spa Prevención Moncayo", "Lucía Técnica Prl", "lucia.prl@moncayo.test", "Mutua de prueba"];

    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Tenant _tce = new("Logística Delta Sur S.A.");
    private readonly Tenant _tceSinLinea = new("Tenant TCE sin línea Inbound");
    private readonly Tenant _tceLineaFutura = new("Tenant TCE con la línea Inbound aún sin empezar");
    private readonly Tenant _tec = new("Montajes Moncayo S.L.");
    private readonly Tenant _otroTec = new("Otro Tenant TEC de prueba");
    private readonly Tenant _tecSuspendido = new("Tenant TEC suspendido");
    private readonly Tenant _noParticipante = new("Tenant sin marca de participante TEC");
    private readonly Tenant _tecDosPropias = new("Tenant TEC con dos Empresas propias");
    private readonly Tenant _tecAutonomo = new("Tenant TEC de un autónomo");
    private readonly Tenant _tecGemelo = new("Tenant TEC con el mismo CIF que otro");
    private readonly Tenant _tecEliminada = new("Tenant TEC con su Empresa propia eliminada");
    private readonly Guid _gestora = Guid.NewGuid();

    public async Task InitializeAsync()
    {
        await using (var contexto = Contexto(_tce.Id))
        {
            await contexto.Database.MigrateAsync();
            contexto.Tenants.AddRange(_tce, _tceSinLinea, _tceLineaFutura, _tec, _otroTec, _tecSuspendido, _noParticipante, _tecDosPropias, _tecAutonomo,
                _tecGemelo, _tecEliminada);
            // El Tenant TCE también está marcado como participante TEC (abajo) y tiene una sola Empresa propia, con un CIF que
            // solo tiene él: sin el predicado que excluye al Tenant que pregunta, se revelaría a sí mismo.
            contexto.Empresas.Add(new Empresa("Logística Delta Sur S.A.", CifSoloDelTce));
            contexto.ProductosContratados.Add(LineaInbound());
            await contexto.SaveChangesAsync();
        }

        // Línea Inbound contratada que se pasa abajo a una vigencia aún sin empezar: todavía no coteja.
        await using (var contexto = Contexto(_tceLineaFutura.Id))
        {
            contexto.ProductosContratados.Add(LineaInbound());
            await contexto.SaveChangesAsync();
        }

        await EmpresaPropiaAsync(_tec.Id, "Montajes Moncayo S.L.", CifTec);
        await EmpresaPropiaAsync(_otroTec.Id, "Otro contratista S.L.", CifOtroTec);
        // Una ficha contraparte (no propia) de un Tenant TEC activo con una sola Empresa propia: sin el predicado EsPropia,
        // cotejar CifSinTenant la revelaría.
        await using (var contexto = Contexto(_otroTec.Id))
        {
            contexto.Empresas.Add(Empresa.CrearComoContraparte("Contraparte del otro Tenant TEC", CifSinTenant));
            await contexto.SaveChangesAsync();
        }
        // Dos Tenants TEC con el mismo CIF: ambiguo, falla cerrado.
        await EmpresaPropiaAsync(_tecGemelo.Id, "Gemelo contratista S.L.", CifOtroTec);
        // Una Empresa propia eliminada (CifEliminada) y otra activa: sin el predicado EstaEliminado, cotejar CifEliminada
        // revelaría la razón social de la eliminada.
        await EmpresaPropiaAsync(_tecEliminada.Id, "Eliminada S.L.", CifEliminada);
        await EmpresaPropiaAsync(_tecEliminada.Id, "Activa tras la baja S.L.", "B10380293");
        await EmpresaPropiaAsync(_tecSuspendido.Id, "Suspendida S.L.", CifSuspendido);
        await EmpresaPropiaAsync(_noParticipante.Id, "Sin marca S.L.", CifNoParticipante);
        await EmpresaPropiaAsync(_tecDosPropias.Id, "Primera del grupo S.L.", CifDosPropias);
        await EmpresaPropiaAsync(_tecDosPropias.Id, "Hermana del grupo S.L.", "B10380269");
        await EmpresaPropiaAsync(_tecAutonomo.Id, "Juan Autónomo Pérez", DniAutonomo);

        await EjecutarComoPropietarioAsync($"""
            UPDATE "Tenants" SET "EsParticipanteTec" = true
             WHERE "Id" IN ('{_tce.Id}', '{_tec.Id}', '{_otroTec.Id}', '{_tecSuspendido.Id}', '{_tecDosPropias.Id}',
                            '{_tecAutonomo.Id}', '{_tecGemelo.Id}', '{_tecEliminada.Id}');
            UPDATE "Tenants" SET "Estado" = 'Suspendido' WHERE "Id" = '{_tecSuspendido.Id}';
            UPDATE "Empresas" SET "EstaEliminado" = true WHERE "TenantId" = '{_tecEliminada.Id}' AND "Cif" = '{CifEliminada}';
            UPDATE "ProductosContratados" SET "VigenteDesdeUtc" = now() + interval '2 days' WHERE "TenantId" = '{_tceLineaFutura.Id}';
            UPDATE "Empresas" SET "ContactoSpaCorreo" = '{Contactos[0]}', "ContactoSpaTelefono" = '{Contactos[1]}',
                   "OrganizacionSpa" = '{Contactos[2]}', "TecnicoPrlNombre" = '{Contactos[3]}', "TecnicoPrlCorreo" = '{Contactos[4]}',
                   "Mutua" = '{Contactos[5]}'
             WHERE "TenantId" = '{_tec.Id}';
            """);
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    [Fact]
    public async Task Con_coincidencia_devuelve_solo_razon_social_CIF_y_domicilio_fiscal_y_ningun_contacto()
    {
        var (columnas, filas) = await CotejarComoRuntimeAsync(_tce.Id, _gestora, CifTec);

        columnas.Should().Equal("RazonSocial", "Cif", "DomicilioFiscal");
        filas.Should().ContainSingle().Which.Should().Equal("Montajes Moncayo S.L.", CifTec, null);
        // Mutación anotada: si la función devolviera un contacto (en lugar de una de las tres columnas o como cuarta), este
        // test se pone en rojo. Los contactos de la Empresa propia del Tenant TEC están sembrados con valores únicos.
        filas.SelectMany(f => f).Should().NotContain(v => v != null && Contactos.Contains(v),
            "Q-2: nunca contactos, Trabajadores ni documentos antes de que exista consentimiento del Tenant TEC");
    }

    [Theory]
    [InlineData(CifSinTenant)]
    [InlineData(CifSuspendido)]
    [InlineData(CifNoParticipante)]
    [InlineData(CifDosPropias)]
    [InlineData(CifOtroTec)]
    [InlineData(CifSoloDelTce)]
    [InlineData(CifEliminada)]
    [InlineData(DniAutonomo)]
    public async Task Sin_Tenant_TEC_activo_con_una_sola_Empresa_propia_de_ese_CIF_no_devuelve_nada_y_lo_traza_como_no_encontrado(string cif)
    {
        var (_, filas) = await CotejarComoRuntimeAsync(_tce.Id, _gestora, cif);

        filas.Should().BeEmpty("fallo cerrado: un Tenant TEC suspendido, sin marca, con dos Empresas propias, con el CIF compartido " +
            "con otro Tenant TEC, con su Empresa propia eliminada, de persona física o el propio Tenant que pregunta no se revela");
        (await ContarTrazaAsync($"""
            "TenantId" = '{_tce.Id}' AND "Papel" = 'Consultante' AND "UsuarioConsultanteId" = '{_gestora}'
            AND "Cif" = '{cif}' AND NOT "Encontrado"
            """)).Should().Be(1, "también el cotejo sin coincidencia cuenta para el límite");
        (await ContarTrazaAsync("\"Papel\" = 'Consultado'")).Should().Be(0);
    }

    [Fact]
    public async Task La_traza_queda_en_el_Tenant_TCE_con_su_Usuario_y_en_el_Tenant_TEC_sin_Usuario_y_cada_uno_ve_solo_la_suya()
    {
        await CotejarComoRuntimeAsync(_tce.Id, _gestora, CifTec);

        (await ContarTrazaAsync($"""
            "TenantId" = '{_tce.Id}' AND "Papel" = 'Consultante' AND "TenantConsultanteId" = '{_tce.Id}'
            AND "UsuarioConsultanteId" = '{_gestora}' AND "Cif" = '{CifTec}' AND "Encontrado"
            """)).Should().Be(1);
        (await ContarTrazaAsync($"""
            "TenantId" = '{_tec.Id}' AND "Papel" = 'Consultado' AND "TenantConsultanteId" = '{_tce.Id}'
            AND "UsuarioConsultanteId" IS NULL AND "Cif" = '{CifTec}' AND "Encontrado"
            """)).Should().Be(1);

        (await TrazaVisibleComoRuntimeAsync(_tec.Id)).Should().Equal([(_tec.Id, "Consultado", _tce.Id)],
            "el Tenant TEC ve qué Tenant TCE cotejó su CIF, y nada más");
        (await TrazaVisibleComoRuntimeAsync(_otroTec.Id)).Should().BeEmpty("otro Tenant TEC nunca ve la traza de otro");
        (await TrazaVisibleComoRuntimeAsync(_tce.Id)).Should().Equal([(_tce.Id, "Consultante", _tce.Id)]);
    }

    [Fact]
    public async Task El_runtime_solo_lee_la_traza_y_no_puede_escribirla_ni_borrarla()
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand("""
            SELECT has_table_privilege('cae_app_runtime', 'public."ConsultasCifInbound"', 'SELECT'),
                   has_table_privilege('cae_app_runtime', 'public."ConsultasCifInbound"', 'INSERT'),
                   has_table_privilege('cae_app_runtime', 'public."ConsultasCifInbound"', 'UPDATE'),
                   has_table_privilege('cae_app_runtime', 'public."ConsultasCifInbound"', 'DELETE'),
                   has_table_privilege('cae_app_soporte', 'public."ConsultasCifInbound"', 'SELECT'),
                   has_table_privilege('cae_app_aprovisionamiento', 'public."ConsultasCifInbound"', 'SELECT'),
                   c.relrowsecurity, c.relforcerowsecurity,
                   EXISTS (SELECT 1 FROM pg_policies p WHERE p.schemaname = 'public' AND p.tablename = 'ConsultasCifInbound'
                                                        AND p.policyname = 'aislamiento_tenant')
              FROM pg_class c WHERE c.oid = 'public."ConsultasCifInbound"'::regclass;
            """, conexion);
        await using var lector = await comando.ExecuteReaderAsync();
        (await lector.ReadAsync()).Should().BeTrue();
        lector.GetBoolean(0).Should().BeTrue();
        lector.GetBoolean(1).Should().BeFalse("solo la función escribe la traza: el runtime no puede inventarla");
        lector.GetBoolean(2).Should().BeFalse();
        lector.GetBoolean(3).Should().BeFalse("el runtime no puede borrar cotejos para esquivar el límite");
        lector.GetBoolean(4).Should().BeFalse();
        lector.GetBoolean(5).Should().BeFalse();
        lector.GetBoolean(6).Should().BeTrue();
        lector.GetBoolean(7).Should().BeTrue();
        lector.GetBoolean(8).Should().BeTrue();
    }

    [Fact]
    public async Task Superado_el_limite_por_Usuario_en_la_hora_rechaza_con_54000_y_otro_Usuario_del_mismo_Tenant_sigue()
    {
        await SembrarCotejosAsync(_tce.Id, _gestora, AnadeCotejoCifInbound.LimiteCotejosPorUsuarioHora, "now() - interval '50 minutes'");

        var rechazo = async () => await CotejarComoRuntimeAsync(_tce.Id, _gestora, CifTec);

        (await rechazo.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("54000");
        (await ContarTrazaAsync("\"Papel\" = 'Consultado'")).Should().Be(0, "un cotejo rechazado no llega a buscar el CIF");
        var (_, filas) = await CotejarComoRuntimeAsync(_tce.Id, Guid.NewGuid(), CifTec);
        filas.Should().ContainSingle();
    }

    [Fact]
    public async Task Los_cotejos_fuera_de_la_ventana_no_cuentan()
    {
        await SembrarCotejosAsync(_tce.Id, _gestora, AnadeCotejoCifInbound.LimiteCotejosPorUsuarioHora, "now() - interval '61 minutes'");

        var (_, filas) = await CotejarComoRuntimeAsync(_tce.Id, _gestora, CifTec);

        filas.Should().ContainSingle();
    }

    [Fact]
    public async Task Superado_el_limite_del_Tenant_TCE_en_el_dia_rechaza_con_54000_a_cualquier_Usuario()
    {
        await SembrarCotejosAsync(_tce.Id, null, AnadeCotejoCifInbound.LimiteCotejosPorTenantDia, "now() - interval '23 hours'");

        var rechazo = async () => await CotejarComoRuntimeAsync(_tce.Id, Guid.NewGuid(), CifTec);

        (await rechazo.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("54000");
    }

    [Fact]
    public async Task Los_cotejos_del_Tenant_TCE_de_hace_mas_de_24_horas_no_cuentan()
    {
        await SembrarCotejosAsync(_tce.Id, null, AnadeCotejoCifInbound.LimiteCotejosPorTenantDia, "now() - interval '25 hours'");

        var (_, filas) = await CotejarComoRuntimeAsync(_tce.Id, Guid.NewGuid(), CifTec);

        filas.Should().ContainSingle();
    }

    [Fact]
    public async Task Un_Tenant_sin_linea_Inbound_vigente_recibe_42501_y_no_deja_traza()
    {
        // Sin ninguna línea Inbound, y con la línea contratada pero con la vigencia aún sin empezar.
        foreach (var tenant in new[] { _tceSinLinea.Id, _tceLineaFutura.Id })
        {
            var rechazo = async () => await CotejarComoRuntimeAsync(tenant, _gestora, CifTec);

            (await rechazo.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("42501");
        }
        (await ContarTrazaAsync("true")).Should().Be(0);
    }

    [Theory]
    [InlineData("b10380194")]
    [InlineData("B-10380194")]
    [InlineData("B1038019")]
    [InlineData("")]
    public async Task Un_CIF_sin_normalizar_o_sin_forma_de_identificacion_fiscal_recibe_22023(string cif)
    {
        var rechazo = async () => await CotejarComoRuntimeAsync(_tce.Id, _gestora, cif);

        (await rechazo.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("22023");
    }

    [Fact]
    public async Task Sin_contexto_firmado_recibe_42501()
    {
        await using var conexion = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena));
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand("SELECT * FROM public.app_inbound_empresa_por_cif(@cif);", conexion);
        comando.Parameters.AddWithValue("cif", CifTec);

        var rechazo = async () => await comando.ExecuteNonQueryAsync();

        (await rechazo.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("42501");
    }

    [Fact]
    public async Task Es_SECURITY_DEFINER_con_search_path_fijo_y_solo_la_ejecuta_el_runtime()
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand($"""
            SELECT p.prosecdef, p.proconfig, p.provolatile::text, pg_get_function_identity_arguments(p.oid),
                   p.proowner = (SELECT c.relowner FROM pg_class c WHERE c.oid = 'public."Empresas"'::regclass),
                   COALESCE((SELECT bool_or(a.grantee = 0) FROM aclexplode(p.proacl) a), true),
                   has_function_privilege('cae_app_runtime', p.oid, 'EXECUTE'),
                   has_function_privilege('cae_app_soporte', p.oid, 'EXECUTE'),
                   has_function_privilege('cae_app_aprovisionamiento', p.oid, 'EXECUTE')
            FROM pg_proc p WHERE p.oid = '{Funcion}'::regprocedure;
            """, conexion);

        await using var lector = await comando.ExecuteReaderAsync();
        (await lector.ReadAsync()).Should().BeTrue();
        lector.GetBoolean(0).Should().BeTrue("sin SECURITY DEFINER no vería las Empresas de otro Tenant");
        lector.GetFieldValue<string[]>(1).Should().Equal(["search_path=pg_catalog, pg_temp"]);
        lector.GetString(2).Should().Be("v", "escribe la traza");
        lector.GetString(3).Should().Be("p_cif text", "solo el CIF: ningún parámetro elige el Tenant que pregunta");
        lector.GetBoolean(4).Should().BeTrue();
        lector.GetBoolean(5).Should().BeFalse("PUBLIC no la ejecuta");
        lector.GetBoolean(6).Should().BeTrue();
        lector.GetBoolean(7).Should().BeFalse("Soporte TALVEG no coteja CIF");
        lector.GetBoolean(8).Should().BeFalse();
    }

    private async Task<(List<string> Columnas, List<string?[]> Filas)> CotejarComoRuntimeAsync(Guid tenant, Guid usuario, string cif)
    {
        await using var conexion = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena));
        await conexion.OpenAsync();
        await using var transaccion = await conexion.BeginTransactionAsync();
        await ContextoRlsDePruebas.FijarAsync(conexion, tenantId: tenant, tenantOrigenId: tenant, usuarioId: usuario,
            local: true, transaccion: transaccion);

        await using (var identidad = new NpgsqlCommand("SELECT session_user::text || '/' || current_user::text;", conexion, transaccion))
            ((string)(await identidad.ExecuteScalarAsync())!).Should().Be("cae_app_runtime/cae_app_runtime");

        var columnas = new List<string>();
        var filas = new List<string?[]>();
        await using (var comando = new NpgsqlCommand("SELECT * FROM public.app_inbound_empresa_por_cif(@cif);", conexion, transaccion))
        {
            comando.Parameters.AddWithValue("cif", cif);
            await using var lector = await comando.ExecuteReaderAsync();
            for (var i = 0; i < lector.FieldCount; i++)
                columnas.Add(lector.GetName(i));
            while (await lector.ReadAsync())
                filas.Add(Enumerable.Range(0, lector.FieldCount).Select(i => lector.IsDBNull(i) ? null : lector.GetString(i)).ToArray());
        }

        await transaccion.CommitAsync();
        return (columnas, filas);
    }

    private async Task<List<(Guid TenantId, string Papel, Guid TenantConsultanteId)>> TrazaVisibleComoRuntimeAsync(Guid tenant)
    {
        await using var conexion = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena));
        await conexion.OpenAsync();
        await using var transaccion = await conexion.BeginTransactionAsync();
        await ContextoRlsDePruebas.FijarAsync(conexion, tenantId: tenant, tenantOrigenId: tenant, usuarioId: Guid.NewGuid(),
            local: true, transaccion: transaccion);
        await using var comando = new NpgsqlCommand(
            """SELECT "TenantId", "Papel", "TenantConsultanteId" FROM public."ConsultasCifInbound" ORDER BY "Papel";""",
            conexion, transaccion);
        var filas = new List<(Guid, string, Guid)>();
        await using var lector = await comando.ExecuteReaderAsync();
        while (await lector.ReadAsync())
            filas.Add((lector.GetGuid(0), lector.GetString(1), lector.GetGuid(2)));
        return filas;
    }

    private async Task<long> ContarTrazaAsync(string condicion)
    {
        // Identidad propietaria: ve las filas de todos los Tenants sin la RLS.
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand($"""SELECT count(*) FROM public."ConsultasCifInbound" WHERE {condicion};""", conexion);
        return (long)(await comando.ExecuteScalarAsync())!;
    }

    private Task SembrarCotejosAsync(Guid tenant, Guid? usuario, int cuantos, string cuando) => EjecutarComoPropietarioAsync($"""
        INSERT INTO public."ConsultasCifInbound"
               ("Id", "TenantId", "TenantConsultanteId", "UsuarioConsultanteId", "Cif", "Papel", "Encontrado", "OcurridoEnUtc")
        SELECT gen_random_uuid(), '{tenant}', '{tenant}', {(usuario is null ? "gen_random_uuid()" : $"'{usuario}'")},
               '{CifSinTenant}', 'Consultante', false, {cuando}
          FROM generate_series(1, {cuantos});
        """);

    private async Task EmpresaPropiaAsync(Guid tenant, string razonSocial, string cif)
    {
        await using var contexto = Contexto(tenant);
        contexto.Empresas.Add(new Empresa(razonSocial, cif));
        await contexto.SaveChangesAsync();
    }

    private async Task EjecutarComoPropietarioAsync(string sql)
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand(sql, conexion);
        await comando.ExecuteNonQueryAsync();
    }

    private static ProductoContratado LineaInbound() => ProductoContratado.Contratar(LineaProductoContratado.Inbound,
        "cus_PagadorDeltaSur", TramoTrabajadoresActivos.De1A10, ModalidadSuscripcionAlta.Anual, DateTime.UtcNow.AddDays(-30), DateTime.UtcNow);

    private CaeManagerDbContext Contexto(Guid tenantId)
    {
        var tenant = new TenantActualAmbiental { TenantId = tenantId };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadena, n => n.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(tenant))
            .Options;
        return new(opciones, new EphemeralDataProtectionProvider(), tenant);
    }
}
