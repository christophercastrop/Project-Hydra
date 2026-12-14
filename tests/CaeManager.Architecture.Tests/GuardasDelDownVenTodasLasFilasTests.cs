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
/// (B) como primera sentencia del bloque <c>DO</c> que cuenta, exigir un rol que evite la RLS y fallar si no lo es
/// (<c>IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = current_user AND (rolsuper OR rolbypassrls))
/// THEN RAISE EXCEPTION</c>) (B-09a2, AnadeAsignacionYCorteLecturaInbound).
/// Solo se omite el cuerpo delimitado por dólares de un CREATE OR REPLACE FUNCTION si la sentencia completa
/// coincide con la de un Up estrictamente anterior, salvo finales de línea y CREATE frente a CREATE OR REPLACE.
/// Se sigue contando si la cabecera menciona trigger o event_trigger, o si cualquier operación SQL del Down
/// menciona el nombre fuera de esa sentencia, con o sin esquema o comillas. Se ignoran las mayúsculas y se
/// cuentan incluso las menciones en comentarios y literales. Una etiqueta de dólar como $f$ no nombra a f.
/// El reconocimiento es léxico y estricto: una variante equivalente de (B) que no siga esa forma se rechaza, y quien la
/// escriba la ajusta a la forma o amplía el trinquete con su control. Límites conocidos: no ve un cambio de rol entre
/// (B) y el conteo, un manejador EXCEPTION que se trague el RAISE ni llamadas indirectas o con el nombre construido
/// dinámicamente. Tampoco ve el SQL de operaciones que no son SqlOperation ni los identificadores U&amp;"...".
/// Las guardas anteriores sin ninguna de las dos formas quedan en una lista cerrada que solo encoge.
/// </summary>
public partial class GuardasDelDownVenTodasLasFilasTests
{
    // Deuda conocida: guardas anteriores a la regla que cuentan filas sin (A) ni (B), sobre tablas que se crearon con
    // FORCE. No es una excepción revisada. No se añade ninguna: se arregla la guarda y se quita de aquí, y una entrada
    // que ya no corresponda a una guarda sin (A) ni (B) hace fallar el trinquete.
    private static readonly HashSet<string> GuardasAnteriores = new(StringComparer.Ordinal)
    {
        // Entró en main antes que esta regla (auditoría de plataforma, O0-2): misma deuda, no una excepción revisada.
        // Se arregla en el issue #114. Las de TrazaPropiaDePurgas, AnadeEnviosAvisoIncidenteSeguridad y
        // CaducidadYBorradoSolicitudesAlta ya quitan FORCE antes de contar y salieron de la lista.
        "20261130210904_AnadeRegistrosAuditoriaPlataforma:RegistrosAuditoriaPlataforma",
    };

    private const int TopeDeGuardasAnteriores = 1;

    // Guarda real que todavía cuenta sin (A) ni (B): sostiene el control del instrumento sobre las migraciones reales.
    // Quien la arregle (issue #114) tiene que revisar ese control a la vez.
    private const string GuardaSinFormaConocida = "20261130210904_AnadeRegistrosAuditoriaPlataforma:RegistrosAuditoriaPlataforma";

    private const string AsignacionYCorte = "20261202195442_AnadeAsignacionYCorteLecturaInbound";

