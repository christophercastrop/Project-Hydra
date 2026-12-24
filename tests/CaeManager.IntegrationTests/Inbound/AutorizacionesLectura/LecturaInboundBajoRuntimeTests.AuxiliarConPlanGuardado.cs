using CaeManager.Migrations.PostgreSQL;
using FluentAssertions;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

/// <summary>
/// La auxiliar <c>app_inbound_tenant_contratista_del_contrato</c> pasa de SQL a PL/pgSQL para guardar su plan durante la sesión.
/// Aquí se fija que solo cambia eso: mismos atributos, mismas respuestas, y ninguna llamada reutiliza lo que respondió o filtró
/// otra con distinto Tenant, Usuario o rol.
/// </summary>
public partial class LecturaInboundBajoRuntimeTests
{
    // PostgreSQL planifica con los valores concretos las cinco primeras llamadas; desde la sexta puede usar el plan genérico.
    private const int LlamadasHastaElPlanGenerico = 8;

    [Fact]
    public async Task La_auxiliar_en_plpgsql_conserva_firma_propietario_permisos_y_atributos_y_el_Down_la_deja_como_estaba()
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var transaccion = await conexion.BeginTransactionAsync();

        var migrada = await AtributosDeLaAuxiliarAsync(conexion, transaccion);
        await EjecutarAsync(conexion, transaccion, LecturasInboundPorLoteSql.AuxiliarAnterior);
        var anterior = await AtributosDeLaAuxiliarAsync(conexion, transaccion);
        var textoAnterior = await TenantContratistaDelContratoAsync(conexion, transaccion);
        await EjecutarAsync(conexion, transaccion, LecturasInboundPorLoteSql.AuxiliarConPlanGuardado);
        var nueva = await AtributosDeLaAuxiliarAsync(conexion, transaccion);
        await EjecutarAsync(conexion, transaccion, LecturasInboundPorLoteSql.AuxiliarAnterior);

