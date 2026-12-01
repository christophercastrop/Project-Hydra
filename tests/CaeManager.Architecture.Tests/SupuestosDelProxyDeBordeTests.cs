using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Los dos supuestos de despliegue de los que depende que la IP del cliente sea
/// auténtica (REC-019). La aplicación acepta <c>X-Forwarded-For</c> de
/// cualquier remitente —eso lo mide <c>CabecerasDeProxyDeBordeTests</c>—, así
/// que lo único que impide falsificarla vive fuera del código C#: en el
/// Caddyfile y en el compose. Aquí se vigilan esos dos ficheros para que el
/// supuesto no se erosione en silencio.
///
/// <para>
/// <b>Medido el 2026-09-18</b> contra <c>caddy:2.11.4-alpine</c> con el digest
/// que fija el compose de producción: con el Caddyfile tal cual está, una
/// petición que llega con <c>X-Forwarded-For: 1.2.3.4</c> alcanza al backend
/// con la IP real del cliente y sin rastro del valor falsificado —igual con una
/// cadena de varios saltos y con la cabecera repetida—. La mutación
/// <c>trusted_proxies static 0.0.0.0/0</c> hace pasar el valor falso
/// (<c>X-Forwarded-For: 1.2.3.4, 172.20.0.5</c>), que es lo que demuestra que
/// la propiedad la gobierna esa directiva. La documentación de Caddy lo declara
/// en la opción global homónima: por defecto no se confía en ningún proxy.
/// </para>
/// </summary>
public class SupuestosDelProxyDeBordeTests
{
    [Fact]
    public void El_Caddyfile_no_confia_en_las_cabeceras_entrantes()
    {
        var caddyfile = File.ReadAllText(RutaDeDespliegue("Caddyfile"));

        caddyfile.Should().NotContainEquivalentOf("trusted_proxies",
            "es la directiva que hace a Caddy conservar el X-Forwarded-For que envía el cliente en vez de " +
            "reemplazarlo por la IP real. La aplicación no filtra por remitente (KnownProxies/KnownIPNetworks " +
            "vacíos, ver CabecerasDeProxyDeBorde), así que activarla aquí permitiría a cualquiera dictar la IP " +
            "con la que se particiona el limitador de tasa del login. Si hace falta de verdad —una CDN delante " +
            "de Caddy—, hay que acotar KnownIPNetworks en el mismo incremento y actualizar este trinquete.");

        caddyfile.Should().NotContainEquivalentOf("client_ip_headers",
            "cambia de qué cabecera sale la IP del cliente, con el mismo efecto que trusted_proxies");
    }

