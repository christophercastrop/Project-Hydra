using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// SQL02 y SQL07: qué fallo de PostgreSQL reconoce <c>CaeManagerDbContext</c> como rechazo temporal del contrato de acceso.
/// Solo el 23514 con el texto propio del <c>RAISE</c> y un identificador; para las participaciones, además, con el nombre del
/// disparador como restricción. Cualquier otro 23514 sigue siendo un error. El rechazo con la base real lo prueban
/// <c>ParticipacionesContratoHandlersBajoRuntimeTests</c> y <c>RetirarConFechaEsquemaBajoRuntimeTests</c> en integración.
/// </summary>
public class RechazoTemporalDeContratoTests
{
    private static readonly Guid Fila = Guid.Parse("0b9a9c62-5d7e-4c1b-9f0e-3a2d1c4b5e6f");

    private static string Participacion(Guid id) =>
        $"{CaeManagerDbContext.PrefijoRechazoParticipacionYaEmpezada}{id}{CaeManagerDbContext.SufijoRechazoParticipacionYaEmpezada}";

    private static string Actividad(Guid id) =>
        $"{CaeManagerDbContext.PrefijoRechazoCierreDeActividadFueraDeHora}{id}{CaeManagerDbContext.SufijoRechazoCierreDeActividadFueraDeHora}";

    private static DbUpdateException Rechazo(string mensaje, string? restriccion, string sqlState = PostgresErrorCodes.CheckViolation) =>
        new("Fallo al guardar", new PostgresException(mensaje, "ERROR", "ERROR", sqlState, constraintName: restriccion));

    [Fact]
    public void La_participacion_ya_empezada_es_un_rechazo_temporal_de_su_fila() =>
        CaeManagerDbContext.RechazoTemporalDeContrato(
                Rechazo(Participacion(Fila), CaeManagerDbContext.DisparadorSalidaIrreversibleParticipaciones))
            .Should().Be((RechazoTemporalDeLaBase.ParticipacionYaEmpezada, Fila));

    [Fact]
    public void El_cierre_de_Actividad_fuera_de_hora_es_un_rechazo_temporal_de_su_fila() =>
        CaeManagerDbContext.RechazoTemporalDeContrato(Rechazo(Actividad(Fila), null))
            .Should().Be((RechazoTemporalDeLaBase.CierreDeActividadFueraDeHora, Fila));

    public static TheoryData<string, string?, string> OtrosRechazos => new()
    {
        // El otro rechazo del mismo disparador y con la misma restricción: la participación ya salió. No es temporal.
        { $"La participación {Fila} ya salió del contrato de acceso (Retirada): ni su estado ni su salida cambian.",
            CaeManagerDbContext.DisparadorSalidaIrreversibleParticipaciones, PostgresErrorCodes.CheckViolation },
        // El texto de la participación ya empezada con otra restricción, o sin ella.
        { Participacion(Fila), "CK_ParticipacionesContratoAcceso_RetiradaCoherente", PostgresErrorCodes.CheckViolation },
        { Participacion(Fila), null, PostgresErrorCodes.CheckViolation },
        // Los otros tres 23514 de la función de las Actividades.
        { $"La Actividad {Fila} del contrato solo cambia al cerrarse: lo demás no se reescribe.", null, PostgresErrorCodes.CheckViolation },
        { $"La Actividad {Fila} del contrato está cerrada: el cierre se escribe una sola vez y la fila ya no cambia.", null, PostgresErrorCodes.CheckViolation },
        { $"La Actividad {Fila} del contrato nace abierta: el cierre es su transición, no un dato del alta.", null, PostgresErrorCodes.CheckViolation },
        // Una restricción CHECK de la tabla, con el mensaje del servidor.
        { "new row for relation \"ActividadesContrato\" violates check constraint \"CK_ActividadesContrato_CierreCompleto\"",
            "CK_ActividadesContrato_CierreCompleto", PostgresErrorCodes.CheckViolation },
        // El rechazo de los ajustes, que decide otra traducción.
        { $"La anulación del ajuste {Fila} lleva la hora en que se escribe (now() ± 5 minutos), no otra.", null, PostgresErrorCodes.CheckViolation },
        // El texto sin un identificador válido entre el prefijo y el sufijo.
        { Actividad(Guid.Empty).Replace(Guid.Empty.ToString(), "no-es-un-uuid"), null, PostgresErrorCodes.CheckViolation },
        { CaeManagerDbContext.PrefijoRechazoCierreDeActividadFueraDeHora + CaeManagerDbContext.SufijoRechazoCierreDeActividadFueraDeHora,
            null, PostgresErrorCodes.CheckViolation },
        // El mismo texto con otro código: no es el rechazo de una regla.
        { Actividad(Fila), null, PostgresErrorCodes.ExclusionViolation },
        { Participacion(Fila), CaeManagerDbContext.DisparadorSalidaIrreversibleParticipaciones, PostgresErrorCodes.RaiseException },
    };

    [Theory]
    [MemberData(nameof(OtrosRechazos))]
    public void Otro_rechazo_sigue_siendo_un_error(string mensaje, string? restriccion, string sqlState) =>
        CaeManagerDbContext.RechazoTemporalDeContrato(Rechazo(mensaje, restriccion, sqlState)).Should().BeNull();

    [Fact]
    public void Un_fallo_que_no_viene_de_PostgreSQL_sigue_siendo_un_error() =>
        CaeManagerDbContext.RechazoTemporalDeContrato(new DbUpdateException("Fallo al guardar", new TimeoutException()))
            .Should().BeNull();

    [Fact]
    public void El_texto_del_cierre_fuera_de_hora_coincide_con_el_de_la_migracion() =>
        // Si el disparador cambia su redacción, el traductor deja de reconocerlo y vuelve el 500: este test falla antes.
        RetirarConFechaAjustesYActividadesContrato.ActividadesRetirarConFecha.Should().Contain(
            $"RAISE EXCEPTION '{CaeManagerDbContext.PrefijoRechazoCierreDeActividadFueraDeHora}%{CaeManagerDbContext.SufijoRechazoCierreDeActividadFueraDeHora}', OLD.\"Id\"");

    [Fact]
    public void El_texto_y_la_restriccion_de_la_participacion_ya_empezada_coinciden_con_los_de_la_migracion()
    {
        // El SQL del disparador va en línea en Up: se leen las operaciones que genera la migración.
        var migracion = new AnadeParticipacionesContratoAcceso { ActiveProvider = "Npgsql.EntityFrameworkCore.PostgreSQL" };
        var sql = string.Join("\n", migracion.UpOperations
            .OfType<Microsoft.EntityFrameworkCore.Migrations.Operations.SqlOperation>().Select(o => o.Sql));

        // Salto de línea e indentación libres: dependen del checkout (CRLF en Windows, LF en CI).
        sql.Should().MatchRegex(System.Text.RegularExpressions.Regex.Escape(
                $"RAISE EXCEPTION '{CaeManagerDbContext.PrefijoRechazoParticipacionYaEmpezada}%{CaeManagerDbContext.SufijoRechazoParticipacionYaEmpezada}', OLD.\"Id\"")
            + @"\s+" + System.Text.RegularExpressions.Regex.Escape(
                $"USING ERRCODE = 'check_violation', CONSTRAINT = '{CaeManagerDbContext.DisparadorSalidaIrreversibleParticipaciones}';"));
    }
}
