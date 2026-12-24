using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

/// <summary>
/// <c>app_inbound_documentos_autorizados_lote</c> hace por varios contratos lo que la <c>_v2</c> por uno: las mismas filas, la
/// misma autoridad contrato a contrato y una traza Listado por contrato concedido.
/// </summary>
public partial class LecturaInboundBajoRuntimeTests
{
    private const int MaximoDelLote = 4096;

    [Fact]
    public async Task El_lote_da_las_filas_y_las_trazas_de_la_v2_contrato_a_contrato()
    {
        var ids = ContratosDelFixture();
        await using var db = Contexto(_lector.Id, _usuarioLector);

        var individuales = await FilasAsync(db, """
            SELECT to_jsonb(d) || jsonb_build_object('ContratoAccesoId', c.id)
              FROM unnest(@ids) c(id) CROSS JOIN LATERAL public.app_inbound_documentos_autorizados_v2(c.id) d
            """, ids);
        var trazasIndividuales = await TrazasComparablesAsync();
        var lote = await FilasAsync(db, """
            SELECT to_jsonb(d) FROM public.app_inbound_documentos_autorizados_lote(@ids) d
            """, ids);

        individuales.Should().NotBeEmpty("control: hay contratos con lectura concedida");
        lote.Should().BeEquivalentTo(individuales);
        var todas = await TrazasComparablesAsync();
        todas.Should().BeEquivalentTo(trazasIndividuales.Concat(trazasIndividuales),
            "el lote deja las mismas trazas que las lecturas de una en una");
    }

    [Fact]
    public async Task Sin_permiso_inexistente_y_de_otro_Tenant_no_se_distinguen_solos_ni_mezclados_con_uno_concedido()
    {
        var avisos = new List<string>();
        await using var db = Contexto(_lector.Id, _usuarioLector);
        await db.Database.OpenConnectionAsync();
        ((NpgsqlConnection)db.Database.GetDbConnection()).Notice += (_, aviso) => avisos.Add(aviso.Notice.MessageText);
        const string sql = "SELECT to_jsonb(d) FROM public.app_inbound_documentos_autorizados_lote(@ids) d";
        var concedido = await FilasAsync(db, sql, [_vigente.Id]);
        concedido.Should().NotBeEmpty("control");

        foreach (var id in new[] { _sinVinculo.Id, Guid.NewGuid(), _deOtroLector.Id })
        {
            (await FilasAsync(db, sql, [id])).Should().BeEmpty();
            (await FilasAsync(db, sql, [id, _vigente.Id])).Should().Equal(concedido);
        }

        avisos.Should().BeEmpty();
        (await AccesosEnElTenantPropietarioAsync()).Select(a => a.ContratoAccesoId).Should().Equal(
            Enumerable.Repeat(_vigente.Id, 4), "solo dejan traza las lecturas del contrato concedido");
    }

    [Fact]
    public async Task Un_contrato_repetido_o_nulo_deja_una_sola_traza_y_una_matriz_vacia_ninguna()
    {
        await using var db = Contexto(_lector.Id, _usuarioLector);
        const string sql = "SELECT to_jsonb(d) FROM public.app_inbound_documentos_autorizados_lote(@ids) d";

        (await FilasAsync(db, sql, [])).Should().BeEmpty();
        (await FilasAsync(db, sql.Replace("@ids", "NULL"), [])).Should().BeEmpty();
        (await AccesosEnElTenantPropietarioAsync()).Should().BeEmpty();
        var repetido = await FilasAsync(db, sql.Replace("@ids", "@ids || NULL::uuid"), [_vigente.Id, _vigente.Id]);

        repetido.Should().NotBeEmpty().And.OnlyHaveUniqueItems();
        (await AccesosEnElTenantPropietarioAsync()).Should().ContainSingle().Which.ContratoAccesoId.Should().Be(_vigente.Id);
    }

    [Fact]
    public async Task El_maximo_del_lote_depende_solo_de_cuantos_contratos_se_piden()
    {
        await using var db = Contexto(_lector.Id, _usuarioLector);
        const string sql = "SELECT to_jsonb(d) FROM public.app_inbound_documentos_autorizados_lote(@ids) d";
        Guid[] Inventados(int cuantos) => Enumerable.Range(0, cuantos).Select(_ => Guid.NewGuid()).ToArray();

        (await FilasAsync(db, sql, Inventados(MaximoDelLote))).Should().BeEmpty();
        var mensajes = new List<string>();
        foreach (var ids in new[]
                 {
                     Inventados(MaximoDelLote + 1),
                     [.. Inventados(MaximoDelLote), _vigente.Id],
                     Enumerable.Repeat(_vigente.Id, MaximoDelLote + 1).ToArray(),
                 })
        {
            var error = (await FluentActions.Awaiting(() => FilasAsync(db, sql, ids)).Should().ThrowAsync<PostgresException>()).Which;
            error.SqlState.Should().Be(PostgresErrorCodes.InvalidParameterValue);
            mensajes.Add(error.MessageText);
        }

        mensajes.Distinct().Should().ContainSingle("el error no dice si los contratos existen");
        (await AccesosEnElTenantPropietarioAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task Sin_contexto_firmado_el_lote_lanza_42501()
    {
        await using var conexion = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena));
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand("SELECT * FROM public.app_inbound_documentos_autorizados_lote(@ids)", conexion);
        comando.Parameters.AddWithValue("ids", new[] { _vigente.Id });
        var error = (await FluentActions.Awaiting(() => comando.ExecuteNonQueryAsync()).Should().ThrowAsync<PostgresException>()).Which;
        error.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
        error.MessageText.Should().Contain("Sin contexto firmado");
    }

    private Guid[] ContratosDelFixture() =>
    [
        _vigente.Id, _sinVinculo.Id, _sinAutorizacion.Id, _revocada.Id, _caducada.Id, _otroDestinatario.Id, _cerrado.Id,
        _eliminado.Id, _sinEmpresa.Id, _autHastaHoy.Id, _autDesdeHoy.Id, _autDesdeManana.Id, _deOtroLector.Id,
    ];

    private async Task<List<string>> TrazasComparablesAsync() => (await AccesosEnElTenantPropietarioAsync())
        .Select(a => $"{a.Tipo}|{a.ContratoAccesoId}|{a.ConsentimientoId}|{a.AutorizacionId}|{a.TenantLectorId}|{a.TenantOrigenLectorId}|{a.UsuarioId}|{a.DocumentoId}")
        .ToList();

    private static async Task<List<string>> FilasAsync(CaeManagerDbContext db, string sql, Guid[] ids)
    {
        await db.Database.OpenConnectionAsync();
        try
        {
            await using var comando = new NpgsqlCommand(sql, (NpgsqlConnection)db.Database.GetDbConnection());
            if (sql.Contains("@ids", StringComparison.Ordinal))
                comando.Parameters.AddWithValue("ids", ids);
            var filas = new List<string>();
            await using var lector = await comando.ExecuteReaderAsync();
            while (await lector.ReadAsync())
                filas.Add(lector.GetString(0));
            return filas;
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }
}