    /// <summary>
    /// La compresión del borde (ver la cabecera del snippet <c>comprimir</c> en el
    /// Caddyfile): dos <c>encode</c>, uno por snippet y ninguno suelto. El de la
    /// aplicación (<c>comprimir</c>) no comprime las peticiones con <c>Range</c>, ni
    /// las cross-site o same-site (<c>Sec-Fetch-Site</c>), ni nada bajo
    /// <c>/cuenta</c> (BREACH: datos estables junto a la consulta reflejada); el de la
    /// web pública (<c>comprimir_publica</c>) solo excluye <c>Range</c>. Cada sitio
    /// importa el suyo en su propio nivel. Un <c>encode</c> suelto en otro bloque
    /// comprimiría los 206 parciales, cuyo <c>Content-Range</c> cuenta bytes sin
    /// comprimir, y sin las exclusiones de la aplicación.
    /// </summary>
    [Theory]
    [InlineData("{$DOMINIO} {", "comprimir")]
    [InlineData("staging.talveg.es {", "comprimir")]
    [InlineData("talveg.es {", "comprimir_publica")]
    public void El_sitio_comprime_con_el_snippet_que_le_corresponde_y_con_sus_exclusiones(
        string cabeceraDelSitio, string snippetDelSitio)
    {
        var lineas = LineasNormalizadas(File.ReadAllText(RutaDeDespliegue("Caddyfile")));

        var aplicacion = BloqueDeNivelSuperior(lineas, "(comprimir) {");
        DirectivasDelNivel(aplicacion).Should().Contain("encode @comprimible zstd gzip",
            "el encode del snippet tiene que ir condicionado por el matcher que excluye Range, /cuenta y lo cross-site");
        DirectivasDelNivel(SubBloque(aplicacion, "@comprimible {")).Should()
            .Contain("not header Range *", "un 206 comprimido deja de cuadrar con su Content-Range")
            .And.Contain("not path /cuenta /cuenta/*",
                "las pantallas de credenciales de /cuenta llevan secretos estables junto a la consulta reflejada (BREACH)")
            .And.Contain("not header Sec-Fetch-Site cross-site",
                "una navegación desde otro sitio lleva la cookie Lax y es la que mediría un atacante (BREACH)")
            .And.Contain("not header Sec-Fetch-Site same-site",
                "staging.talveg.es y talveg.es son del mismo sitio que la aplicación y también llevan la cookie Lax");

        var publica = BloqueDeNivelSuperior(lineas, "(comprimir_publica) {");
        DirectivasDelNivel(publica).Should().Contain("encode @comprimible_publica zstd gzip",
            "el encode de la web pública también va condicionado, al menos por Range");
        DirectivasDelNivel(SubBloque(publica, "@comprimible_publica {")).Should()
            .Contain("not header Range *", "un 206 comprimido deja de cuadrar con su Content-Range");

        lineas.Count(l => Regex.IsMatch(l, @"^encode( |$)", RegexOptions.IgnoreCase)).Should().Be(2,
            "solo los encode de los dos snippets (también sin argumentos o con tabulador): uno suelto en un sitio no llevaría las exclusiones");

        var importsDelSitio = DirectivasDelNivel(BloqueDeNivelSuperior(lineas, cabeceraDelSitio))
            .Where(EsImportDeCompresion).ToList();
        importsDelSitio.Should().Equal(new[] { $"import {snippetDelSitio}" },
            $"el sitio '{cabeceraDelSitio}' tiene que importar solo '{snippetDelSitio}' y en su propio nivel: dentro de " +
            "reverse_proxy o de un handle no vale (Caddy lo rechaza, o solo comprime esa rama), y un segundo snippet " +
            "volvería a comprimir lo que el de la aplicación excluye (BREACH)");

        lineas.Count(EsImportDeCompresion).Should().Be(3,
            "un import de compresión por sitio, en los tres que sirven contenido, y ninguno dentro de un subbloque " +
            "ni de otro snippet (cuenta cualquier import cuyo destino empiece por 'comprimir', con cualquier separador)");
    }

    /// <summary>
    /// El normalizador es lo que impide que un separador distinto del espacio
    /// simple evada las comparaciones (Caddy parte los tokens por cualquier
    /// espacio en blanco): todas estas grafías son el mismo
    /// <c>import comprimir_publica</c> para Caddy y tienen que serlo para el test.
    /// </summary>
    [Theory]
    [InlineData("import\tcomprimir_publica")]
    [InlineData("\timport\tcomprimir_publica\t")]
    [InlineData("import   comprimir_publica  ")]
    [InlineData("import \t comprimir_publica\r")]
    [InlineData("import comprimir_publica # y un comentario")]
    [InlineData("import comprimir_publica #sin espacio tras la almohadilla")]
    public void La_normalizacion_unifica_el_separador_y_descarta_comentarios(string linea)
    {
        LineasNormalizadas(linea).Should().Equal("import comprimir_publica");
        EsImportDeCompresion(LineasNormalizadas(linea).Single()).Should().BeTrue();
    }

    [Fact]
    public void La_normalizacion_descarta_lineas_vacias_y_de_comentario()
    {
        LineasNormalizadas("# solo comentario\n\n \t \n\t# otro\nencode\tgzip\r\n")
            .Should().Equal("encode gzip");
    }

