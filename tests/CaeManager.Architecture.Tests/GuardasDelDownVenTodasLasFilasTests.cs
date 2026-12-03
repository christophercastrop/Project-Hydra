using System.Reflection;
using System.Text.RegularExpressions;
using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Trinquete de las guardas del Down: un Down que se niega a revertir si una tabla tiene filas
/// (<c>IF EXISTS (SELECT 1 FROM public."T" ...)</c>) tiene que quitar antes FORCE a esa tabla
/// (<c>ALTER TABLE [ONLY] public."T" NO FORCE ROW LEVEL SECURITY</c>) en la misma operación o en una anterior del
/// mismo Down. Con FORCE, ni el propietario evita la RLS: sin Tenant en el contexto la guarda vería cero filas y el
/// Down las borraría. El hallazgo apareció en B-21a y B-21b; las guardas anteriores quedan en una lista cerrada que
/// solo puede encoger.
/// </summary>
public partial class GuardasDelDownVenTodasLasFilasTests
{
    // Anteriores a la regla, sin revisar si su tabla tiene FORCE. No se añade ninguna: se arregla la guarda.
    private static readonly HashSet<string> GuardasAnteriores = new(StringComparer.Ordinal)
    {
        "20261101140000_TrazaPropiaDePurgas:TrazasPurga",
        "20261101163000_AnadeEnviosAvisoIncidenteSeguridad:EnviosAvisoIncidenteSeguridad",
        "20261112110000_CaducidadYBorradoSolicitudesAlta:TrazasPurga",
        "20261202195442_AnadeAsignacionYCorteLecturaInbound:AccesosLecturaInbound",
        "20261202195442_AnadeAsignacionYCorteLecturaInbound:AsignacionesTrabajadorContratoAcceso",
    };

    [GeneratedRegex(@"IF\s+EXISTS\s*\(\s*SELECT\s+1\s+FROM\s+(?:public\.)?""(?<tabla>[^""]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex GuardaConDatos();

    [Fact]
    public void Toda_guarda_del_Down_que_cuenta_filas_quita_antes_FORCE_a_su_tabla()
    {
        var guardas = GuardasDeLosDown();

        // Control del instrumento: reconoce las guardas que se sabe que hay, con NO FORCE y sin él.
        guardas.Should().Contain(g => g.Clave == "20261202234646_AnadeSenalesInbound:SenalesInbound" && g.QuitaForce);
        guardas.Should().Contain(g =>
            g.Clave == "20261203004619_AnadeIndicePendientesValidacionInbound:PendientesValidacionInbound" && g.QuitaForce);
        guardas.Should().Contain(g => g.Clave == "20261101140000_TrazaPropiaDePurgas:TrazasPurga" && !g.QuitaForce);

        // Mata: una guarda nueva que cuente con FORCE puesto, o quitar el NO FORCE de una de las de B-21.
        guardas.Where(g => !g.QuitaForce && !GuardasAnteriores.Contains(g.Clave)).Select(g => g.Clave)
            .Should().BeEmpty("la guarda tiene que ver las filas de todos los Tenants, no las del contexto");
    }

    private static List<(string Clave, bool QuitaForce)> GuardasDeLosDown()
    {
        var guardas = new List<(string Clave, bool QuitaForce)>();
        var migraciones = typeof(AnadeSenalesInbound).Assembly.GetTypes()
            .Where(t => typeof(Migration).IsAssignableFrom(t) && !t.IsAbstract)
            .Select(t => (Id: t.GetCustomAttribute<MigrationAttribute>()?.Id, Tipo: t))
            .Where(m => m.Id is not null);

        foreach (var (id, tipo) in migraciones)
        {
            IReadOnlyList<MigrationOperation> down;
            try
            {
                down = ((Migration)Activator.CreateInstance(tipo)!).DownOperations;
            }
            catch (NotSupportedException)
            {
                continue; // Línea base: no se revierte, no tiene guarda.
            }

            var previo = "";
            foreach (var sql in down.OfType<SqlOperation>().Select(o => o.Sql))
            {
                foreach (Match guarda in GuardaConDatos().Matches(sql))
                {
                    var tabla = guarda.Groups["tabla"].Value;
                    var antes = previo + sql[..guarda.Index];
                    var quitaForce = Regex.IsMatch(antes,
                        $@"ALTER\s+TABLE\s+(?:ONLY\s+)?(?:public\.)?""{Regex.Escape(tabla)}""\s+NO\s+FORCE\s+ROW\s+LEVEL\s+SECURITY",
                        RegexOptions.IgnoreCase);
                    guardas.Add(($"{id}:{tabla}", quitaForce));
                }

                previo += sql + "\n";
            }
        }

        return guardas;
    }
}
