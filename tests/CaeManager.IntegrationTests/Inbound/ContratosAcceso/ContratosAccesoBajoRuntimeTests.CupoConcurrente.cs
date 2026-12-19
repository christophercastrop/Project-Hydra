using System.Diagnostics;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.ContratosAcceso;

/// <summary>
/// El cupo de Empresas subcontratadas con escrituras simultáneas sobre el mismo contrato de acceso (issue 734). El orden no
/// depende del azar: un disparador que solo existe en la base de la prueba detiene cada escritura después de la clave
/// ajena y antes de <c>app_guardar_cadena_participaciones</c>, y se sueltan cuando PostgreSQL da a las dos por paradas.
/// </summary>
public partial class ContratosAccesoBajoRuntimeTests
{
    private const long PausaAntesDelCupo = 734_001;

    [Fact]
    public async Task Dos_altas_que_ya_pasaron_la_clave_ajena_se_reparten_la_ultima_plaza_sin_interbloqueo()
    {
        await FijarCupoAsync(1);
        await using var uno = Contexto(_propietario.Id, _administrador);
        await using var dos = Contexto(_propietario.Id, _administrador);
        uno.Add(await SubcontratadaAsync(uno, _segundaContratista));
        dos.Add(await SubcontratadaAsync(dos, _otroCliente));

        var resultados = await SoltarALaVezAsync(uno, dos);

        resultados.Should().BeEquivalentTo("guardada", "CK_Participacion_Cadena");
        (await SubcontratadasYCupoAsync()).Should().Be((1, 1));
    }

    [Fact]
    public async Task Un_alta_y_una_reduccion_del_cupo_simultaneas_no_dejan_el_contrato_por_encima_del_cupo()
    {
        await FijarCupoAsync(1);
        await using var alta = Contexto(_propietario.Id, _administrador);
        await using var reduccion = Contexto(_propietario.Id, _administrador);
        alta.Add(await SubcontratadaAsync(alta, _segundaContratista));
        await CambiarContratoAsync(reduccion, "cupo");

        var resultados = await SoltarALaVezAsync(alta, reduccion);

        resultados.Should().BeEquivalentTo("guardada", "CK_Participacion_Cadena");
        var (subcontratadas, cupo) = await SubcontratadasYCupoAsync();
        subcontratadas.Should().Be(cupo, "entra la subcontratada con el cupo de uno, o el cupo baja a cero sin ella");
    }

    [Theory]
    [InlineData("cupo", true)]
    [InlineData("cupo", false)]
    [InlineData("cierre", true)]
    [InlineData("cierre", false)]
    [InlineData("baja", true)]
    [InlineData("baja", false)]
    public async Task El_alta_de_una_subcontratada_y_un_cambio_del_contrato_se_esperan_en_los_dos_sentidos(string cambio, bool altaPrimero)
    {
        await FijarCupoAsync(1);
        await using var alta = Contexto(_propietario.Id, _administrador);
        await using var contrato = Contexto(_propietario.Id, _administrador);
        alta.Add(await SubcontratadaAsync(alta, _segundaContratista));
        await CambiarContratoAsync(contrato, cambio);
        var (primero, segundo) = altaPrimero ? (alta, contrato) : (contrato, alta);

        await using var abierta = await primero.Database.BeginTransactionAsync();
        (await GuardarConResultadoAsync(primero)).Should().Be("guardada");
        await using var espera = await segundo.Database.BeginTransactionAsync();
        await segundo.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '300ms'");
        (await GuardarConResultadoAsync(segundo)).Should().Be(PostgresErrorCodes.LockNotAvailable,
            "el segundo espera a que termine la transacción del primero");
    }

