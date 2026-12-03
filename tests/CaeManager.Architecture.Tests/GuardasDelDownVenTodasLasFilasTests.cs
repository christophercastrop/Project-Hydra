using System.Reflection;
using System.Text.RegularExpressions;
using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Trinquete de las guardas del Down: un Down que se niega a revertir si una tabla tiene filas
/// (<c>IF EXISTS (SELECT 1 FROM public."T" ...)</c>) tiene que ver las filas de todos los Tenants, no las del contexto.
/// Con FORCE, ni el propietario evita la RLS: sin Tenant en el contexto la guarda vería cero filas y el Down las
/// borraría. Valen dos formas, y una de las dos tiene que preceder al conteo:
/// (A) quitar FORCE a la tabla (<c>ALTER TABLE [ONLY] public."T" NO FORCE ROW LEVEL SECURITY</c>) en la misma
/// operación o en una anterior del mismo Down (B-21a, B-21b);
/// (B) en el mismo bloque <c>DO</c> que cuenta, exigir un rol que evite la RLS y fallar si no lo es
/// (<c>IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = current_user AND (rolsuper OR rolbypassrls))
/// THEN RAISE EXCEPTION</c>) (B-09a2, AnadeAsignacionYCorteLecturaInbound).
/// El reconocimiento es léxico y estricto: una variante equivalente de (B) que no siga esa forma se rechaza, y quien la
/// escriba la ajusta a la forma o amplía el trinquete con su control. Las guardas anteriores a la regla que no cumplen
/// ninguna de las dos quedan en una lista cerrada que solo puede encoger.
/// </summary>
public partial class GuardasDelDownVenTodasLasFilasTests
{
    // Deuda conocida: guardas anteriores a la regla que cuentan filas sin (A) ni (B), sobre tablas que se crearon con
    // FORCE. No es una excepción revisada. No se añade ninguna: se arregla la guarda y se quita de aquí, y una entrada
    // que ya no corresponda a una guarda sin (A) ni (B) hace fallar el trinquete.
    private static readonly HashSet<string> GuardasAnteriores = new(StringComparer.Ordinal)
    {
        "20261101140000_TrazaPropiaDePurgas:TrazasPurga",
        "20261101163000_AnadeEnviosAvisoIncidenteSeguridad:EnviosAvisoIncidenteSeguridad",
        "20261112110000_CaducidadYBorradoSolicitudesAlta:TrazasPurga",
    };

    private const int TopeDeGuardasAnteriores = 3;

    private const string AsignacionYCorte = "20261202195442_AnadeAsignacionYCorteLecturaInbound";

