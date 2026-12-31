using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Migraciones;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Migraciones;

public sealed partial class TurnosInboundTests
{
    private const string AntesDeAbrir = "RetiraLecturasIniciales";
    private const string Apertura = "AbreEscrituraCertificadosInbound";
    // La función del cierre sigue presente y también cita el nombre del disparador.
    private const string DefinicionCierre = "CREATE TRIGGER \"TR_EvidenciasInbound_04\"";

    [Fact]
    public async Task Apertura04_la_preparacion_local_solo_acredita_la_conexion_que_crea_la_base()
    {
        var destino = new NpgsqlConnectionStringBuilder(_cadena);
        destino.Options = "-c statement_timeout=45s";
        await using var primera = new CaeManagerDbContext(ConexionMigracionesEf.CrearOpciones(destino.ConnectionString),
            BaseDatosPostgresDePruebas.ProteccionDePruebas, new TenantActualAmbiental());
        await ConexionMigracionesEf.PrepararBaseNuevaLocalAsync(primera);
        var preparada = new NpgsqlConnectionStringBuilder(primera.Database.GetDbConnection().ConnectionString);
        preparada.Database.Should().Be(destino.Database);
        preparada.Pooling.Should().BeFalse();
        const string previas = "-c statement_timeout=45s -c lock_timeout=2s";
        if (destino.Host is "localhost" or "127.0.0.1" or "::1")
        {
            preparada.Options.Should().Be($"{previas} -c talveg.inbound_04=sin_anteriores_al_corte_3:{destino.Database}");
            (await primera.Database.GetAppliedMigrationsAsync()).Should().BeEmpty();
        }
        else
        {
            preparada.Options.Should().Be(previas);
        }

        await MigrarAsync(primera, AntesDeAbrir);
        await using var segunda = ConDeclaracion(null);
        await ConexionMigracionesEf.PrepararBaseNuevaLocalAsync(segunda);
        await RechazaAperturaAsync(segunda, "P0402");
    }

    [Fact]
    public async Task Apertura04_exige_constancia_para_esta_base_y_el_Down_no_la_necesita()
    {
        await using var db = Contexto();
        await MigrarAsync(db, AntesDeAbrir);
        var cerrado = await CatalogoAsync(db);
        cerrado.Should().Contain(DefinicionCierre);

        // La sesión con la declaración válida se mantiene viva durante los intentos
        // desde otras sesiones. Ni siquiera en la misma base debe servirles.
        await db.Database.OpenConnectionAsync();
        foreach (var valor in new string?[] { null, "", "true", "sin_anteriores_al_corte_3:otra_base" })
        {
            await using var intento = ConDeclaracion(valor);
            await RechazaAperturaAsync(intento, "P0402");
            (await CatalogoAsync(db)).Should().Be(cerrado);
        }

        await MigrarAsync(db, Apertura);
        var abierto = await CatalogoAsync(db);
        abierto.Should().NotContain(DefinicionCierre)
            .And.Contain("TR_EvidenciasInbound_Correccion").And.Contain("TR_EvidenciasInbound_Corregida");
        await using var sinConstancia = ConDeclaracion(null);
        await MigrarAsync(sinConstancia, Apertura); // Ya aplicada.
        await MigrarAsync(sinConstancia, AntesDeAbrir);
        await MigrarAsync(sinConstancia, AntesDeAbrir); // Ya cerrada.
        (await CatalogoAsync(db)).Should().Be(cerrado);
        await RechazaAperturaAsync(sinConstancia, "P0402");
        await MigrarAsync(db, Apertura);
        (await CatalogoAsync(db)).Should().Be(abierto);
    }

    private CaeManagerDbContext ConDeclaracion(string? valor)
    {
        var conexion = new NpgsqlConnectionStringBuilder(_cadena) { Pooling = false };
        conexion.Remove("Options");
        if (valor is not null)
            conexion.Options = "-c talveg.inbound_04=" + valor;
        var db = Contexto();
        db.Database.SetConnectionString(conexion.ConnectionString);
        return db;
    }

