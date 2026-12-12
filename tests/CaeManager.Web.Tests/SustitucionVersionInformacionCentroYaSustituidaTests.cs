using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// Qué rechazo de la base traduce <c>CaeManagerDbContext.SaveChangesAsync</c> al conflicto de concurrencia de la publicación
/// de una versión de la Información del Centro: solo el 23514 del disparador de sustitución irreversible, con su nombre como
/// restricción y su función en el contexto de PL/pgSQL. Cualquier otro 23514, el de otro disparador o cualquier otro código
/// sigue siendo un error. Con la base real, <c>InformacionCentroBajoRuntimeTests</c> (suite de integración) comprueba que el
/// rechazo cumple el predicado y que una publicación con el token ya obsoleto sale como conflicto de concurrencia.
/// </summary>
public class SustitucionVersionInformacionCentroYaSustituidaTests
{
    private const string Disparador = "TR_VersionesInformacionCentro_SustitucionIrreversible";
    private const string DelDisparador =
        "PL/pgSQL function version_informacion_centro_sustitucion_irreversible() line 3 at RAISE";

    private static DbUpdateException Rechazo(string sqlState, string? donde, string? restriccion) =>
        new("Fallo al guardar", new PostgresException(
            "La versión ya está sustituida", "ERROR", "ERROR", sqlState, where: donde, constraintName: restriccion));

    [Fact]
    public void El_23514_del_disparador_es_la_version_ya_sustituida() =>
        CaeManagerDbContext.EsSustitucionDeVersionYaSustituida(
                Rechazo(PostgresErrorCodes.CheckViolation, DelDisparador, Disparador))
            .Should().BeTrue();

    [Fact]
    public void Con_la_funcion_calificada_por_el_esquema_tambien_lo_es() =>
        CaeManagerDbContext.EsSustitucionDeVersionYaSustituida(Rechazo(PostgresErrorCodes.CheckViolation,
                "PL/pgSQL function public.version_informacion_centro_sustitucion_irreversible() line 3 at RAISE", Disparador))
            .Should().BeTrue();

    [Fact]
    public void Los_nombres_coinciden_con_los_de_la_migracion()
    {
        CaeManagerDbContext.DisparadorSustitucionIrreversibleInformacionCentro.Should().Be(Disparador);
        CaeManager.Migrations.PostgreSQL.Migrations.AnadeInformacionCentroConAcuse.SustitucionIrreversible
            .Should().Contain($"CONSTRAINT = '{CaeManagerDbContext.DisparadorSustitucionIrreversibleInformacionCentro}'")
            .And.Contain($"CREATE FUNCTION public.{CaeManagerDbContext.FuncionSustitucionIrreversibleInformacionCentro}()");
    }

    [Theory]
    // Una restricción CHECK de la tabla de versiones: sin contexto de PL/pgSQL.
    [InlineData(PostgresErrorCodes.CheckViolation, null, "CK_VersionesInformacionCentro_SustituidaSegunEstado")]
    // El contexto del disparador sin su nombre como restricción.
    [InlineData(PostgresErrorCodes.CheckViolation, DelDisparador, null)]
    [InlineData(PostgresErrorCodes.CheckViolation, DelDisparador, "CK_VersionesInformacionCentro_Estado")]
    // Otra restricción que empieza igual, o el nombre con otra caja: la comparación es exacta.
    [InlineData(PostgresErrorCodes.CheckViolation, DelDisparador, "TR_VersionesInformacionCentro_SustitucionIrreversible_Otra")]
    [InlineData(PostgresErrorCodes.CheckViolation, DelDisparador, "tr_versionesinformacioncentro_sustitucionirreversible")]
    // El nombre del disparador sin el contexto de su función.
    [InlineData(PostgresErrorCodes.CheckViolation, null, Disparador)]
    // Otra función con el mismo prefijo.
    [InlineData(PostgresErrorCodes.CheckViolation,
        "PL/pgSQL function version_informacion_centro_sustitucion_irreversible_otra() line 3 at RAISE", Disparador)]
    // El nombre de la función en un contexto que no es de PL/pgSQL.
    [InlineData(PostgresErrorCodes.CheckViolation, "SQL statement version_informacion_centro_sustitucion_irreversible()", Disparador)]
    // El disparador de otro rechazo de la base (retirar con fecha de los ajustes).
    [InlineData(PostgresErrorCodes.CheckViolation, "PL/pgSQL function ajuste_requisito_contrato_retirar_con_fecha() line 27 at RAISE", null)]
    // Mismo disparador, otro código.
    [InlineData(PostgresErrorCodes.UniqueViolation, DelDisparador, Disparador)]
    [InlineData(PostgresErrorCodes.InsufficientPrivilege, DelDisparador, Disparador)]
    // La segunda publicación con el mismo número choca en el índice único: no es este rechazo.
    [InlineData(PostgresErrorCodes.UniqueViolation, null, "IX_VersionesInformacionCentro_UnaPublicadaPorDocumento")]
    public void Otro_rechazo_sigue_siendo_un_error(string sqlState, string? donde, string? restriccion) =>
        CaeManagerDbContext.EsSustitucionDeVersionYaSustituida(Rechazo(sqlState, donde, restriccion)).Should().BeFalse();

    [Fact]
    public void Un_fallo_que_no_viene_de_PostgreSQL_sigue_siendo_un_error() =>
        CaeManagerDbContext.EsSustitucionDeVersionYaSustituida(new DbUpdateException("Fallo al guardar", new TimeoutException()))
            .Should().BeFalse();
}
