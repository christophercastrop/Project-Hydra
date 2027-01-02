using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Migraciones;

public sealed partial class TurnosInboundTests
{
    [Fact]
    public async Task Cada_guarda_de_bajada_mantiene_bloqueadas_sus_tablas_hasta_terminar_la_transaccion()
    {
        await using var db = Contexto();
        await MigrarAsync(db, "AnadeToleranciaMensualDias");
        await ComprobarAsync(new AnadeToleranciaMensualDias().DownOperations.OfType<SqlOperation>().First(),
            "ParametrosSistema", "EstadosEntidad", "EstadosRequisito");
        await MigrarAsync(db, "EligeEmpresaYAdmiteEspecificosInbound");
        await ComprobarAsync(new EligeEmpresaYAdmiteEspecificosInbound().DownOperations.OfType<SqlOperation>().First(),
            "Documentos", "ConsentimientosLecturaDocumental");

        async Task ComprobarAsync(SqlOperation guarda, params string[] tablas)
        {
            // Solo la guarda. El propio ALTER TABLE posterior también tomaría bloqueos exclusivos.
            await using var transaccion = await db.Database.BeginTransactionAsync();
            await db.Database.ExecuteSqlRawAsync(guarda.Sql);
            var bloqueadas = await db.Database.SqlQuery<string>($"""
                SELECT c.relname::text AS "Value"
                  FROM pg_catalog.pg_locks l JOIN pg_catalog.pg_class c ON c.oid = l.relation
                 WHERE l.pid = pg_backend_pid() AND l.granted AND l.mode = 'AccessExclusiveLock'
                   AND c.relnamespace = 'public'::regnamespace AND c.relkind = 'r'
                """).ToListAsync();
            bloqueadas.Should().Contain(tablas);
            await transaccion.RollbackAsync();
        }
    }

    [Fact]
    public async Task El_rol_de_ejecucion_no_puede_validar_la_visibilidad_del_migrador()
    {
        await using var db = Contexto();
        await MigrarAsync(db, "AnadeToleranciaMensualDias");
        var eleccion = new EligeEmpresaYAdmiteEspecificosInbound();
        var mensual = new AnadeToleranciaMensualDias();
        const string propietario = "El migrador debe ser el propietario de las funciones Inbound y de ContratosAcceso con autoridad suficiente.";
        await using var conexion = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena));
        await conexion.OpenAsync();

        // Ejecutar el SQL del turno directamente evita que el acceso al historial de EF oculte el motivo.
        await RechazarAsync(eleccion.UpOperations.OfType<SqlOperation>().First(), propietario);
        await RechazarAsync(eleccion.DownOperations.OfType<SqlOperation>().First(), propietario);
        await RechazarAsync(mensual.DownOperations.OfType<SqlOperation>().First(),
            "La reversión requiere visibilidad de todos los parámetros y estados.");

        async Task RechazarAsync(SqlOperation operacion, string mensaje)
        {
            await using var comando = new NpgsqlCommand(operacion.Sql, conexion);
            var error = await FluentActions.Awaiting(() => comando.ExecuteNonQueryAsync())
                .Should().ThrowAsync<PostgresException>();
            error.Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
            error.Which.MessageText.Should().Be(mensaje);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task La_apertura_se_revierte_entera_si_el_ancla_falta_o_aparece_dos_veces(bool duplicada)
    {
        await using var db = Contexto();
        await MigrarAsync(db, "PreparaCertificadoPosteriorInbound");
        // Ambas variantes mantienen el comportamiento de la función anterior en esta base de prueba.
        const string ancla = "IF TG_OP = 'INSERT' THEN";
        var variante = duplicada ? $"{ancla} /* {ancla} */" : "IF  TG_OP = 'INSERT' THEN";
        var original = await db.Database.SqlQuery<string>($"""
            SELECT pg_get_functiondef('public.consentimiento_lectura_inmutable()'::regprocedure) AS "Value"
            """).SingleAsync();
        original.Should().Contain(ancla);
        var modificada = original.Replace(ancla, variante, StringComparison.Ordinal);
        await using (var comando = db.Database.GetDbConnection().CreateCommand())
        {
            await db.Database.OpenConnectionAsync();
            comando.CommandText = modificada;
            await comando.ExecuteNonQueryAsync();
            await db.Database.CloseConnectionAsync();
        }

        var catalogo = await CatalogoAsync(db);
        var historial = (await db.Database.GetAppliedMigrationsAsync()).ToArray();
        var error = await FluentActions.Awaiting(() => MigrarAsync(db, "EligeEmpresaYAdmiteEspecificosInbound"))
            .Should().ThrowAsync<PostgresException>();
        error.Which.SqlState.Should().Be(PostgresErrorCodes.RaiseException);
        error.Which.MessageText.Should().StartWith("No se reconoce la función ")
            .And.Contain("consentimiento_lectura_inmutable()");
        (await db.Database.GetAppliedMigrationsAsync()).Should().Equal(historial);
        (await CatalogoAsync(db)).Should().Be(catalogo);
    }
}