    /// <summary>
    /// Este trinquete lee el Caddyfile línea a línea, y Caddy lo lee por tokens:
    /// lo que hace que un token no sea lo que parece en su línea (una barra
    /// invertida que une la línea siguiente, un heredoc, unas comillas que
    /// agrupan o abarcan líneas, una sustitución en tiempo de carga como
    /// <c>{$VAR:valor}</c> o <c>{args[0]}</c>) no se puede ver desde aquí. Esas
    /// construcciones están prohibidas en el Caddyfile, salvo las dos
    /// sustituciones de entorno que ya usa. Cada elemento devuelto describe una.
    /// </summary>
    private static List<string> ConstruccionesQueElAnalisisNoVe(string caddyfile)
    {
        var problemas = new List<string>();

        foreach (var cruda in caddyfile.Split('\n').Select(l => l.TrimEnd()))
            if (cruda.EndsWith('\\'))
                problemas.Add($"barra invertida al final de línea (también en un comentario): {cruda.Trim()}");

        if (Regex.IsMatch(caddyfile, @"\r(?!\n)|[\x00-\x08\x0B\x0C\x0E-\x1F]"))
            problemas.Add("un retorno de carro suelto o un carácter de control: Caddy los descarta dentro de un token y este test los toma por espacio");

        foreach (var linea in LineasNormalizadas(caddyfile))
        {
            if (linea.Contains("<<"))
                problemas.Add($"heredoc: {linea}");
            if (linea.Contains('\\'))
                problemas.Add($"barra invertida: {linea}");
            if (linea.Count(c => c == '"') % 2 != 0 || linea.Count(c => c == '`') % 2 != 0)
                problemas.Add($"comillas sin cerrar en la línea: {linea}");
            if (linea[0] is '"' or '`')
                problemas.Add($"directiva o matcher entrecomillado: {linea}");
            if (linea.Contains('#'))
                problemas.Add($"almohadilla pegada a un token (Caddy la lee como comentario, este test no): {linea}");
            foreach (var token in linea.Split(' '))
                if ((token.Contains('{') || token.Contains('}')) && token != "{" && token != "}"
                    && !Regex.IsMatch(token, SustitucionPermitida))
                    problemas.Add($"llave dentro de un token o sustitución no permitida ('{token}'): {linea}");
            if (Regex.IsMatch(linea, @"import|encode|comprimir|^not |^@", RegexOptions.IgnoreCase)
                && linea.IndexOfAny(['"', '`']) >= 0)
                problemas.Add($"comillas en una directiva de compresión o de matcher: {linea}");
        }
        return problemas;
    }

    [Fact]
    public void El_Caddyfile_no_usa_construcciones_que_el_analisis_por_lineas_no_ve()
    {
        ConstruccionesQueElAnalisisNoVe(File.ReadAllText(RutaDeDespliegue("Caddyfile"))).Should().BeEmpty(
            "Caddy lee tokens y este trinquete lee líneas: cualquiera de estas construcciones permitiría " +
            "importar un segundo compresor o vaciar @comprimible sin que las aserciones lo vean");
    }

    [Theory]
    [InlineData("import \\\n\tcomprimir_publica")]
    [InlineData("import {$NO_DEFINIDA:comprimir_publica}")]
    [InlineData("{$NO_DEFINIDA:encode} zstd gzip")]
    [InlineData("(z) {\n\timport {args[0]}\n}")]
    [InlineData("not path \"/cuenta /cuenta/*\"")]
    [InlineData("not header \"Sec-Fetch-Site cross-site\"")]
    [InlineData("import \"comprimir_publica\"")]
    [InlineData("import `comprimir_publica`")]
    [InlineData("not header X-Nada <<TXT")]
    [InlineData("not header X-Nada \"")]
    [InlineData("not path /cuenta /cuenta/* # \\")]
    [InlineData("# comentario con barra \\")]
    [InlineData("import a\\ b")]
    [InlineData("header X-Nada \"\n\tnot path /cuenta /cuenta/*\n\"")]
    [InlineData("\"encode\" gzip")]
    [InlineData("\"@comprimible\" {")]
    [InlineData("\"comprimir\" {")]
    [InlineData("import {env.X}")]
    [InlineData("import {file.X}")]
    [InlineData("not {\n\theader X-Nada }x\n}")]
    [InlineData("not header X-Zzz a{")]
    [InlineData("header X \"a\"# }")]
    [InlineData("en\rcode zstd gzip")]
    [InlineData("im\rport comprimir_publica")]
    [InlineData("encode\u0001 gzip")]
    public void Las_construcciones_que_el_analisis_por_lineas_no_ve_se_detectan(string caddyfile)
    {
        ConstruccionesQueElAnalisisNoVe(caddyfile).Should().NotBeEmpty();
    }