    [GeneratedRegex(@"IF\s+EXISTS\s*\(\s*SELECT\s+1\s+FROM\s+(?:public\.)?""(?<tabla>[^""]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex GuardaConDatos();

    [GeneratedRegex(@"\bDO\s+(?:LANGUAGE\s+\w+\s+)?(?<etiqueta>\$\w*\$)", RegexOptions.IgnoreCase)]
    private static partial Regex AperturaDeBloqueDo();

    // La exigencia es la primera sentencia del bloque (tras su DECLARE, si lo hay): así no queda dentro de un IF, un
    // ELSIF ni un sub-bloque con EXCEPTION que la salte o se trague el RAISE.
    [GeneratedRegex(
        @"^\s*(?:DECLARE\b(?:(?!\bBEGIN\b).)*)?\bBEGIN\s+IF\s+NOT\s+EXISTS\s*\(\s*SELECT\s+1\s+FROM\s+(?:pg_catalog\.)?pg_roles\s+WHERE\s+" +
        @"rolname\s*=\s*current_user\s+AND\s+\(\s*(?:rolsuper\s+OR\s+rolbypassrls|rolbypassrls\s+OR\s+rolsuper)\s*\)\s*\)\s*" +
        @"THEN\s+RAISE\s+EXCEPTION\b",
        RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex ExigeRolQueEvitaRls();

    [GeneratedRegex(@"--[^\n]*|/\*.*?\*/", RegexOptions.Singleline)]
    private static partial Regex ComentarioSql();

    // Saltar comentarios, literales y otros bloques entre dólares para no tomar su texto por una creación.
    // El cierre es la primera repetición de la etiqueta, aunque detrás no venga el punto y coma.
    [GeneratedRegex(
        """--[^\n]*|/\*.*?\*/|'(?:''|[^'])*'|"(?:""|[^"])*"|""" +
        @"\bCREATE (?<reemplaza>OR REPLACE )?(?<definicion>FUNCTION\s+" +
        """(?:(?:"\w+"|\w+)\s*\.\s*)?(?<nombre>"\w+"|\w+)\s*\((?<cabecera>[^;$]+?)\bAS\s+""" +
        @"(?<etiqueta>\$\w*\$)(?<cuerpo>(?:(?!\k<etiqueta>).)*)\k<etiqueta>\s*;)|(?<otra>\$\w*\$).*?\k<otra>",
        RegexOptions.Singleline)]
    private static partial Regex FuncionOBloqueSql();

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
        guardas.Should().Contain(g => g.Clave == GuardaSinFormaConocida && !g.Valida);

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

        // Mata: añadir una entrada a la lista, también después de quitar otra arreglada. El tope es exacto: al arreglar
        // una guarda se baja, y subirlo es un cambio que la revisión tiene que justificar.
        GuardasAnteriores.Should().HaveCount(TopeDeGuardasAnteriores);
    }

    // Formas válidas escritas a mano: el instrumento las acepta.
    [Theory]
    [InlineData( // (A) en la misma operación.
        """ALTER TABLE ONLY public."T" NO FORCE ROW LEVEL SECURITY; DO $m$ BEGIN IF EXISTS (SELECT 1 FROM public."T") THEN RAISE EXCEPTION 'x'; END IF; END $m$;""")]
    [InlineData( // (B) tal como la escribe la #67.
        """DO $m$ BEGIN IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN RAISE EXCEPTION 'rol %', current_user; END IF; IF EXISTS (SELECT 1 FROM public."T") THEN RAISE EXCEPTION 'x'; END IF; END $m$;""")]
    [InlineData( // (B) con el orden de los atributos invertido y sin esquema.
        """DO $$ BEGIN IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = current_user AND (rolbypassrls OR rolsuper)) THEN RAISE EXCEPTION 'rol'; END IF; IF EXISTS (SELECT 1 FROM "T") THEN RAISE EXCEPTION 'x'; END IF; END $$;""")]
    [InlineData( // (B) tras un DECLARE y con un comentario de línea delante. Mata: no quitar los comentarios, o no admitir DECLARE.
        "DO $m$ DECLARE n int; BEGIN -- exige un rol que evite la RLS\nIF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN RAISE EXCEPTION 'rol'; END IF; IF EXISTS (SELECT 1 FROM public.\"T\") THEN RAISE EXCEPTION 'x'; END IF; END $m$;")]
    [InlineData( // (B) con un comentario de bloque delante. Mata: quitar solo los comentarios de línea.
        """DO $m$ BEGIN /* exige un rol que evite la RLS */ IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN RAISE EXCEPTION 'rol'; END IF; IF EXISTS (SELECT 1 FROM public."T") THEN RAISE EXCEPTION 'x'; END IF; END $m$;""")]
    [InlineData( // (B) en un bloque DO precedido de otro ya cerrado. Mata: tomar la primera apertura de DO en lugar de la última.
        """DO $a$ BEGIN NULL; END $a$; DO $b$ BEGIN IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN RAISE EXCEPTION 'rol'; END IF; IF EXISTS (SELECT 1 FROM public."T") THEN RAISE EXCEPTION 'x'; END IF; END $b$;""")]
    [InlineData( // (B) en un DO con LANGUAGE explícito. Mata: no reconocer DO LANGUAGE plpgsql $x$ como apertura.
        """DO LANGUAGE plpgsql $n$ BEGIN IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN RAISE EXCEPTION 'rol'; END IF; IF EXISTS (SELECT 1 FROM public."T") THEN RAISE EXCEPTION 'x'; END IF; END $n$;""")]
    public void Control_positivo_el_instrumento_acepta_las_dos_formas(string sql)
    {
        GuardasDe("prueba", [sql]).Should().ContainSingle().Which.Valida.Should().BeTrue();
    }

    // Guardas que cuentan sin ver todas las filas: el instrumento las rechaza.
    [Theory]
    [InlineData( // Sin (A) ni (B). Mata: Valida siempre verdadero.
        """DO $m$ BEGIN IF EXISTS (SELECT 1 FROM public."T") THEN RAISE EXCEPTION 'x'; END IF; END $m$;""")]
    [InlineData( // (B) detrás del conteo. Mata: quitar el ancla de primera sentencia y buscar en todo el bloque.
        """DO $m$ BEGIN IF EXISTS (SELECT 1 FROM public."T") THEN RAISE EXCEPTION 'x'; END IF; IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN RAISE EXCEPTION 'rol'; END IF; END $m$;""")]
    [InlineData( // (B) que solo avisa. Mata: aceptar cualquier RAISE en lugar de RAISE EXCEPTION.
        """DO $m$ BEGIN IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN RAISE NOTICE 'rol'; END IF; IF EXISTS (SELECT 1 FROM public."T") THEN RAISE EXCEPTION 'x'; END IF; END $m$;""")]
    [InlineData( // (B) invertida: falla con el rol que sí evita la RLS. Mata: no exigir el NOT.
        """DO $m$ BEGIN IF EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN RAISE EXCEPTION 'rol'; END IF; IF EXISTS (SELECT 1 FROM public."T") THEN RAISE EXCEPTION 'x'; END IF; END $m$;""")]
    [InlineData( // Solo superusuario: un rol con BYPASSRLS fallaría sin motivo y uno sin él no está cubierto. Mata: aceptar uno de los dos atributos.
        """DO $m$ BEGIN IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = current_user AND (rolsuper)) THEN RAISE EXCEPTION 'rol'; END IF; IF EXISTS (SELECT 1 FROM public."T") THEN RAISE EXCEPTION 'x'; END IF; END $m$;""")]
    [InlineData( // (B) comentada con --. Mata: quitar el ancla y buscar sin quitar los comentarios.
        "DO $m$ BEGIN NULL; -- IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN RAISE EXCEPTION 'rol'; END IF;\nIF EXISTS (SELECT 1 FROM public.\"T\") THEN RAISE EXCEPTION 'x'; END IF; END $m$;")]
    [InlineData( // (B) comentada con /* */. Mata: quitar el ancla y buscar sin quitar los comentarios de bloque.
        """DO $m$ BEGIN NULL; /* IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN RAISE EXCEPTION 'rol'; END IF; */ IF EXISTS (SELECT 1 FROM public."T") THEN RAISE EXCEPTION 'x'; END IF; END $m$;""")]
    [InlineData( // (B) dentro de un IF que no se ejecuta. Mata: quitar el ancla de primera sentencia.
        """DO $m$ BEGIN IF false THEN IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN RAISE EXCEPTION 'rol'; END IF; END IF; IF EXISTS (SELECT 1 FROM public."T") THEN RAISE EXCEPTION 'x'; END IF; END $m$;""")]
    [InlineData( // (B) como ELSIF de un IF que siempre entra. Mata: quitar el ancla de primera sentencia.
        """DO $m$ BEGIN IF true THEN NULL; ELSIF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN RAISE EXCEPTION 'rol'; END IF; IF EXISTS (SELECT 1 FROM public."T") THEN RAISE EXCEPTION 'x'; END IF; END $m$;""")]
    [InlineData( // (B) en un sub-bloque que se traga el RAISE. Mata: aceptar un BEGIN cualquiera y no el del bloque DO.
        """DO $m$ BEGIN NULL; BEGIN IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN RAISE EXCEPTION 'rol'; END IF; EXCEPTION WHEN OTHERS THEN NULL; END; IF EXISTS (SELECT 1 FROM public."T") THEN RAISE EXCEPTION 'x'; END IF; END $m$;""")]
    [InlineData( // Lo mismo tras un DECLARE. Mata: dejar que el DECLARE se extienda más allá del primer BEGIN.
        """DO $m$ DECLARE n int; BEGIN NULL; BEGIN IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN RAISE EXCEPTION 'rol'; END IF; EXCEPTION WHEN OTHERS THEN NULL; END; IF EXISTS (SELECT 1 FROM public."T") THEN RAISE EXCEPTION 'x'; END IF; END $m$;""")]
    [InlineData( // (B) en el cuerpo de una función creada antes, que no se ejecuta. Mata: buscar la exigencia en todo el texto anterior al conteo y no en el bloque DO que cuenta.
        """CREATE FUNCTION public.f() RETURNS void LANGUAGE plpgsql AS $$ BEGIN IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN RAISE EXCEPTION 'rol'; END IF; END $$; DO $m$ BEGIN IF EXISTS (SELECT 1 FROM public."T") THEN RAISE EXCEPTION 'x'; END IF; END $m$;""")]
    [InlineData( // (B) en un bloque DO ya cerrado y el conteo en el cuerpo de una función. Mata: no comprobar que el bloque DO sigue abierto en el conteo.
        """DO $$ BEGIN IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN RAISE EXCEPTION 'rol'; END IF; END $$; CREATE FUNCTION public.f() RETURNS void LANGUAGE plpgsql AS $f$ BEGIN IF EXISTS (SELECT 1 FROM public."T") THEN RAISE EXCEPTION 'x'; END IF; END $f$;""")]
    [InlineData( // NO FORCE de otra tabla. Mata: no exigir que (A) nombre la tabla del conteo.
        """ALTER TABLE ONLY public."Otra" NO FORCE ROW LEVEL SECURITY; DO $m$ BEGIN IF EXISTS (SELECT 1 FROM public."T") THEN RAISE EXCEPTION 'x'; END IF; END $m$;""")]
    public void Control_negativo_una_guarda_que_cuenta_sin_A_ni_B_se_detecta(string sql)
    {
        GuardasDe("prueba", [sql]).Should().ContainSingle().Which.Valida.Should().BeFalse();
    }

    private const string Funcion = """
        CREATE FUNCTION public.f() RETURNS void LANGUAGE plpgsql AS $f$
        BEGIN IF EXISTS (SELECT 1 FROM public."T") THEN RAISE EXCEPTION 'x'; END IF; END
        $f$;
        """;

    private static readonly string Restauracion = Funcion.Replace("CREATE ", "CREATE OR REPLACE ");

    [Fact]
    public void El_Down_puede_restaurar_la_funcion_identica_de_un_Up_anterior()
    {
        GuardasDeLosDown([("02", [], [Restauracion.ReplaceLineEndings("\n")]), ("01", [Funcion.ReplaceLineEndings("\r\n")], [])])
            .Should().BeEmpty();
    }

    [Theory]
    [InlineData("'x'", "'y'")]
    [InlineData("public.f", "public.g")]
    [InlineData("OR REPLACE ", "")]
    public void Cambiar_un_caracter_o_crear_sin_reemplazar_conserva_el_conteo(string original, string cambio)
    {
        GuardasDeLosDown([("01", [Funcion], []), ("02", [], [Restauracion.Replace(original, cambio)])])
            .Should().ContainSingle().Which.Valida.Should().BeFalse();
    }

    [Fact]
    public void El_Up_de_la_misma_migracion_o_de_una_posterior_no_justifica_la_restauracion()
    {
        GuardasDeLosDown([("02", [Funcion], [Restauracion]), ("01", [], [Restauracion])])
            .Should().Equal(new Guarda("01:T", false, false), new Guarda("02:T", false, false));
    }

    [Fact]
    public void Una_funcion_comentada_en_el_Up_no_cuenta_como_creada()
    {
        GuardasDeLosDown([("01", ["/* " + Funcion + " */"], []), ("02", [], [Restauracion])])
            .Should().ContainSingle().Which.Valida.Should().BeFalse();
    }

    [Theory]
    [InlineData("DO $d$ BEGIN IF false THEN {0} END IF; END $d$;")]
    [InlineData("SELECT '{0}';")]
    public void Un_CREATE_dentro_de_un_bloque_o_un_literal_no_cuenta_como_creacion(string formato)
    {
        var funcion = Funcion.Replace("RAISE EXCEPTION 'x'", "NULL");
        var restauracion = funcion.Replace("CREATE ", "CREATE OR REPLACE ");
        GuardasDeLosDown([("01", [string.Format(formato, funcion)], []), ("02", [], [restauracion])])
            .Should().Equal(new Guarda("02:T", false, false));
    }

    [Fact]
    public void Un_identificador_entre_comillas_no_crea_una_funcion()
    {
        const string sql = """SELECT 1 AS "CREATE FUNCTION f() RETURNS int AS $f$SELECT 1$f$;";""";
        FuncionOBloqueSql().Matches(sql).Should().NotContain(m => m.Groups["definicion"].Success);
    }

    [Theory]
    [InlineData("{0}\nSELECT public.f();")]
    [InlineData("{0}", "DO $d$ BEGIN PERFORM public.f(); END $d$;")]
    [InlineData("SELECT f();", "{0}")]
    [InlineData("{0}", "SELECT 'F';")]
    [InlineData("SELECT \"PUBLIC\".\"F\"();\n{0}")]
    public void Una_mencion_en_cualquier_operacion_del_Down_conserva_el_conteo(params string[] operaciones)
    {
        var down = operaciones.Select(sql => string.Format(sql, Restauracion));
        GuardasDeLosDown([("01", [Funcion], []), ("02", [], down)]).Should().Equal(new Guarda("02:T", false, false));
    }

    [Fact]
    public void Una_llamada_sin_comillas_a_una_funcion_restaurada_con_comillas_conserva_el_conteo()
    {
        var funcion = Funcion.Replace("public.f", "public.\"f\"");
        var restauracion = Restauracion.Replace("public.f", "public.\"f\"");
        GuardasDeLosDown([("01", [funcion], []), ("02", [], [restauracion, "SELECT public.f();"])])
            .Should().Equal(new Guarda("02:T", false, false));
    }

    [Theory]
    [InlineData("trigger")]
    [InlineData("event_trigger")]
    public void Una_funcion_de_trigger_restaurada_siempre_conserva_el_conteo(string retorno)
    {
        GuardasDeLosDown([("01", [Funcion.Replace("void", retorno)], []),
            ("02", [], [Restauracion.Replace("void", retorno)])]).Should().Equal(new Guarda("02:T", false, false));
    }

    [Fact]
    public void La_guarda_del_Down_junto_a_la_funcion_restaurada_sigue_contando()
    {
        const string guarda = """DO $f$ BEGIN IF EXISTS (SELECT 1 FROM public."Otra") THEN RAISE EXCEPTION 'x'; END IF; END $f$;""";
        GuardasDeLosDown([("01", [Restauracion], []), ("02", [], [Restauracion + "\n" + guarda])])
            .Should().Equal(new Guarda("02:Otra", false, false));
    }

    private sealed record Guarda(string Clave, bool QuitaForce, bool ExigeRol)
    {
        public bool Valida => QuitaForce || ExigeRol;
    }

    private static List<Guarda> GuardasDeLosDown() => GuardasDeLosDown(SqlDeMigraciones());

    private static IEnumerable<(string Id, IEnumerable<string> Up, IEnumerable<string> Down)> SqlDeMigraciones()
    {
        var migraciones = typeof(AnadeSenalesInbound).Assembly.GetTypes()
            .Where(t => typeof(Migration).IsAssignableFrom(t) && !t.IsAbstract)
            .Select(t => (Id: t.GetCustomAttribute<MigrationAttribute>()?.Id, Tipo: t))
            .Where(m => m.Id is not null);

        foreach (var (id, tipo) in migraciones)
        {
            var migracion = (Migration)Activator.CreateInstance(tipo)!;
            IReadOnlyList<MigrationOperation> down;
            try
            {
                down = migracion.DownOperations;
            }
            catch (NotSupportedException)
            {
                down = []; // La línea base no se revierte, pero su Up también crea funciones.
            }

            yield return (id!, migracion.UpOperations.OfType<SqlOperation>().Select(o => o.Sql),
                down.OfType<SqlOperation>().Select(o => o.Sql));
        }
    }

    private static List<Guarda> GuardasDeLosDown(IEnumerable<(string Id, IEnumerable<string> Up, IEnumerable<string> Down)> migraciones)
    {
        var guardas = new List<Guarda>();
        var anteriores = new HashSet<string>(StringComparer.Ordinal);

        static string Definicion(Match m) => m.Groups["definicion"].Value.ReplaceLineEndings("\n");

        string OmitirCuerpoRestaurado(Match m, string[] operaciones, int indice)
        {
            const RegexOptions opciones = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
            if (!m.Groups["reemplaza"].Success || !anteriores.Contains(Definicion(m))
                || Regex.IsMatch(m.Groups["cabecera"].Value, @"\b(?:event_)?trigger\b", opciones))
            {
                return m.Value;
            }

            var nombre = m.Groups["nombre"].Value.Trim('"');
            var resto = operaciones.Where((_, i) => i != indice).Append(operaciones[indice].Remove(m.Index, m.Length));
            if (resto.Any(sql => Regex.IsMatch(sql, $@"(?<![\w$]){nombre}(?![\w$])", opciones)))
            {
                return m.Value;
            }

            var cuerpo = m.Groups["cuerpo"];
            return m.Value.Remove(cuerpo.Index - m.Index, cuerpo.Length);
        }

        foreach (var (id, up, down) in migraciones.OrderBy(m => m.Id, StringComparer.Ordinal))
        {
            var operaciones = down.ToArray();
            guardas.AddRange(GuardasDe(id, operaciones.Select((sql, i) =>
                FuncionOBloqueSql().Replace(sql, m => OmitirCuerpoRestaurado(m, operaciones, i)))));
            anteriores.UnionWith(up.SelectMany(sql => FuncionOBloqueSql().Matches(sql))
                .Where(m => m.Groups["definicion"].Success).Select(Definicion));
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

    // (B): la exigencia tiene que ser la primera sentencia del bloque DO que todavía está abierto en el conteo, sin
    // contar comentarios. Un bloque DO ya cerrado o el cuerpo de una función creada no cuentan.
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