    [GeneratedRegex(@"IF\s+EXISTS\s*\(\s*SELECT\s+1\s+FROM\s+(?:public\.)?""(?<tabla>[^""]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex GuardaConDatos();

    [GeneratedRegex(@"\bDO\s+(?<etiqueta>\$\w*\$)", RegexOptions.IgnoreCase)]
    private static partial Regex AperturaDeBloqueDo();

    [GeneratedRegex(
        @"IF\s+NOT\s+EXISTS\s*\(\s*SELECT\s+1\s+FROM\s+(?:pg_catalog\.)?pg_roles\s+WHERE\s+rolname\s*=\s*current_user\s+AND\s+" +
        @"\(\s*(?:rolsuper\s+OR\s+rolbypassrls|rolbypassrls\s+OR\s+rolsuper)\s*\)\s*\)\s*THEN\s+RAISE\s+EXCEPTION\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex ExigeRolQueEvitaRls();

    [GeneratedRegex(@"--[^\n]*|/\*.*?\*/", RegexOptions.Singleline)]
    private static partial Regex ComentarioSql();

    [Fact]
    public void Toda_guarda_del_Down_que_cuenta_filas_quita_antes_FORCE_o_exige_un_rol_que_evite_la_RLS()
    {
        var guardas = GuardasDeLosDown();

        // Control positivo de (A). Mata: no reconocer el NO FORCE (QuitaForce siempre falso) o quitarlo de una guarda de B-21.
        guardas.Should().Contain(g => g.Clave == "20261202234646_AnadeSenalesInbound:SenalesInbound" && g.QuitaForce);
        guardas.Should().Contain(g =>
            g.Clave == "20261203004619_AnadeIndicePendientesValidacionInbound:PendientesValidacionInbound" && g.QuitaForce);

        // Control positivo de (B). Mata: no reconocer la exigencia de rol (ExigeRol siempre falso), que la guarda de la
        // #67 pierda su IF NOT EXISTS sobre pg_roles, o que lo mueva detrás de los conteos.
        guardas.Should().Contain(g => g.Clave == $"{AsignacionYCorte}:AccesosLecturaInbound" && g.ExigeRol && !g.QuitaForce);
        guardas.Should().Contain(g => g.Clave == $"{AsignacionYCorte}:AsignacionesTrabajadorContratoAcceso" && g.ExigeRol);

        // Control del instrumento: ve también las que no cumplen. Mata: Valida siempre verdadero.
        guardas.Should().Contain(g => g.Clave == "20261101140000_TrazaPropiaDePurgas:TrazasPurga" && !g.Valida);

        // Mata: una guarda nueva que cuente con FORCE puesto y sin exigir el rol, o quitar (A) o (B) de una existente.
        guardas.Where(g => !g.Valida && !GuardasAnteriores.Contains(g.Clave)).Select(g => g.Clave)
            .Should().BeEmpty("la guarda tiene que ver las filas de todos los Tenants, no las del contexto");
    }

    [Fact]
    public void La_lista_de_guardas_anteriores_solo_encoge_y_no_tiene_entradas_obsoletas()
    {
        var sinFormaValida = GuardasDeLosDown().Where(g => !g.Valida).Select(g => g.Clave).ToHashSet(StringComparer.Ordinal);

        // Mata: dejar en la lista una guarda ya arreglada, una que cumpla (A) o (B) (la de la #67) o una clave inexistente.
        GuardasAnteriores.Where(c => !sinFormaValida.Contains(c))
            .Should().BeEmpty("una entrada de la lista cerrada que ya cumple (A) o (B), o que no existe, se quita");

        // Mata: añadir una entrada a la lista. Subir el tope es un cambio que la revisión tiene que justificar.
        GuardasAnteriores.Should().HaveCountLessThanOrEqualTo(TopeDeGuardasAnteriores);
    }

    // Formas válidas escritas a mano: el instrumento las acepta.
    [Theory]
    [InlineData( // (A) en la misma operación.
        """ALTER TABLE ONLY public."T" NO FORCE ROW LEVEL SECURITY; DO $m$ BEGIN IF EXISTS (SELECT 1 FROM public."T") THEN RAISE EXCEPTION 'x'; END IF; END $m$;""")]
    [InlineData( // (B) tal como la escribe la #67.
        """DO $m$ BEGIN IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN RAISE EXCEPTION 'rol %', current_user; END IF; IF EXISTS (SELECT 1 FROM public."T") THEN RAISE EXCEPTION 'x'; END IF; END $m$;""")]
    [InlineData( // (B) con el orden de los atributos invertido y sin esquema.
        """DO $$ BEGIN IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = current_user AND (rolbypassrls OR rolsuper)) THEN RAISE EXCEPTION 'rol'; END IF; IF EXISTS (SELECT 1 FROM "T") THEN RAISE EXCEPTION 'x'; END IF; END $$;""")]
    public void Control_positivo_el_instrumento_acepta_las_dos_formas(string sql)
    {
        GuardasDe("prueba", [sql]).Should().ContainSingle().Which.Valida.Should().BeTrue();
    }

    // Guardas que cuentan sin ver todas las filas: el instrumento las rechaza.
    [Theory]
    [InlineData( // Sin (A) ni (B). Mata: Valida siempre verdadero.
        """DO $m$ BEGIN IF EXISTS (SELECT 1 FROM public."T") THEN RAISE EXCEPTION 'x'; END IF; END $m$;""")]
    [InlineData( // (B) detrás del conteo. Mata: buscar la exigencia en todo el bloque y no solo antes del conteo.
        """DO $m$ BEGIN IF EXISTS (SELECT 1 FROM public."T") THEN RAISE EXCEPTION 'x'; END IF; IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN RAISE EXCEPTION 'rol'; END IF; END $m$;""")]
    [InlineData( // (B) que solo avisa. Mata: aceptar cualquier RAISE en lugar de RAISE EXCEPTION.
        """DO $m$ BEGIN IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN RAISE NOTICE 'rol'; END IF; IF EXISTS (SELECT 1 FROM public."T") THEN RAISE EXCEPTION 'x'; END IF; END $m$;""")]
    [InlineData( // (B) invertida: falla con el rol que sí evita la RLS. Mata: no exigir el NOT.
        """DO $m$ BEGIN IF EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN RAISE EXCEPTION 'rol'; END IF; IF EXISTS (SELECT 1 FROM public."T") THEN RAISE EXCEPTION 'x'; END IF; END $m$;""")]
    [InlineData( // Solo superusuario: un rol con BYPASSRLS fallaría sin motivo y uno sin él no está cubierto. Mata: aceptar uno de los dos atributos.
        """DO $m$ BEGIN IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = current_user AND (rolsuper)) THEN RAISE EXCEPTION 'rol'; END IF; IF EXISTS (SELECT 1 FROM public."T") THEN RAISE EXCEPTION 'x'; END IF; END $m$;""")]
    [InlineData( // (B) comentada con --. Mata: no quitar los comentarios antes de buscar la exigencia.
        "DO $m$ BEGIN -- IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN RAISE EXCEPTION 'rol'; END IF;\nIF EXISTS (SELECT 1 FROM public.\"T\") THEN RAISE EXCEPTION 'x'; END IF; END $m$;")]
    [InlineData( // (B) comentada con /* */. Mata: quitar solo los comentarios de línea.
        """DO $m$ BEGIN /* IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN RAISE EXCEPTION 'rol'; END IF; */ IF EXISTS (SELECT 1 FROM public."T") THEN RAISE EXCEPTION 'x'; END IF; END $m$;""")]
    [InlineData( // (B) en el cuerpo de una función creada antes, que no se ejecuta. Mata: buscar la exigencia fuera del bloque DO del conteo.
        """CREATE FUNCTION public.f() RETURNS void LANGUAGE plpgsql AS $$ BEGIN IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN RAISE EXCEPTION 'rol'; END IF; END $$; DO $m$ BEGIN IF EXISTS (SELECT 1 FROM public."T") THEN RAISE EXCEPTION 'x'; END IF; END $m$;""")]
    [InlineData( // (B) en un bloque DO anterior ya cerrado. Mata: no comprobar que el bloque sigue abierto en el conteo.
        """DO $$ BEGIN IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN RAISE EXCEPTION 'rol'; END IF; END $$; SELECT 1; DO $$ BEGIN IF EXISTS (SELECT 1 FROM public."T") THEN RAISE EXCEPTION 'x'; END IF; END $$;""")]
    [InlineData( // NO FORCE de otra tabla. Mata: no exigir que (A) nombre la tabla del conteo.
        """ALTER TABLE ONLY public."Otra" NO FORCE ROW LEVEL SECURITY; DO $m$ BEGIN IF EXISTS (SELECT 1 FROM public."T") THEN RAISE EXCEPTION 'x'; END IF; END $m$;""")]
    public void Control_negativo_una_guarda_que_cuenta_sin_A_ni_B_se_detecta(string sql)
    {
        GuardasDe("prueba", [sql]).Should().ContainSingle().Which.Valida.Should().BeFalse();
    }

    private sealed record Guarda(string Clave, bool QuitaForce, bool ExigeRol)
    {
        public bool Valida => QuitaForce || ExigeRol;
    }

    private static List<Guarda> GuardasDeLosDown()
    {
        var guardas = new List<Guarda>();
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

            guardas.AddRange(GuardasDe(id!, down.OfType<SqlOperation>().Select(o => o.Sql)));
        }

        return guardas;
    }

    private static List<Guarda> GuardasDe(string id, IEnumerable<string> sqlsDelDown)
    {
        var guardas = new List<Guarda>();
        var previo = "";
        foreach (var sql in sqlsDelDown)
        {
            foreach (Match guarda in GuardaConDatos().Matches(sql))
            {
                var tabla = guarda.Groups["tabla"].Value;
                var antes = previo + sql[..guarda.Index];
                var quitaForce = Regex.IsMatch(antes,
                    $@"ALTER\s+TABLE\s+(?:ONLY\s+)?(?:public\.)?""{Regex.Escape(tabla)}""\s+NO\s+FORCE\s+ROW\s+LEVEL\s+SECURITY",
                    RegexOptions.IgnoreCase);
                guardas.Add(new Guarda($"{id}:{tabla}", quitaForce, ExigeRolAntesDelConteo(sql[..guarda.Index])));
            }

            previo += sql + "\n";
        }

        return guardas;
    }

    // (B): la exigencia tiene que estar en el bloque DO que todavía está abierto en el conteo, entre su apertura y el
    // conteo, fuera de comentarios. Un bloque DO ya cerrado o el cuerpo de una función creada no cuentan.
    private static bool ExigeRolAntesDelConteo(string sqlHastaElConteo)
    {
        var apertura = AperturaDeBloqueDo().Matches(sqlHastaElConteo).LastOrDefault();
        if (apertura is null)
        {
            return false; // El conteo no está en un bloque DO: (B) no lo protege.
        }

        var cuerpo = sqlHastaElConteo[(apertura.Index + apertura.Length)..];
        if (cuerpo.Contains(apertura.Groups["etiqueta"].Value, StringComparison.Ordinal))
        {
            return false; // El bloque se cerró antes del conteo: el conteo no está en él.
        }

        return ExigeRolQueEvitaRls().IsMatch(ComentarioSql().Replace(cuerpo, " "));
    }
}