    /// <summary>
    /// Cada línea con cualquier espacio en blanco colapsado a un único espacio y
    /// recortada, sin el comentario final y sin las líneas vacías o solo de
    /// comentario. Todas las comparaciones de directivas de este fichero se hacen
    /// sobre esta forma y no sobre el texto crudo. Las comillas NO se quitan: dan
    /// rojo en <see cref="ConstruccionesQueElAnalisisNoVe"/>.
    /// </summary>
    private static string[] LineasNormalizadas(string caddyfile) =>
        caddyfile.Split('\n')
            .Select(l => Regex.Replace(l, @"(^|\s)#.*$", ""))
            .Select(l => Regex.Replace(l, @"\s+", " ").Trim())
            .Where(l => l.Length > 0)
            .ToArray();

    /// <summary>
    /// Un <c>import</c> que nombra <c>comprimir</c> en cualquier posición (también
    /// como argumento de otro snippet): sin distinguir mayúsculas (más estricto
    /// que Caddy, así que ante la duda da rojo) y con cualquier argumento de más,
    /// que tampoco lo deja pasar.
    /// </summary>
    private static bool EsImportDeCompresion(string directiva) =>
        Regex.IsMatch(directiva, @"^import .*comprimir", RegexOptions.IgnoreCase);

    /// <summary>
    /// Las únicas llaves dentro de un token que admite el Caddyfile: las dos
    /// variables de entorno que ya usa y los placeholders de petición y de error
    /// (<c>{uri}</c>, <c>{err.*}</c>). Cualquier otra, o una llave pegada a más
    /// texto, da rojo en <see cref="ConstruccionesQueElAnalisisNoVe"/>.
    /// </summary>
    private const string SustitucionPermitida =
        @"^[^{}]*\{(\$DOMINIO|\$ACME_EMAIL|uri|err\.status_code|err\.status_text)\}[^{}]*$";

    /// <summary>
    /// Caddy abre o cierra un bloque solo con un token que sea exactamente
    /// <c>{</c> o <c>}</c>; <c>}x</c> o <c>a{</c> son tokens normales. Se cuentan
    /// igual, y el resto de llaves está prohibido por
    /// <see cref="ConstruccionesQueElAnalisisNoVe"/>.
    /// </summary>
    private static int Llaves(string linea)
    {
        var fichas = linea.Split(' ');
        return fichas.Count(t => t == "{") - fichas.Count(t => t == "}");
    }

    /// <summary>
    /// Las directivas del primer nivel de un bloque (sin las de sus subbloques),
    /// ya normalizadas. La profundidad se cuenta por llaves, no por sangría: una
    /// línea mal sangrada dentro de <c>reverse_proxy</c> sigue estando dentro.
    /// </summary>
    private static List<string> DirectivasDelNivel(string[] bloque)
    {
        var directivas = new List<string>();
        var profundidad = 0;
        foreach (var linea in bloque)
        {
            if (profundidad == 0)
                directivas.Add(linea);
            profundidad += Llaves(linea);
        }
        return directivas;
    }

    /// <summary>
    /// El interior de un subbloque de primer nivel (p. ej. un matcher con nombre),
    /// desde su cabecera exacta hasta la llave que lo cierra.
    /// </summary>
    private static string[] SubBloque(string[] bloque, string cabecera)
    {
        var inicio = Array.FindIndex(bloque, l => l == cabecera);
        inicio.Should().BeGreaterThan(-1, $"sin encontrar '{cabecera}' este trinquete no mira nada");

        var profundidad = 0;
        for (var i = inicio; i < bloque.Length; i++)
        {
            profundidad += Llaves(bloque[i]);
            if (profundidad == 0)
                return bloque[(inicio + 1)..i];
        }
        throw new InvalidOperationException($"el subbloque '{cabecera}' no se cierra");
    }

    /// <summary>
    /// Las líneas normalizadas de un bloque de primer nivel del Caddyfile, desde su
    /// cabecera exacta (una sola, a profundidad 0) hasta la llave que lo cierra,
    /// contada por llaves y no por columna. Comparación exacta de línea:
    /// "talveg.es {" no debe casar con "staging.talveg.es {".
    /// </summary>
    private static string[] BloqueDeNivelSuperior(string[] lineas, string cabecera)
    {
        var cabeceras = new List<int>();
        var profundidad = 0;
        for (var i = 0; i < lineas.Length; i++)
        {
            if (profundidad == 0 && lineas[i] == cabecera)
                cabeceras.Add(i);
            profundidad += Llaves(lineas[i]);
        }
        cabeceras.Should().ContainSingle(
            $"sin encontrar '{cabecera}' este trinquete daría verde sin haber mirado nada, y dos bloques iguales no son un Caddyfile válido");

        var inicio = cabeceras[0];
        profundidad = 0;
        for (var i = inicio; i < lineas.Length; i++)
        {
            profundidad += Llaves(lineas[i]);
            if (profundidad == 0)
                return lineas[(inicio + 1)..i];
        }
        throw new InvalidOperationException($"el bloque '{cabecera}' no se cierra");
    }

