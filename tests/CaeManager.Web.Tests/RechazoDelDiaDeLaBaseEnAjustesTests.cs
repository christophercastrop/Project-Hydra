using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// Qué rechazo de la base traduce <c>CaeManagerDbContext.SaveChangesAsync</c> a <c>AjusteRechazadoPorElDiaDeLaBaseException</c>:
/// solo el 23514 que lanza la función del disparador de «retirar con fecha» de los ajustes, reconocido por su contexto de
/// PL/pgSQL. Un 23514 de una restricción CHECK (sin ese contexto), el de otra función o cualquier otro código sigue siendo un
/// error. El rechazo con la base real lo prueba <c>RetirarConFechaEsquemaBajoRuntimeTests</c> en la suite de integración.
/// </summary>
public class RechazoDelDiaDeLaBaseEnAjustesTests
{
    private const string DelDisparador = "PL/pgSQL function ajuste_requisito_contrato_retirar_con_fecha() line 27 at RAISE";

    private static DbUpdateException Rechazo(string sqlState, string? donde, string? restriccion = null) =>
        new("Fallo al guardar", new PostgresException(
            "El ajuste ya ha empezado", "ERROR", "ERROR", sqlState, where: donde, constraintName: restriccion));

    [Fact]
    public void El_23514_del_disparador_de_retirar_con_fecha_es_el_rechazo_del_dia() =>
        CaeManagerDbContext.EsRechazoDelDiaDeLaBaseEnAjustes(Rechazo(PostgresErrorCodes.CheckViolation, DelDisparador))
            .Should().BeTrue();

    [Fact]
    public void Con_el_nombre_calificado_por_el_esquema_tambien_lo_es() =>
        CaeManagerDbContext.EsRechazoDelDiaDeLaBaseEnAjustes(Rechazo(PostgresErrorCodes.CheckViolation,
                "PL/pgSQL function public.ajuste_requisito_contrato_retirar_con_fecha() line 27 at RAISE"))
            .Should().BeTrue();

    [Theory]
    // Una restricción CHECK de la misma tabla: sin contexto de PL/pgSQL.
    [InlineData(PostgresErrorCodes.CheckViolation, null, "CK_AjustesRequisitoContrato_Vigencia")]
    // El disparador de las Actividades del contrato, otra función.
    [InlineData(PostgresErrorCodes.CheckViolation, "PL/pgSQL function actividad_contrato_cierre_inmutable() line 30 at RAISE", null)]
    // Mismo prefijo que la función, otra función.
    [InlineData(PostgresErrorCodes.CheckViolation, "PL/pgSQL function ajuste_requisito_contrato_retirar_con_fecha_otra() line 3 at RAISE", null)]
    // El nombre en un contexto que no es de PL/pgSQL.
    [InlineData(PostgresErrorCodes.CheckViolation, "SQL statement ajuste_requisito_contrato_retirar_con_fecha()", null)]
    // La misma función, otro código: no es el rechazo de una regla.
    [InlineData(PostgresErrorCodes.ExclusionViolation, DelDisparador, null)]
    [InlineData(PostgresErrorCodes.InsufficientPrivilege, DelDisparador, null)]
    public void Otro_rechazo_sigue_siendo_un_error(string sqlState, string? donde, string? restriccion) =>
        CaeManagerDbContext.EsRechazoDelDiaDeLaBaseEnAjustes(Rechazo(sqlState, donde, restriccion)).Should().BeFalse();

    [Fact]
    public void Un_fallo_que_no_viene_de_PostgreSQL_sigue_siendo_un_error() =>
        CaeManagerDbContext.EsRechazoDelDiaDeLaBaseEnAjustes(new DbUpdateException("Fallo al guardar", new TimeoutException()))
            .Should().BeFalse();
}