    [Fact]
    public async Task El_Down_devuelve_el_bloqueo_anterior_y_el_Up_lo_vuelve_a_cambiar_sin_tocar_nada_mas()
    {
        var migracion = new CupoParticipacionesSinInterbloqueo();
        await using var propietaria = new NpgsqlConnection(_cadena);
        await propietaria.OpenAsync();
        var migrada = await FuncionDelCupoAsync(propietaria);
        migrada.Definicion.Should().Contain("= contrato FOR NO KEY UPDATE;").And.NotContain("FOR UPDATE;");

        var subir = migracion.UpOperations.OfType<SqlOperation>().Single().Sql;
        var bajar = migracion.DownOperations.OfType<SqlOperation>().Single().Sql;
        await FallaSinCambiarNadaAsync(subir, migrada);

        await EjecutarEnLaBaseAsync(propietaria, bajar);
        var revertida = await FuncionDelCupoAsync(propietaria);
        revertida.Should().Be(
            (migrada.Definicion.Replace("FOR NO KEY UPDATE;", "FOR UPDATE;"), migrada.Propietario, migrada.Permisos));
        await FallaSinCambiarNadaAsync(bajar, revertida);

        await EjecutarEnLaBaseAsync(propietaria, subir);
        (await FuncionDelCupoAsync(propietaria)).Should().Be(migrada);

        // Aplicada dos veces, no encuentra el texto que espera.
        async Task FallaSinCambiarNadaAsync(string sql, (string, string, string) antes)
        {
            var repetir = () => EjecutarEnLaBaseAsync(propietaria, sql);
            (await repetir.Should().ThrowAsync<PostgresException>()).Which.MessageText.Should()
                .Match("No se puede reescribir de forma inequívoca la función *app_guardar_cadena_participaciones()*una sola vez*");
            (await FuncionDelCupoAsync(propietaria)).Should().Be(antes);
        }
    }

    private static async Task<(string Definicion, string Propietario, string Permisos)> FuncionDelCupoAsync(NpgsqlConnection conexion)
    {
        await using var consulta = new NpgsqlCommand("""
            SELECT pg_get_functiondef(p.oid), p.proowner::regrole::text, coalesce(p.proacl::text, '')
              FROM pg_proc p WHERE p.oid = 'public.app_guardar_cadena_participaciones()'::regprocedure
            """, conexion);
        await using var lector = await consulta.ExecuteReaderAsync();
        (await lector.ReadAsync()).Should().BeTrue();
        return (lector.GetString(0), lector.GetString(1), lector.GetString(2));
    }

    private async Task FijarCupoAsync(int cupo)
    {
        await using var contexto = Contexto(_propietario.Id, _administrador);
        var contrato = await contexto.ContratosAcceso.Include(c => c.Participaciones).SingleAsync(c => c.Id == _contratoVigente);
        contrato.FijarCondiciones(new(null, null, null, null, cupo, "Cupo de la prueba"));
        await contexto.SaveChangesAsync();
    }

    /// <summary>La Participación sin el contrato seguido: el guardado no pasa por la Version, que ya serializaría las altas.</summary>
    private async Task<ParticipacionContratoAcceso> SubcontratadaAsync(CaeManagerDbContext contexto, Guid empresa)
    {
        var copia = await contexto.ContratosAcceso.AsNoTracking().Include(c => c.Participaciones).SingleAsync(c => c.Id == _contratoVigente);
        return copia.AnadirParticipacion(empresa, _diaDeSiembra, participacionPadreId: copia.Participaciones.Single().Id);
    }

    private async Task CambiarContratoAsync(CaeManagerDbContext contexto, string cambio)
    {
        // Sin las Participaciones cargadas: la regla la tiene que sostener la base.
        var contrato = await contexto.ContratosAcceso.SingleAsync(c => c.Id == _contratoVigente);
        switch (cambio)
        {
            case "cupo": contrato.FijarCondiciones(new(null, null, null, null, 0, "Cupo de la prueba")); break;
            case "cierre": contrato.Finalizar(_diaDeSiembra); break;
            case "baja": contrato.MarcarComoEliminado(_administrador); break;
            default: throw new ArgumentOutOfRangeException(nameof(cambio), cambio, null);
        }
    }