    [Theory]
    // Las dos ranuras de cada entorno (P1-F2). La verde hereda la definición de
    // la azul con `extends`: un `ports:` en la azul lo publica también la verde y
    // lo caza el caso de la azul; uno añadido solo a la verde, el de la verde.
    [InlineData("docker-compose.produccion.yml", "caemanager-app-azul")]
    [InlineData("docker-compose.produccion.yml", "caemanager-app-verde")]
    [InlineData("docker-compose.staging.yml", "caemanager-staging-app-azul")]
    [InlineData("docker-compose.staging.yml", "caemanager-staging-app-verde")]
    public void La_aplicacion_no_publica_puertos_al_exterior(string compose, string contenedor)
    {
        var servicio = BloqueDelServicioApp(File.ReadAllText(RutaDeDespliegue(compose)), contenedor);

        servicio.Should().NotMatchRegex(@"(?m)^\s{4}ports:",
            $"publicar el puerto de {contenedor} da acceso directo a Kestrel saltándose Caddy, y desde ahí " +
            "cualquiera impone el X-Forwarded-For que quiera. El único servicio con superficie pública de " +
            "estos stacks es Caddy.");
    }

    /// <summary>
    /// Recorta el bloque YAML del servicio <c>app</c> por su <c>container_name</c>,
    /// que es único en toda la máquina, y no por el nombre de servicio "app",
    /// que existe en los dos proyectos Compose a la vez. Se corta en el
    /// siguiente servicio de primer nivel (dos espacios de sangría) para no
    /// arrastrar el <c>ports:</c> legítimo de <c>caddy</c> o de <c>seq</c>.
    /// </summary>
    private static string BloqueDelServicioApp(string compose, string contenedor)
    {
        var lineas = compose.Split('\n');

        // Comparación exacta sobre la línea recortada, no Contains: el nombre
        // de producción es prefijo de cualquier `caemanager-app-loquesea`, así
        // que con Contains un renombrado casaba igual y el trinquete seguía en
        // verde mirando un servicio que ya no es el que cree (comprobado por
        // mutación: `caemanager-app-renombrada` pasaba sin inmutarse).
        var inicio = Array.FindIndex(lineas, l => l.Trim() == $"container_name: {contenedor}");
        inicio.Should().BeGreaterThan(-1,
            $"sin encontrar '{contenedor}' este trinquete daría verde sin haber mirado nada: un servicio " +
            "renombrado tiene que ponerlo en rojo, no volverlo ciego");

        // Hacia atrás hasta la cabecera del servicio (dos espacios de sangría).
        var cabecera = inicio;
        while (cabecera > 0 && !Regex.IsMatch(lineas[cabecera], @"^  \S.*:\s*$"))
            cabecera--;

        var fin = cabecera + 1;
        while (fin < lineas.Length && !Regex.IsMatch(lineas[fin], @"^  \S.*:\s*$") && !Regex.IsMatch(lineas[fin], @"^\S"))
            fin++;

        return string.Join('\n', lineas[cabecera..fin]);
    }

    private static string RutaDeDespliegue(string fichero) =>
        Path.Combine(RaizDelRepositorio(), "deploy", "local", fichero);

    private static string RaizDelRepositorio()
    {
        var actual = new DirectoryInfo(AppContext.BaseDirectory);

        while (actual is not null && !File.Exists(Path.Combine(actual.FullName, "CaeManager.slnx")))
            actual = actual.Parent;

        if (actual is null)
            throw new InvalidOperationException(
                "No se encontró CaeManager.slnx subiendo desde " + AppContext.BaseDirectory +
                " — este test necesita el árbol fuente del repositorio, no solo los ensamblados compilados.");

        return actual.FullName;
    }
}
