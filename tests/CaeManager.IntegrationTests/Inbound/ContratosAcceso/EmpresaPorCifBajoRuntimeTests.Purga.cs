using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.ContratosAcceso;

public partial class EmpresaPorCifBajoRuntimeTests
{
    [Fact]
    public async Task Antes_de_la_purga_los_cotejos_vencidos_no_agotan_el_limite_del_Usuario_ni_del_Tenant_TCE()
    {
        await SembrarCotejosAsync(_tce.Id, _gestora, AnadeCotejoCifInbound.LimiteCotejosPorTenantDia,
            "now() - interval '12 months 1 second'");

        (await CotejarComoRuntimeAsync(_tce.Id, _gestora, CifTec)).Filas.Should().ContainSingle();
    }

    [Fact]
    public async Task La_purga_resta_doce_meses_en_UTC_aunque_en_Madrid_ya_sea_marzo()
    {
        // En la base exclusiva de la prueba fijamos solo el reloj de la función instalada.
        // En Madrid ya es 1 de marzo. Restar allí doce meses daría el 29 de febrero en UTC.
        await EjecutarComoPropietarioAsync("""
            DO $prueba$
            BEGIN
                EXECUTE replace(
                    pg_get_functiondef('public.app_purgar_cotejos_cif_inbound()'::regprocedure),
                    'pg_catalog.now()', 'TIMESTAMPTZ ''2025-02-28 23:30:00+00''');
            END
            $prueba$;
            """);
        const string corteUtc = "TIMESTAMPTZ '2024-02-28 23:30:00+00'";
        await SembrarCotejosAsync(_tce.Id, _gestora, 1, $"{corteUtc} - interval '1 microsecond'");
        await SembrarCotejosAsync(_tce.Id, _gestora, 1, corteUtc);

        await using var runtime = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena));
        await runtime.OpenAsync();
        await using var purgar = new NpgsqlCommand("""
            SET TIME ZONE 'Europe/Madrid';
            SELECT public.app_purgar_cotejos_cif_inbound();
            """, runtime);
        ((int)(await purgar.ExecuteScalarAsync())!).Should().Be(1);
        (await ContarTrazaAsync($"\"OcurridoEnUtc\" = {corteUtc}")).Should().Be(1);
    }

    [Theory]
    [InlineData("public.app_purgar_cotejos_cif_inbound()", 4)]
    [InlineData("public.app_purgar_inicios_sesion()", 0)]
    public async Task La_purga_directa_y_la_diaria_borran_solo_lo_anterior_al_corte_y_dejan_una_traza(string funcion, int resultado)
    {
        await CotejarComoRuntimeAsync(_tce.Id, _gestora, CifTec);
        await CotejarComoRuntimeAsync(_tce.Id, _gestora, DniAutonomo);
        await CotejarComoRuntimeAsync(_tce.Id, _gestora, NieAutonomo);
        (await ContarTrazaAsync("true")).Should().Be(4, "un par con coincidencia y dos filas Consultante sin coincidencia");

        await using var runtime = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena));
        await runtime.OpenAsync();
        await using var transaccion = await runtime.BeginTransactionAsync();
        // now() es estable en la transacción que purga. El propietario solo prepara las fechas y comprueba el resultado.
        await using var reloj = new NpgsqlCommand("""
            SELECT ((now() AT TIME ZONE 'UTC') - interval '12 months') AT TIME ZONE 'UTC'
            WHERE current_user = 'cae_app_runtime' AND session_user = current_user;
            """, runtime, transaccion);
        var corte = (DateTime)(await reloj.ExecuteScalarAsync())!;
        await using var propietario = new NpgsqlConnection(_cadena);
        await propietario.OpenAsync();
        await using (var fechas = new NpgsqlCommand("""
            UPDATE public."ConsultasCifInbound" SET "OcurridoEnUtc" = @corte - interval '1 microsecond';
            INSERT INTO public."ConsultasCifInbound"
                ("Id", "TenantId", "TenantConsultanteId", "UsuarioConsultanteId", "Cif", "Papel", "Encontrado", "OcurridoEnUtc")
            SELECT gen_random_uuid(), "TenantId", "TenantConsultanteId", "UsuarioConsultanteId", "Cif", "Papel", true,
                   @corte + desfase
              FROM public."ConsultasCifInbound" CROSS JOIN (VALUES (interval '0'), (interval '1 microsecond')) AS d(desfase)
             WHERE "Encontrado";
            """, propietario))
        {
            fechas.Parameters.AddWithValue("corte", corte);
            (await fechas.ExecuteNonQueryAsync()).Should().Be(8);
        }

        await using var purgar = new NpgsqlCommand($"SELECT {funcion};", runtime, transaccion);
        ((int)(await purgar.ExecuteScalarAsync())!).Should().Be(resultado, "el servicio sigue contando solo inicios de sesión");
        ((int)(await purgar.ExecuteScalarAsync())!).Should().Be(0);
        await transaccion.CommitAsync();

        await using var comprobar = new NpgsqlCommand("""
            SELECT "TenantId", "Papel", "OcurridoEnUtc" FROM public."ConsultasCifInbound" ORDER BY "OcurridoEnUtc", "Papel";
            SELECT "Filas", "CorteUtc", "Rol" FROM public."TrazasPurga" WHERE "Purga" = 'CotejosCifInbound';
            """, propietario);
        await using var lector = await comprobar.ExecuteReaderAsync();
        foreach (var instante in new[] { corte, corte.AddTicks(10) })
        {
            (await lector.ReadAsync()).Should().BeTrue();
            lector.GetGuid(0).Should().Be(_tec.Id);
            lector.GetString(1).Should().Be("Consultado");
            lector.GetDateTime(2).Should().Be(instante);
            (await lector.ReadAsync()).Should().BeTrue();
            lector.GetGuid(0).Should().Be(_tce.Id);
            lector.GetString(1).Should().Be("Consultante");
            lector.GetDateTime(2).Should().Be(instante);
        }
        (await lector.ReadAsync()).Should().BeFalse();
        (await lector.NextResultAsync()).Should().BeTrue();
        (await lector.ReadAsync()).Should().BeTrue();
        lector.GetInt32(0).Should().Be(4);
        lector.GetDateTime(1).Should().Be(corte);
        lector.GetString(2).Should().Be("cae_app_runtime");
        (await lector.ReadAsync()).Should().BeFalse("sin borrado no se duplica la evidencia");
    }

    [Fact]
    public async Task El_runtime_puede_pedir_la_purga_pero_no_borrar_directamente_ni_siquiera_un_cotejo_vencido()
    {
        await SembrarCotejosAsync(_tce.Id, _gestora, 1, "now() - interval '13 months'");
        await using var runtime = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena));
        await runtime.OpenAsync();
        await using var permisos = new NpgsqlCommand("""
            SELECT current_user = 'cae_app_runtime' AND session_user = current_user
               AND has_table_privilege('public."ConsultasCifInbound"', 'SELECT')
               AND NOT has_table_privilege('public."ConsultasCifInbound"', 'INSERT,UPDATE,DELETE,TRUNCATE')
               AND NOT has_function_privilege('cae_app_soporte', 'public.app_purgar_cotejos_cif_inbound()', 'EXECUTE')
               AND NOT has_function_privilege('cae_app_aprovisionamiento', 'public.app_purgar_cotejos_cif_inbound()', 'EXECUTE');
            """, runtime);
        ((bool)(await permisos.ExecuteScalarAsync())!).Should().BeTrue();
        await using var borrar = new NpgsqlCommand("""DELETE FROM public."ConsultasCifInbound";""", runtime);
        var intento = () => borrar.ExecuteNonQueryAsync();
        (await intento.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
        await using var purgar = new NpgsqlCommand("SELECT public.app_purgar_cotejos_cif_inbound();", runtime);
        ((int)(await purgar.ExecuteScalarAsync())!).Should().Be(1);

        var revertir = () => RevertirPurgaAsync();
        (await revertir.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.CheckViolation,
            "el Down no puede descartar una traza ya escrita");
        ((int)(await purgar.ExecuteScalarAsync())!).Should().Be(0, "la purga sigue instalada tras el Down rechazado");
    }

    [Fact]
    public async Task Sin_evidencia_el_Down_retira_la_purga_y_conserva_los_cotejos_y_la_funcion_diaria()
    {
        await SembrarCotejosAsync(_tce.Id, _gestora, 1, "now() - interval '13 months'");
        await RevertirPurgaAsync();
        await using var runtime = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena));
        await runtime.OpenAsync();
        await using var comprobar = new NpgsqlCommand("""
            SELECT public.app_purgar_inicios_sesion() = 0
               AND to_regprocedure('public.app_purgar_cotejos_cif_inbound()') IS NULL;
            """, runtime);
        ((bool)(await comprobar.ExecuteScalarAsync())!).Should().BeTrue();
        (await ContarTrazaAsync("true")).Should().Be(1);
        (await CotejarComoRuntimeAsync(_tce.Id, _gestora, CifTec)).Filas.Should().ContainSingle();
    }

    private async Task RevertirPurgaAsync()
    {
        await using var propietario = new NpgsqlConnection(_cadena);
        await propietario.OpenAsync();
        await using var transaccion = await propietario.BeginTransactionAsync();
        foreach (var operacion in new PurgaCotejosCifInbound().DownOperations.Cast<SqlOperation>())
        {
            await using var comando = new NpgsqlCommand(operacion.Sql, propietario, transaccion);
            await comando.ExecuteNonQueryAsync();
        }
        await transaccion.CommitAsync();
    }
}