        (migrada.Lenguaje, anterior.Lenguaje, nueva.Lenguaje).Should().Be(("plpgsql", "sql", "plpgsql"));
        nueva.Resto.Should().Be(anterior.Resto, "solo cambia el lenguaje");
        migrada.Resto.Should().Be(anterior.Resto, "la migración deja lo mismo que su texto");
        (await AtributosDeLaAuxiliarAsync(conexion, transaccion)).Should().Be(anterior);
        (await TenantContratistaDelContratoAsync(conexion, transaccion)).Should().Be(textoAnterior);
        await transaccion.RollbackAsync();
    }

    [Fact]
    public async Task La_auxiliar_en_plpgsql_responde_lo_mismo_que_en_SQL_para_cada_Tenant_contrato_y_dia()
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var transaccion = await conexion.BeginTransactionAsync();

        var nueva = await RespuestasDeLaAuxiliarAsync(conexion, transaccion);
        await EjecutarAsync(conexion, transaccion, LecturasInboundPorLoteSql.AuxiliarAnterior);
        var anterior = await RespuestasDeLaAuxiliarAsync(conexion, transaccion);

        nueva.Should().BeEquivalentTo(anterior);
        (Guid? Tenant, string? Lectura) De(Guid? lector, Guid? contrato, DateOnly? dia) => nueva[(lector, contrato, dia)];
        De(_lector.Id, _vigente.Id, _hoy).Tenant.Should().Be(_contratista.Id, "contrato propio y vigente");
        De(_lector.Id, _vigente.Id, _hoy).Lectura.Should().NotBeNull();
        De(_otroLector.Id, _vigente.Id, _hoy).Should().Be(((Guid?)null, (string?)null), "contrato de otro Tenant");
        De(_lector.Id, _inexistente, _hoy).Should().Be(((Guid?)null, (string?)null), "contrato inexistente");
        De(_lector.Id, null, _hoy).Should().Be(((Guid?)null, (string?)null), "contrato NULL");
        De(null, _vigente.Id, _hoy).Tenant.Should().BeNull("Tenant NULL");
        De(_lector.Id, _vigente.Id, null).Tenant.Should().BeNull("día NULL");
        De(_lector.Id, _vigente.Id, _hoy.AddDays(-400)).Tenant.Should().BeNull("contrato todavía no vigente ese día");
        De(_lector.Id, _cerrado.Id, _hoy).Tenant.Should().BeNull("contrato finalizado ayer");
        De(_otroLector.Id, _deOtroLector.Id, _hoy).Should().Be(((Guid?)_contratista.Id, (string?)null),
            "el contrato vale, pero el Tenant TEC no autorizó la lectura");
        await transaccion.RollbackAsync();
    }

    [Theory]
    [InlineData("auto")]
    [InlineData("force_generic_plan")]
    public async Task En_una_misma_conexion_cada_llamada_responde_por_su_Tenant_y_su_Usuario(string planes)
    {
        // Es lo que hace el pool: la misma sesión de PostgreSQL atiende seguido a Tenants y Usuarios distintos.
        await using var conexion = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena));
        await conexion.OpenAsync();
        await EjecutarSinTransaccionAsync(conexion, $"SET plan_cache_mode = {planes}");
        (Guid Tenant, Guid Usuario, bool Concedido)[] turnos =
        [
            (_lector.Id, _usuarioLector, true), (_otroLector.Id, _usuarioOtroLector, false),
            (_lector.Id, _usuarioOtroLector, true), (_contratista.Id, _usuarioContratista, false),
            (_lector.Id, _usuarioLector, true),
        ];
        var esperadas = new List<string>();

        foreach (var (tenant, usuario, concedido) in turnos)
        {
            await ContextoRlsDePruebas.FijarAsync(conexion, tenantId: tenant, tenantOrigenId: tenant, usuarioId: usuario);
            for (var i = 0; i < LlamadasHastaElPlanGenerico; i++)
            {
                await using var comando = new NpgsqlCommand(
                    """
                    SELECT count(*) FROM public.app_inbound_documentos_autorizados_lote(@ids);
                    """, conexion);
                comando.Parameters.AddWithValue("ids", new[] { _vigente.Id, _deOtroLector.Id, _inexistente });
                var filas = (long)(await comando.ExecuteScalarAsync())!;
                if (concedido)
                {
                    filas.Should().BePositive();
                    esperadas.Add($"{_vigente.Id}|{tenant}|{usuario}");
                }
                else
                    filas.Should().Be(0, "ni la autorización ni las filas del turno anterior se reutilizan");
            }
        }

        (await AccesosEnElTenantPropietarioAsync()).Select(a => $"{a.ContratoAccesoId}|{a.TenantLectorId}|{a.UsuarioId}")
            .Should().BeEquivalentTo(esperadas, "cada traza lleva el Tenant y el Usuario de su llamada");
    }

    [Theory]
    [InlineData("auto")]
    [InlineData("force_generic_plan")]
    public async Task El_plan_guardado_con_un_rol_no_quita_la_RLS_a_otro_rol_de_la_misma_conexion(string planes)
    {
        // El propietario evita la RLS y el runtime no. Ningún rol de aplicación puede ejecutar la auxiliar: el permiso se da
        // aquí, dentro de una transacción que se deshace, para llamarla de verdad con los dos roles.
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var transaccion = await conexion.BeginTransactionAsync();
        await EjecutarAsync(conexion, transaccion,
            "GRANT EXECUTE ON FUNCTION public.app_inbound_tenant_contratista_del_contrato(uuid, uuid, date) TO cae_app_runtime;"
            + $"SET LOCAL plan_cache_mode = {planes};");

        async Task<List<Guid?>> SecuenciaAsync()
        {
            var respuestas = new List<Guid?>();
            foreach (var (rol, tenant, usuario) in new (string?, Tenant, Guid)[]
                     {
                         (null, _otroLector, _usuarioOtroLector), ("cae_app_runtime", _otroLector, _usuarioOtroLector),
                         ("cae_app_runtime", _lector, _usuarioLector), (null, _otroLector, _usuarioOtroLector),
                         ("cae_app_runtime", _otroLector, _usuarioOtroLector),
                     })
            {
                await EjecutarAsync(conexion, transaccion, rol is null ? "RESET ROLE" : $"SET LOCAL ROLE {rol}");
                await ContextoRlsDePruebas.FijarAsync(conexion, tenantId: tenant.Id, tenantOrigenId: tenant.Id, usuarioId: usuario,
                    local: true, transaccion: transaccion);
                var delTurno = new List<Guid?>();
                for (var i = 0; i < LlamadasHastaElPlanGenerico; i++)
                    delTurno.Add(await EvaluarTenantContratistaAsync(conexion, transaccion));
                respuestas.Add(delTurno.Distinct().Should().ContainSingle("todas las llamadas del turno responden igual").Which);
            }

            await EjecutarAsync(conexion, transaccion, "RESET ROLE");
            return respuestas;
        }

        var nueva = await SecuenciaAsync();
        await EjecutarAsync(conexion, transaccion, LecturasInboundPorLoteSql.AuxiliarAnterior);
        var anterior = await SecuenciaAsync();

        nueva.Should().Equal(anterior);
        nueva.Should().Equal([_contratista.Id, null, _contratista.Id, _contratista.Id, null],
            "el propietario ve el contrato; el runtime, solo desde el Tenant TCE que lo tiene");
        await transaccion.RollbackAsync();
    }

    private readonly Guid _inexistente = Guid.NewGuid();

    private sealed record AtributosAuxiliar(string Lenguaje, string Resto);

    private static async Task<AtributosAuxiliar> AtributosDeLaAuxiliarAsync(NpgsqlConnection conexion, NpgsqlTransaction transaccion)
    {
        await using var comando = new NpgsqlCommand(
            """
            SELECT l.lanname::text,
                   concat_ws(' | ', p.oid, pg_get_function_arguments(p.oid), pg_get_function_result(p.oid), pg_get_userbyid(p.proowner),
                             COALESCE(p.proacl::text, 'sin ACL'), 'definer', p.prosecdef, p.proconfig, 'volatilidad', p.provolatile,
                             'strict', p.proisstrict, 'parallel', p.proparallel, 'cost', p.procost, 'rows', p.prorows,
                             'leakproof', p.proleakproof, 'support', p.prosupport)
              FROM pg_proc p JOIN pg_language l ON l.oid = p.prolang
             WHERE p.oid = 'public.app_inbound_tenant_contratista_del_contrato(uuid,uuid,date)'::regprocedure
            """, conexion, transaccion);
        await using var fila = await comando.ExecuteReaderAsync();
        (await fila.ReadAsync()).Should().BeTrue();
        return new AtributosAuxiliar(fila.GetString(0), fila.GetString(1));
    }

    private async Task<Dictionary<(Guid?, Guid?, DateOnly?), (Guid? Tenant, string? Lectura)>> RespuestasDeLaAuxiliarAsync(
        NpgsqlConnection conexion, NpgsqlTransaction transaccion)
    {
        await using var comando = new NpgsqlCommand(
            """
            SELECT l, c, h, public.app_inbound_tenant_contratista_del_contrato(l, c, h),
                   (SELECT jsonb_agg(to_jsonb(x))::text FROM public.app_inbound_lectura_del_contrato(l, c, h) x)
              FROM unnest(@lectores) l CROSS JOIN unnest(@contratos) c CROSS JOIN unnest(@dias) h
            """, conexion, transaccion);
        comando.Parameters.AddWithValue("lectores", new Guid?[] { null, _lector.Id, _otroLector.Id, _contratista.Id, Guid.Empty });
        comando.Parameters.AddWithValue("contratos", ContratosDelFixture().Select(c => (Guid?)c).Append(_inexistente).Append(null).ToArray());
        comando.Parameters.AddWithValue("dias", new[] { -400, -10, -1, 0, 1, 400 }.Select(d => (DateOnly?)_hoy.AddDays(d)).Append(null).ToArray());
        var respuestas = new Dictionary<(Guid?, Guid?, DateOnly?), (Guid?, string?)>();
        await using var fila = await comando.ExecuteReaderAsync();
        while (await fila.ReadAsync())
        {
            Guid? Id(int columna) => fila.IsDBNull(columna) ? null : fila.GetGuid(columna);
            respuestas.Add((Id(0), Id(1), fila.IsDBNull(2) ? null : fila.GetFieldValue<DateOnly>(2)),
                (Id(3), fila.IsDBNull(4) ? null : fila.GetString(4)));
        }

        return respuestas;
    }
}
