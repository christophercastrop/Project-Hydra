using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Las guardas del Down que se niegan a revertir si hay evidencia (trazas de purga, avisos de seguridad enviados) cuentan
/// filas de tablas con FORCE ROW LEVEL SECURITY. Con FORCE, ni el propietario evita la RLS: un migrador sin BYPASSRLS
/// vería cero filas y el Down borraría la evidencia. Cada guarda sigue el patrón de <c>AnadeSenalesInbound</c>: bloquea
/// la tabla, le quita FORCE, se niega si la RLS sigue activa y solo entonces cuenta, todo dentro de la transacción de la
/// migración; y si la tabla sobrevive al Down, repone FORCE. El comportamiento con un rol real solo se mediría en la
/// suite de integración; aquí se fija el texto.
/// </summary>
public class GuardasDeEvidenciaDelDownQuitanForceTests
{
    public static TheoryData<string, string, string, bool> Guardas => new()
    {
        { nameof(TrazaPropiaDePurgas), "TrazasPurga", "IF EXISTS (SELECT 1 FROM public.\"TrazasPurga\") THEN", false },
        {
            nameof(AnadeEnviosAvisoIncidenteSeguridad), "EnviosAvisoIncidenteSeguridad",
            "IF EXISTS (SELECT 1 FROM public.\"EnviosAvisoIncidenteSeguridad\") THEN", false
        },
        {
            nameof(CaducidadYBorradoSolicitudesAlta), "TrazasPurga",
            "IF EXISTS (SELECT 1 FROM public.\"TrazasPurga\" WHERE \"Purga\" = 'SolicitudesAlta') THEN", true
        },
    };

    [Theory]
    [MemberData(nameof(Guardas))]
    public void La_guarda_quita_FORCE_antes_de_contar_y_la_tabla_no_queda_sin_FORCE(
        string migracion, string tabla, string cuenta, bool laTablaSobrevive)
    {
        var tipo = typeof(TrazaPropiaDePurgas).Assembly
            .GetType($"CaeManager.Migrations.PostgreSQL.Migrations.{migracion}", throwOnError: true)!;
        var down = ((Migration)Activator.CreateInstance(tipo)!).DownOperations;
        var guarda = down.OfType<SqlOperation>().Where(o => o.Sql.Contains(cuenta, StringComparison.Ordinal))
            .Should().ContainSingle().Subject;
        var sql = guarda.Sql;

        // Mata: sacar la guarda de la transacción de la migración; si abortara, el NO FORCE quedaría aplicado.
        guarda.SuppressTransaction.Should().BeFalse();

        var bloqueo = sql.IndexOf($"LOCK TABLE public.\"{tabla}\" IN ACCESS EXCLUSIVE MODE;", StringComparison.Ordinal);
        var quitaForce = sql.IndexOf(
            $"ALTER TABLE ONLY public.\"{tabla}\" NO FORCE ROW LEVEL SECURITY;", StringComparison.Ordinal);
        var rlsActiva = sql.IndexOf(
            $"IF pg_catalog.row_security_active('public.\"{tabla}\"'::regclass) THEN", StringComparison.Ordinal);
        var recuento = sql.IndexOf(cuenta, StringComparison.Ordinal);

        // Mata: contar con FORCE puesto (sin NO FORCE, o con él después del recuento), quitar el bloqueo que impide que
        // otra sesión vea la tabla sin FORCE, o quitar la negativa por RLS activa.
        bloqueo.Should().BeGreaterThan(-1, "la tabla se bloquea antes de quitarle FORCE");
        quitaForce.Should().BeGreaterThan(bloqueo, "FORCE se quita con la tabla ya bloqueada");
        rlsActiva.Should().BeGreaterThan(quitaForce, "la negativa por RLS activa va después de quitar FORCE");
        recuento.Should().BeGreaterThan(rlsActiva, "solo se cuenta cuando la RLS ya no se aplica al rol");

        var reponeForce = sql.IndexOf(
            $"ALTER TABLE ONLY public.\"{tabla}\" FORCE ROW LEVEL SECURITY;", StringComparison.Ordinal);
        if (laTablaSobrevive)
        {
            // Mata: dejar la tabla sin FORCE tras un Down que no aborta.
            reponeForce.Should().BeGreaterThan(recuento, "la tabla sigue existiendo y vuelve a tener FORCE");
        }
        else
        {
            // Mata: quitar el DROP TABLE de una tabla a la que la guarda deja sin FORCE.
            var borraEnLaGuarda = sql.IndexOf($"DROP TABLE public.\"{tabla}\";", StringComparison.Ordinal) > recuento;
            var borraDespues = down.SkipWhile(o => !ReferenceEquals(o, guarda)).OfType<DropTableOperation>()
                .Any(o => o.Name == tabla);
            (borraEnLaGuarda || borraDespues).Should().BeTrue("la tabla sin FORCE se borra en el mismo Down");
        }
    }
}