    private async Task<(int Subcontratadas, int? Cupo)> SubcontratadasYCupoAsync()
    {
        await using var contexto = Contexto(_propietario.Id, _administrador);
        var contrato = await contexto.ContratosAcceso.AsNoTracking().Include(c => c.Participaciones).SingleAsync(c => c.Id == _contratoVigente);
        return (contrato.Participaciones.Count(p => p.ParticipacionPadreId != null), contrato.CupoSubcontratas);
    }

    private async Task<string[]> SoltarALaVezAsync(CaeManagerDbContext uno, CaeManagerDbContext dos)
    {
        await using var propietaria = new NpgsqlConnection(_cadena);
        await propietaria.OpenAsync();
        // PostgreSQL ejecuta los disparadores AFTER ROW por orden de nombre: «RI_…» (clave ajena), «TR_0_…» y «TR_…_Cadena».
        await EjecutarEnLaBaseAsync(propietaria, $"""
            CREATE FUNCTION public.prueba_pausa_antes_del_cupo() RETURNS trigger LANGUAGE plpgsql
                SET search_path = pg_catalog, pg_temp AS $pausa$
            BEGIN
                PERFORM pg_advisory_xact_lock_shared({PausaAntesDelCupo});
                RETURN NULL;
            END
            $pausa$;
            CREATE TRIGGER "TR_0_PausaDePrueba" AFTER INSERT ON public."ParticipacionesContratoAcceso"
                FOR EACH ROW EXECUTE FUNCTION public.prueba_pausa_antes_del_cupo();
            CREATE TRIGGER "TR_0_PausaDePrueba" AFTER UPDATE ON public."ContratosAcceso"
                FOR EACH ROW EXECUTE FUNCTION public.prueba_pausa_antes_del_cupo();
            SELECT pg_advisory_lock({PausaAntesDelCupo});
            """);
        Task<string>[] escrituras = [];
        try
        {
            escrituras = [GuardarConResultadoAsync(uno), GuardarConResultadoAsync(dos)];
            await EsperarParadasAsync(propietaria, escrituras);
        }
        finally
        {
            await EjecutarEnLaBaseAsync(propietaria, $"SELECT pg_advisory_unlock({PausaAntesDelCupo});");
        }
        return await Task.WhenAll(escrituras);
    }

    private static async Task EsperarParadasAsync(NpgsqlConnection propietaria, Task<string>[] escrituras)
    {
        var reloj = Stopwatch.StartNew();
        while (true)
        {
            await using var consulta = new NpgsqlCommand("""
                SELECT count(*) FROM pg_locks
                 WHERE locktype = 'advisory' AND NOT granted
                   AND database = (SELECT oid FROM pg_database WHERE datname = current_database())
                """, propietaria);
            if ((long)(await consulta.ExecuteScalarAsync())! == escrituras.Length)
                return;
            if (escrituras.FirstOrDefault(e => e.IsCompleted) is { } terminada)
                throw new InvalidOperationException($"Una escritura terminó sin pasar por la pausa: {await terminada}");
            if (reloj.Elapsed > TimeSpan.FromSeconds(30))
                throw new TimeoutException("Las dos escrituras no llegaron a la pausa.");
            await Task.Delay(25);
        }
    }

    private static async Task EjecutarEnLaBaseAsync(NpgsqlConnection conexion, string sql)
    {
        await using var orden = new NpgsqlCommand(sql, conexion);
        await orden.ExecuteNonQueryAsync();
    }

    /// <summary>«guardada», o la restricción incumplida, o el código de PostgreSQL si no hay restricción (40P01, 55P03).</summary>
    private static async Task<string> GuardarConResultadoAsync(CaeManagerDbContext contexto)
    {
        try
        {
            await contexto.SaveChangesAsync();
            return "guardada";
        }
        catch (Exception excepcion)
        {
            for (var actual = excepcion; actual is not null; actual = actual.InnerException)
            {
                if (actual is PostgresException postgres)
                    return string.IsNullOrEmpty(postgres.ConstraintName) ? postgres.SqlState : postgres.ConstraintName;
            }
            throw;
        }
    }
}
