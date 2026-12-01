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
    ///
    /// <para>
    /// El Caddyfile se lee como lo lee Caddy 2.11.4: variables de entorno sustituidas
    /// antes del lexer, tokens con el lexer de Caddy portado (<see cref="LexerCaddyfile"/>)
    /// y bloques con las reglas de llaves de parse.go (<see cref="ArbolCaddyfile"/>). Por
    /// eso dos grafías que Caddy lee igual dan el mismo resultado aquí, y no hace falta
    /// prohibir comillas, tabuladores, comentarios ni continuaciones de línea.
    /// </para>
    /// </summary>
    [Fact]
    public void Cada_sitio_comprime_con_el_snippet_que_le_corresponde_y_con_sus_exclusiones()
    {
        ComprobarLaCompresion(File.ReadAllText(RutaDeDespliegue("Caddyfile")));
    }

    /// <summary>Grafías que Caddy lee exactamente igual que el Caddyfile real: tienen que seguir en verde.</summary>
    [Theory]
    [InlineData("{$DOMINIO} {\n\timport comprimir\n", "{$DOMINIO} {\n\t\"import\"\t`comprimir` # comentario\n")]
    [InlineData("encode @comprimible zstd gzip", "encode @comprimible \\\n\t\tzstd gzip")]
    [InlineData("@comprimible {", "@comprimible \"{\"")]
    [InlineData("not header Range *\n\t\tnot path", "not header Range <<FIN\n\t\t*\n\t\tFIN\n\t\tnot path")]
    public void Una_grafia_que_Caddy_lee_igual_sigue_en_verde(string original, string equivalente)
    {
        ComprobarLaCompresion(Cambiar(File.ReadAllText(RutaDeDespliegue("Caddyfile")), original, equivalente));
    }

    /// <summary>
    /// Cambios que Caddy lee como compresión sin sus exclusiones y que una lectura por
    /// líneas no veía: el primero esconde el primer <c>@comprimible</c> en una cadena
    /// abierta por una comilla tras otra a mitad de token; el segundo, con una llave dentro
    /// de una cadena, saca de <c>@comprimible</c> una de sus condiciones. Los demás: una
    /// variable de entorno con valor por defecto, una continuación de línea y una
    /// condición entrecomillada como un solo argumento.
    /// </summary>
    [Theory]
    [InlineData("to contain \"not path /cuenta /cuenta/*\"",
        "(comprimir) {\n\t@comprimible {", "(comprimir) {\n\theader X-A\"b \"\n\t@comprimible {",
        "\t}\n\tencode @comprimible zstd gzip", "\t}\n\tz\" x\"y\n\t@comprimible {\n\t\tnot header Range *\n\t}\n\tencode @comprimible zstd gzip")]
    [InlineData("to contain \"not header Sec-Fetch-Site same-site\"",
        "\t\tnot header Sec-Fetch-Site same-site\n\t}", "\t\theader X-Nada \"a { b\"\n\t}\n\t@otro {\n\t\tnot header Sec-Fetch-Site same-site\n\t\theader X-Nada \"a } b\"\n\t}")]
    [InlineData("NO_DEFINIDA", "www.talveg.es {\n", "www.talveg.es {\n\t{$NO_DEFINIDA:encode} zstd gzip\n")]
    [InlineData("{$DOMINIO}", "{$DOMINIO} {\n\timport comprimir\n", "{$DOMINIO} {\n\timport comprimir\n\timport \\\n\t\tcomprimir_publica\n")]
    [InlineData("to contain \"not header Sec-Fetch-Site cross-site\"", "not header Sec-Fetch-Site cross-site", "not header \"Sec-Fetch-Site cross-site\"")]
    [InlineData("una llave seguida de 'header'", "\t@comprimible {\n\t\tnot header Range *\n", "\t@comprimible {\n\t\tnot {\n\t\t\theader X-Nada a\n\t\t} header X-Otro b\n\t\tnot header Range *\n")]
    [InlineData("una llave seguida de 'encode'", "\treverse_proxy {\n\t\timport /etc/caddy/ranuras/staging.caddy", "\troute {\n\t\theader X-Nada a\n\t} encode zstd gzip\n\treverse_proxy {\n\t\timport /etc/caddy/ranuras/staging.caddy")]
    [InlineData("request_header", "\treverse_proxy {\n\t\timport /etc/caddy/ranuras/staging.caddy", "\trequest_header -Sec-Fetch-Site\n\treverse_proxy {\n\t\timport /etc/caddy/ranuras/staging.caddy")]
    [InlineData("to contain \"encode @comprimible zstd gzip\"", "encode @comprimible zstd gzip", "encode @comprimible zstd gzip {\n\t\tminimum_length 1\n\t}")]
    [InlineData("parse.go, doImport", "(comprimir_publica) {\n", "(comprimir_publica) {\n\t{block} encode zstd gzip\n")]
    [InlineData("parse.go, doImport", "(comprimir_publica) {\n", "(comprimir_publica) {\n\t{args[:]} encode zstd gzip\n")]
    public void Una_compresion_sin_sus_exclusiones_se_detecta_la_escriba_como_la_escriba(string motivo, params string[] cambios)
    {
        var caddyfile = File.ReadAllText(RutaDeDespliegue("Caddyfile"));
        for (var i = 0; i < cambios.Length; i += 2)
            caddyfile = Cambiar(caddyfile, cambios[i], cambios[i + 1]);

        var comprobar = () => ComprobarLaCompresion(caddyfile);

        comprobar.Should().Throw<Exception>().WithMessage($"*{motivo}*");
    }

    private static void ComprobarLaCompresion(string caddyfile)
    {
        // Las dos variables del .env de producción se dejan como están: su valor no vive
        // en el repositorio. Cualquier otra, o una con valor por defecto que no se use,
        // podría ser cualquier texto para Caddy.
        var variables = new List<string>();
        var texto = LexerCaddyfile.SustituirVariablesDeEntorno(caddyfile, nombre =>
        {
            variables.Add(nombre);
            return "{$" + nombre + "}";
        });
        variables.Should().BeSubsetOf(["DOMINIO", "ACME_EMAIL"],
            "Caddy sustituye {$VAR} y {$VAR:por defecto} antes de leer los tokens, también en comentarios y comillas, " +
            "y este test no conoce su valor: '{$NO_DEFINIDA:encode}' sería un encode suelto");

        var bloques = ArbolCaddyfile.Leer(LexerCaddyfile.Tokenizar(texto));
        var segmentos = bloques.SelectMany(b => b.Cuerpo.Segmentos).SelectMany(s => s.ConDescendientes()).ToList();

        segmentos.Where(s => s.Tokens[0].Texto == "import").Should().OnlyContain(s => s.Tokens.Count == 2 && s.Bloques.Count == 0,
            "un import con argumentos o con bloque sustituye {args[…]} y {blocks.…} en el snippet, y este test no expande esa sustitución");
        segmentos.SelectMany(s => s.Tokens).Select(t => t.Texto)
            .Where(t => t.Contains("{args", StringComparison.Ordinal) || t.Contains("{block", StringComparison.Ordinal))
            .Should().BeEmpty("al importar un snippet sin argumentos ni bloque, Caddy borra los tokens {args[:]}, {block} y " +
                "{blocks.…} (parse.go, doImport): '{block} encode zstd gzip' sería un encode suelto que este test no cuenta");

        var aplicacion = Bloque(bloques, "(comprimir)");
        aplicacion.Segmentos.Select(Firma).Should().Contain("encode @comprimible zstd gzip",
            "el encode del snippet tiene que ir condicionado por el matcher que excluye Range, /cuenta y lo cross-site");
        Matcher(aplicacion, "@comprimible").Segmentos.Select(Firma).Should()
            .Contain("not header Range *", "un 206 comprimido deja de cuadrar con su Content-Range")
            .And.Contain("not path /cuenta /cuenta/*",
                "las pantallas de credenciales de /cuenta llevan secretos estables junto a la consulta reflejada (BREACH)")
            .And.Contain("not header Sec-Fetch-Site cross-site",
                "una navegación desde otro sitio lleva la cookie Lax y es la que mediría un atacante (BREACH)")
            .And.Contain("not header Sec-Fetch-Site same-site",
                "staging.talveg.es y talveg.es son del mismo sitio que la aplicación y también llevan la cookie Lax");

        var publica = Bloque(bloques, "(comprimir_publica)");
        publica.Segmentos.Select(Firma).Should().Contain("encode @comprimible_publica zstd gzip",
            "el encode de la web pública también va condicionado, al menos por Range");
        Matcher(publica, "@comprimible_publica").Segmentos.Select(Firma).Should()
            .Contain("not header Range *", "un 206 comprimido deja de cuadrar con su Content-Range");

        segmentos.Count(s => s.Tokens[0].Texto == "encode").Should().Be(2,
            "solo los encode de los dos snippets, a cualquier profundidad: uno suelto en un sitio no llevaría las exclusiones");

        foreach (var (sitio, snippet) in new[] { ("{$DOMINIO}", "comprimir"), ("staging.talveg.es", "comprimir"), ("talveg.es", "comprimir_publica") })
            Bloque(bloques, sitio).Segmentos.Where(EsImportDeCompresion).Select(Firma).Should().Equal(new[] { $"import {snippet}" },
                $"el sitio '{sitio}' tiene que importar solo '{snippet}' y en su propio nivel: dentro de reverse_proxy o de " +
                "un handle no vale (Caddy lo rechaza, o solo comprime esa rama), y un segundo snippet volvería a comprimir " +
                "lo que el de la aplicación excluye (BREACH)");

        segmentos.Count(EsImportDeCompresion).Should().Be(3,
            "un import de compresión por sitio, en los tres que sirven contenido, y ninguno dentro de un subbloque ni de otro snippet");

        // En el orden de directivas de Caddy, estas cambian la ruta o las cabeceras de la
        // petición antes de encode, y el matcher @comprimible las evalúa ya cambiadas: un
        // `request_header -Sec-Fetch-Site` o un `rewrite` fuera de /cuenta lo vaciarían sin
        // tocarlo. Se mira también dentro de los snippets que importan, a cualquier profundidad.
        string[] reescriben = ["request_header", "rewrite", "uri", "try_files", "forward_auth"];
        var snippets = bloques.Where(b => b.Claves is [['(', .., ')']]).ToDictionary(b => b.Claves[0][1..^1], b => b.Cuerpo);
        IEnumerable<SegmentoCaddyfile> ConSusImports(BloqueCaddyfile bloque, int profundidad) =>
            profundidad > 10 ? throw new InvalidOperationException("imports encadenados de más (Caddy rechaza los ciclos)")
            : bloque.Segmentos.SelectMany(s => s.ConDescendientes()).SelectMany(s =>
                s.Tokens[0].Texto == "import" && snippets.TryGetValue(s.Tokens[1].Texto, out var importado)
                    ? ConSusImports(importado, profundidad + 1).Prepend(s)
                    : [s]);
        new[] { "{$DOMINIO}", "staging.talveg.es" }.SelectMany(sitio => ConSusImports(Bloque(bloques, sitio), 0))
            .Where(s => reescriben.Contains(s.Tokens[0].Texto)).Select(Firma).Should().BeEmpty(
                "en los sitios de la aplicación nada puede reescribir la petición antes de que @comprimible la mire (BREACH)");
    }

    /// <summary>
    /// Un <c>import</c> que nombra <c>comprimir</c> en cualquier argumento, sin distinguir
    /// mayúsculas: más estricto que Caddy, así que ante la duda da rojo.
    /// </summary>
    private static bool EsImportDeCompresion(SegmentoCaddyfile segmento) =>
        segmento.Tokens[0].Texto == "import"
        && segmento.Tokens.Skip(1).Any(t => t.Texto.Contains("comprimir", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Los textos de los tokens de una directiva separados por un espacio. Un token con
    /// espacio, comillas o barra invertida, o vacío, se escribe entre comillas y escapado,
    /// para que <c>not header "Sec-Fetch-Site cross-site"</c> (un solo argumento para
    /// Caddy) no se confunda con <c>not header Sec-Fetch-Site cross-site</c>. Una
    /// directiva con bloque acaba en <c>{…}</c>: un <c>encode</c> con bloque (p. ej.
    /// <c>match</c>) ya no es el del snippet.
    /// </summary>
    private static string Firma(SegmentoCaddyfile segmento) =>
        string.Join(' ', segmento.Tokens.Select(t =>
            t.Texto.Length > 0 && !t.Texto.Any(c => char.IsWhiteSpace(c) || c is '"' or '\\')
                ? t.Texto
                : "\"" + t.Texto.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\""))
        + (segmento.Bloques.Count > 0 ? " {…}" : "");

    /// <summary>El cuerpo del único bloque de nivel superior con esas claves exactas.</summary>
    private static BloqueCaddyfile Bloque(List<BloqueSuperiorCaddyfile> bloques, string claves)
    {
        var encontrados = bloques.Where(b => string.Join(' ', b.Claves) == claves).ToList();
        encontrados.Should().ContainSingle(
            $"sin encontrar '{claves}' este trinquete daría verde sin haber mirado nada, y dos bloques iguales no son un Caddyfile válido");
        return encontrados[0].Cuerpo;
    }

    /// <summary>El bloque del único matcher con nombre <paramref name="nombre"/> del nivel dado.</summary>
    private static BloqueCaddyfile Matcher(BloqueCaddyfile bloque, string nombre)
    {
        var definiciones = bloque.Segmentos.Where(s => s.Tokens[0].Texto == nombre).ToList();
        definiciones.Should().ContainSingle($"'{nombre}' se define una sola vez: con dos, este test podría mirar la que Caddy no usa");
        definiciones[0].Should().Match<SegmentoCaddyfile>(s => s.Tokens.Count == 1 && s.Bloques.Count == 1,
            $"'{nombre}' se define con un bloque de condiciones");
        return definiciones[0].Bloques[0];
    }

    /// <summary>Sustituye la única aparición de <paramref name="original"/>, con los saltos de línea en LF.</summary>
    private static string Cambiar(string caddyfile, string original, string nuevo)
    {
        caddyfile = caddyfile.Replace("\r\n", "\n");
        caddyfile.Split(original).Should().HaveCount(2, $"el cambio tiene que tocar exactamente un sitio: '{original}'");
        return caddyfile.Replace(original, nuevo);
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