    [Fact]
    public async Task Apertura04_no_modifica_el_historial_si_hay_un_lector_y_agota_el_tiempo_de_espera()
    {
        // Misma espera de cerrojo y misma estrategia sin reintentos que en el relevo.
        await using var db = new CaeManagerDbContext(ConexionMigracionesEf.CrearOpciones(_cadena),
            BaseDatosPostgresDePruebas.ProteccionDePruebas, new TenantActualAmbiental());
        await MigrarAsync(db, AntesDeAbrir);
        var cerrado = await CatalogoAsync(db);

        await using var lector = Contexto();
        await using var lectura = await lector.Database.BeginTransactionAsync();
        await lector.Database.ExecuteSqlAsync($"""LOCK TABLE public."EvidenciasInbound" IN ACCESS SHARE MODE""");
        await RechazaAperturaAsync(db, PostgresErrorCodes.LockNotAvailable);
        await lectura.RollbackAsync();
        (await CatalogoAsync(db)).Should().Be(cerrado);
        await MigrarAsync(db, Apertura);
        (await CatalogoAsync(db)).Should().NotContain(DefinicionCierre);
    }

    [Fact]
    public async Task Apertura04_si_falla_el_historial_se_conserva_el_cierre_y_se_puede_reintentar()
    {
        await using var db = Contexto();
        await MigrarAsync(db, AntesDeAbrir);
        var cerrado = await CatalogoAsync(db);
        await db.Database.ExecuteSqlAsync($"""
            ALTER TABLE public."__EFMigrationsHistory" ADD CONSTRAINT "CK_PruebaApertura"
                CHECK ("MigrationId" <> '20261229030000_AbreEscrituraCertificadosInbound')
            """);
        var error = await RechazaAperturaAsync(db, PostgresErrorCodes.CheckViolation);
        error.ConstraintName.Should().Be("CK_PruebaApertura");
        (await CatalogoAsync(db)).Should().Be(cerrado);
        await db.Database.ExecuteSqlAsync($"""
            ALTER TABLE public."__EFMigrationsHistory" DROP CONSTRAINT "CK_PruebaApertura"
            """);
        await MigrarAsync(db, Apertura);
        (await CatalogoAsync(db)).Should().NotContain(DefinicionCierre);
    }

    [Theory]
    [InlineData("""ALTER TABLE public."EvidenciasInbound" DISABLE TRIGGER "TR_EvidenciasInbound_Correccion";""")]
    [InlineData("""ALTER TABLE public."EvidenciasInbound" DISABLE TRIGGER "TR_EvidenciasInbound_Corregida";""")]
    [InlineData("""ALTER TABLE public."EvidenciasInbound" DISABLE TRIGGER "TR_EvidenciasInbound_04";""")]
    [InlineData("""DROP TRIGGER "TR_EvidenciasInbound_04" ON public."EvidenciasInbound";""")]
    [InlineData("""
        CREATE OR REPLACE TRIGGER "TR_EvidenciasInbound_04" BEFORE INSERT ON public."EvidenciasInbound"
        FOR EACH ROW EXECUTE FUNCTION public.evidencia_inbound_04_cerrada();
        """)]
    [InlineData("REVOKE EXECUTE ON FUNCTION public.app_inbound_tce_asignaciones_confirmadas_para_cupo(uuid,uuid,uuid) FROM cae_app_runtime;")]
    public async Task Apertura04_con_constancia_rechaza_un_esquema_incompleto(string cambio)
    {
        await using var db = Contexto();
        await MigrarAsync(db, AntesDeAbrir);
        await db.Database.ExecuteSqlRawAsync(cambio);
        var anterior = await CatalogoAsync(db);
        await RechazaAperturaAsync(db, "P0403");
        (await CatalogoAsync(db)).Should().Be(anterior);
    }

    private static async Task<PostgresException> RechazaAperturaAsync(CaeManagerDbContext db, string estado)
    {
        var historial = (await db.Database.GetAppliedMigrationsAsync()).ToArray();
        historial.Last().Should().EndWith("_" + AntesDeAbrir);
        var error = await FluentActions.Awaiting(() => MigrarAsync(db, Apertura)).Should().ThrowAsync<PostgresException>();
        error.Which.SqlState.Should().Be(estado);
        (await db.Database.GetAppliedMigrationsAsync()).Should().Equal(historial);
        return error.Which;
    }
}
