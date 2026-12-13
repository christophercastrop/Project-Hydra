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
/// <b>Medido a mano el 2026-09-18</b> contra <c>caddy:2.11.4-alpine</c>, y desde
/// la subida a 2.11.7 en cada run de CI con la imagen y el digest que fije el
/// compose de producción (job <c>borde-caddy</c>, <c>deploy/caddy-borde.tests.sh</c>,
/// exigido por «Build, format y tests»). Este trinquete lee el texto; aquel mide
/// el comportamiento. Con el Caddyfile tal cual está, una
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
    /// LISTA CERRADA (normativa): las directivas, opciones globales, imports y bloques de
    /// nivel superior que el Caddyfile usa hoy, cada uno en el nivel donde se usa. Cualquier
    /// directiva nueva en el Caddyfile, o una existente en otro nivel, obliga a añadirla aquí
    /// en el mismo incremento, revisando antes si cambia la petición que ve <c>encode</c> o si
    /// comprime algo más. El trinquete no reimplementa Caddy: lo que no está en la lista da
    /// rojo, aunque Caddy lo leyera de forma inocua.
    ///
    /// <para>
    /// Por eso no están, y dan rojo en cualquier sitio: la opción global <c>order</c>,
    /// <c>invoke</c> y las rutas con nombre <c>&amp;(…)</c>, <c>route</c>, <c>handle_path</c>,
    /// <c>request_header</c>, <c>uri</c>, <c>try_files</c> y <c>forward_auth</c> (cambian la
    /// petición o el orden antes de <c>encode</c>), un <c>encode</c> fuera de los dos snippets
    /// y un <c>import</c> de fichero fuera de las dos ranuras de <c>reverse_proxy</c>. El único
    /// <c>rewrite</c> es el de la página 404 de la web pública. Clave: la etiqueta del bloque de
    /// nivel superior; valor: la ruta de cada directiva dentro de él, por su primer token (el
    /// <c>import</c>, con su argumento). Un snippet que no está en la lista solo puede estar
    /// vacío.
    /// </para>
    /// </summary>
    private static readonly Dictionary<string, string[]> ListaCerrada = new()
    {
        [OpcionesGlobales] = ["email"],
        ["(relevo_app)"] = ["lb_policy", "lb_policy › fallback", "lb_try_duration", "fail_duration", "max_fails", "stream_close_delay"],
        ["(comprimir)"] = ["@comprimible", "@comprimible › not", "encode"],
        ["(comprimir_publica)"] = ["@comprimible_publica", "@comprimible_publica › not", "encode"],
        ["{$DOMINIO}"] = ["import comprimir", "reverse_proxy", "reverse_proxy › import /etc/caddy/ranuras/produccion.caddy", "reverse_proxy › import relevo_app"],
        ["staging.talveg.es"] = ["import comprimir", "reverse_proxy", "reverse_proxy › import /etc/caddy/ranuras/staging.caddy", "reverse_proxy › import relevo_app"],
        ["(cabeceras_web_publica)"] = ["header", "header › Strict-Transport-Security", "header › X-Content-Type-Options",
            "header › Referrer-Policy", "header › X-Frame-Options", "header › Permissions-Policy", "header › -Server"],
        ["talveg.es"] = ["root", "import comprimir_publica", "import cabeceras_web_publica", "@no_estatico", "header",
            "@login_antiguo", "@ingles_antiguo", "redir", "handle", "handle › file_server", "file_server", "file_server › hide",
            "handle_errors", "handle_errors › import cabeceras_web_publica", "handle_errors › header", "handle_errors › rewrite",
            "handle_errors › file_server", "handle_errors › file_server › status", "handle_errors › respond"],
        ["www.talveg.es"] = ["import cabeceras_web_publica", "redir"],
    };

    /// <summary>Etiqueta del bloque de opciones globales (sin claves). Lleva llaves, así que ningún token puede imitarla.</summary>
    private const string OpcionesGlobales = "{opciones globales}";

    /// <summary>
    /// Los únicos tokens con llaves que no son una llave sola: las dos variables del .env de
    /// producción y los marcadores de la web pública. Caddy reinterpreta los demás: al
    /// importar un snippet, <c>\{</c> y <c>\}</c> pasan a ser llaves reales y
    /// <c>{args[…]}</c>, <c>{block}</c> y <c>{blocks.…}</c> se sustituyen o desaparecen
    /// (parse.go, doImport).
    /// </summary>
    private static readonly string[] TokensConLlaves =
        ["{$DOMINIO}", "{$ACME_EMAIL}", "{err.status_code} {err.status_text}", "{err.status_code}", "https://talveg.es{uri}"];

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
    /// Los tokens salen del lexer de Caddy portado (<see cref="LexerCaddyfile"/>) y los
    /// bloques, de las reglas de llaves de parse.go (<see cref="ArbolCaddyfile"/>): dos
    /// grafías que Caddy lee igual dan el mismo resultado. Lo demás de Caddy (variables de
    /// entorno, expansión de imports, marcadores) no se imita: se acota con
    /// <see cref="ListaCerrada"/> y <see cref="TokensConLlaves"/>.
    /// </para>
    /// </summary>
    [Fact]
    public void Cada_sitio_comprime_con_el_snippet_que_le_corresponde_y_con_sus_exclusiones()
    {
        ComprobarLaCompresion(File.ReadAllText(RutaDeDespliegue("Caddyfile")));
    }

    /// <summary>Grafías que Caddy lee exactamente igual que el Caddyfile real, y un snippet vacío sin usar: tienen que seguir en verde.</summary>
    [Theory]
    [InlineData("{$DOMINIO} {\n\timport comprimir\n", "{$DOMINIO} {\n\t\"import\"\t`comprimir` # comentario\n")]
    [InlineData("encode @comprimible zstd gzip", "encode @comprimible \\\n\t\tzstd gzip")]
    [InlineData("not header Range *\n\t\tnot path", "not header Range <<FIN\n\t\t*\n\t\tFIN\n\t\tnot path")]
    [InlineData("(relevo_app) {", "(vacio) { }\n\n(relevo_app) {")]
    public void Una_grafia_que_Caddy_lee_igual_sigue_en_verde(string original, string equivalente)
    {
        ComprobarLaCompresion(Cambiar(File.ReadAllText(RutaDeDespliegue("Caddyfile")), original, equivalente));
    }

    /// <summary>
    /// Cambios que Caddy lee como compresión sin sus exclusiones, o como algo que la lista
    /// cerrada no conoce. Cada uno da rojo por la aserción que nombra su primer argumento.
    /// </summary>
    [Theory]
    // Una comilla a mitad de token que abre una cadena multilínea y esconde el primer @comprimible.
    [InlineData("no es una llave sola",
        "(comprimir) {\n\t@comprimible {", "(comprimir) {\n\theader X-A\"b \"\n\t@comprimible {",
        "\t}\n\tencode @comprimible zstd gzip", "\t}\n\tz\" x\"y\n\t@comprimible {\n\t\tnot header Range *\n\t}\n\tencode @comprimible zstd gzip")]
    // Llaves dentro de cadenas que sacan de @comprimible una condición.
    [InlineData("no es una llave sola",
        "\t\tnot header Sec-Fetch-Site same-site\n\t}", "\t\theader X-Nada \"a { b\"\n\t}\n\t@otro {\n\t\tnot header Sec-Fetch-Site same-site\n\t\theader X-Nada \"a } b\"\n\t}")]
    // Una llave entrecomillada: hasta Caddy 2.11.4 abría el bloque de @comprimible igual que sin comillas; desde
    // 2.11.7 (#7875; sigue en la versión del compose) es un argumento literal y deja las condiciones fuera del matcher.
    [InlineData("no es una llave sola", "@comprimible {", "@comprimible \"{\"")]
    // Llaves escapadas: al importar el snippet, Caddy las convierte en llaves reales (ronda 2, hallazgo 1).
    [InlineData("no es una llave sola", "\t\tnot header Range *\n\t\tnot path", "\t\tnot header Range * \\}\n\t\tnot path")]
    [InlineData("no es una llave sola", "\t\tnot header Sec-Fetch-Site same-site\n", "\t\tnot header Sec-Fetch-Site same-site \\{\n")]
    // Marcadores de import que doImport borra sin argumentos ni bloque, dejando un encode suelto.
    [InlineData("no es una llave sola", "(comprimir_publica) {\n", "(comprimir_publica) {\n\t{block} encode zstd gzip\n")]
    [InlineData("no es una llave sola", "(comprimir_publica) {\n", "(comprimir_publica) {\n\t{args[:]} encode zstd gzip\n")]
    // Un import de fichero en el nivel de un sitio (ronda 2, hallazgo 2).
    [InlineData("{$DOMINIO} › import /etc/caddy/ranuras/extra.caddy",
        "{$DOMINIO} {\n\timport comprimir\n", "{$DOMINIO} {\n\timport comprimir\n\timport /etc/caddy/ranuras/extra.caddy\n")]
    // Una variable autorizada con valor por defecto, y una no autorizada (ronda 2, hallazgo 3).
    // El último, en un comentario: solo lo ve la regla de variables, porque Caddy sustituye antes del lexer.
    [InlineData("una variable con valor por defecto o desconocida", "www.talveg.es {\n", "www.talveg.es {\n\t{$ACME_EMAIL:encode} zstd gzip\n")]
    [InlineData("una variable con valor por defecto o desconocida", "www.talveg.es {\n", "www.talveg.es {\n\t{$NO_DEFINIDA}\n")]
    [InlineData("una variable con valor por defecto o desconocida", "www.talveg.es {\n", "www.talveg.es {\n\t# {$ACME_EMAIL:x}\n")]
    // order + invoke con una ruta con nombre, order + handle_path, y route (ronda 2, hallazgo 4).
    [InlineData("{opciones globales} › order",
        "\temail {$ACME_EMAIL}\n", "\temail {$ACME_EMAIL}\n\torder invoke before encode\n",
        "(relevo_app) {", "&(quitar) {\n\trequest_header -Sec-Fetch-Site\n}\n\n(relevo_app) {",
        "\treverse_proxy {\n\t\timport /etc/caddy/ranuras/staging.caddy", "\tinvoke quitar\n\treverse_proxy {\n\t\timport /etc/caddy/ranuras/staging.caddy")]
    [InlineData("staging.talveg.es › handle_path",
        "\temail {$ACME_EMAIL}\n", "\temail {$ACME_EMAIL}\n\torder handle_path before encode\n",
        "\treverse_proxy {\n\t\timport /etc/caddy/ranuras/staging.caddy", "\thandle_path /x/* {\n\t\treverse_proxy x:8080\n\t}\n\treverse_proxy {\n\t\timport /etc/caddy/ranuras/staging.caddy")]
    [InlineData("staging.talveg.es › route",
        "\treverse_proxy {\n\t\timport /etc/caddy/ranuras/staging.caddy", "\troute {\n\t\trequest_header -Sec-Fetch-Site\n\t}\n\treverse_proxy {\n\t\timport /etc/caddy/ranuras/staging.caddy")]
    // Una clave vacía en la dirección de un sitio (ronda 2, hallazgo 6).
    [InlineData("talveg.es \"\" › root", "\ntalveg.es {", "\ntalveg.es \"\" {")]
    // Unas claves que imitan una ruta admitida con el separador «›» (ronda 3).
    [InlineData("(comprimir) \"›\" encode", "(relevo_app) {", "(comprimir) › encode {\n}\n\n(relevo_app) {")]
    // Otras directivas y otros imports fuera de la lista.
    [InlineData("staging.talveg.es › request_header",
        "\treverse_proxy {\n\t\timport /etc/caddy/ranuras/staging.caddy", "\trequest_header -Sec-Fetch-Site\n\treverse_proxy {\n\t\timport /etc/caddy/ranuras/staging.caddy")]
    [InlineData("{$DOMINIO} › import comprimir_publica", "{$DOMINIO} {\n\timport comprimir\n", "{$DOMINIO} {\n\timport comprimir\n\timport \\\n\t\tcomprimir_publica\n")]
    [InlineData("(comprimir) › encode › minimum_length", "encode @comprimible zstd gzip", "encode @comprimible zstd gzip {\n\t\tminimum_length 1\n\t}")]
    // Una condición de @comprimible entrecomillada como un solo argumento.
    [InlineData("las cuatro condiciones de @comprimible", "not header Sec-Fetch-Site cross-site", "not header \"Sec-Fetch-Site cross-site\"")]
    // staging sin su import de compresión.
    [InlineData("el sitio 'staging.talveg.es' tiene que importar",
        "\timport comprimir\n\treverse_proxy {\n\t\timport /etc/caddy/ranuras/staging.caddy", "\treverse_proxy {\n\t\timport /etc/caddy/ranuras/staging.caddy")]
    // Una llave seguida de otro token en su línea, que parse.go y Dispenser.NextBlock agrupan distinto.
    [InlineData("una llave seguida de 'header'", "\t@comprimible {\n\t\tnot header Range *\n", "\t@comprimible {\n\t\tnot {\n\t\t\theader X-Nada a\n\t\t} header X-Otro b\n\t\tnot header Range *\n")]
    [InlineData("una llave seguida de 'encode'", "\treverse_proxy {\n\t\timport /etc/caddy/ranuras/staging.caddy", "\troute {\n\t\theader X-Nada a\n\t} encode zstd gzip\n\treverse_proxy {\n\t\timport /etc/caddy/ranuras/staging.caddy")]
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
        // Caddy sustituye {$VAR} y {$VAR:por defecto} en el texto crudo antes del lexer,
        // también en comentarios. Este test no conoce los valores: solo se admiten las dos
        // variables del .env de producción, sin valor por defecto.
        Regex.Matches(caddyfile, @"\{\$[^}]*\}?").Select(m => m.Value).Where(v => v is not ("{$DOMINIO}" or "{$ACME_EMAIL}"))
            .ToList().Should().BeEmpty("una variable con valor por defecto o desconocida puede ser cualquier texto para Caddy " +
                "('{$ACME_EMAIL:encode}' sería un encode suelto si falta la variable)");

        var tokens = LexerCaddyfile.Tokenizar(caddyfile);
        // Una llave sola cuenta como estructura solo sin comillas (Caddy 2.11.7, #7875): "{" entrecomillada es un
        // argumento con llaves como cualquier otro, y aquí da rojo.
        tokens.Where(t => !(t.Comillas == '\0' && t.Texto is "{" or "}")).Select(t => t.Texto)
            .Where(t => t.IndexOfAny(['{', '}']) >= 0 && !TokensConLlaves.Contains(t))
            .ToList().Should().BeEmpty("un token con llaves que no es una llave sola ni uno de TokensConLlaves es algo que Caddy " +
                "reinterpreta al importar el snippet (\\{, \\}, {args[…]}, {block}) y este test no imita");

        var bloques = ArbolCaddyfile.Leer(tokens);
        var admitidas = ListaCerrada.SelectMany(e => e.Value.Select(r => $"{e.Key} › {r}").Prepend(e.Key)).ToHashSet();
        // Unidas en un texto para que el mensaje las enseñe todas, no solo la primera.
        string.Join(" | ", bloques.SelectMany(RutasDe).Where(r => !admitidas.Contains(r))).Should().BeEmpty(
            "LISTA CERRADA: solo se admiten los bloques de nivel superior, las opciones globales, las directivas y los " +
            "imports que el Caddyfile usa hoy, en su nivel. Una directiva nueva obliga a revisarla y añadirla a ListaCerrada");

        var aplicacion = Bloque(bloques, "(comprimir)");
        aplicacion.Segmentos.Select(Firma).Should().Equal(["@comprimible {…}", "encode @comprimible zstd gzip"],
            "el encode del snippet tiene que ir condicionado por el matcher que excluye Range, /cuenta y lo cross-site");
        aplicacion.Segmentos[0].Bloques[0].Segmentos.Select(Firma).Should().Equal(
            ["not header Range *", "not path /cuenta /cuenta/*", "not header Sec-Fetch-Site cross-site", "not header Sec-Fetch-Site same-site"],
            "las cuatro condiciones de @comprimible: un 206 comprimido deja de cuadrar con su Content-Range; las pantallas " +
            "de /cuenta llevan secretos estables junto a la consulta reflejada; una navegación cross-site o same-site " +
            "lleva la cookie Lax y es la que mediría un atacante (BREACH)");

        var publica = Bloque(bloques, "(comprimir_publica)");
        publica.Segmentos.Select(Firma).Should().Equal(["@comprimible_publica {…}", "encode @comprimible_publica zstd gzip"],
            "el encode de la web pública también va condicionado, al menos por Range");
        publica.Segmentos[0].Bloques[0].Segmentos.Select(Firma).Should().Equal(["not header Range *"],
            "un 206 comprimido deja de cuadrar con su Content-Range");

        foreach (var (sitio, snippet) in new[] { ("{$DOMINIO}", "comprimir"), ("staging.talveg.es", "comprimir"), ("talveg.es", "comprimir_publica") })
            Bloque(bloques, sitio).Segmentos.Select(Firma).Where(f => f == $"import {snippet}").Should().ContainSingle(
                $"el sitio '{sitio}' tiene que importar '{snippet}' una vez y en su propio nivel");
    }

    /// <summary>
    /// La etiqueta de un bloque de nivel superior y la ruta de cada directiva dentro de él
    /// (ver <see cref="ListaCerrada"/>). Un snippet no aporta su etiqueta: uno sin directivas
    /// no aporta nada.
    /// </summary>
    private static IEnumerable<string> RutasDe(BloqueSuperiorCaddyfile bloque)
    {
        IEnumerable<string> Rutas(string prefijo, BloqueCaddyfile cuerpo) =>
            cuerpo.Segmentos.SelectMany(s =>
            {
                var ruta = $"{prefijo} › {(s.Tokens[0].Texto == "import" ? Firma(s) : Literal(s.Tokens[0].Texto))}";
                return s.Bloques.SelectMany(b => Rutas(ruta, b)).Prepend(ruta);
            });

        var etiqueta = Etiqueta(bloque);
        var rutas = Rutas(etiqueta, bloque.Cuerpo);
        return bloque.Claves is [['(', .., ')']] ? rutas : rutas.Prepend(etiqueta);
    }

    private static string Etiqueta(BloqueSuperiorCaddyfile bloque) =>
        bloque.Claves.Count == 0 ? OpcionesGlobales : string.Join(' ', bloque.Claves.Select(Literal));

    /// <summary>
    /// Los textos de los tokens de una directiva separados por un espacio. Un token con
    /// espacio, comillas o barra invertida, o vacío, se escribe entre comillas y escapado,
    /// para que <c>not header "Sec-Fetch-Site cross-site"</c> (un solo argumento para
    /// Caddy) no se confunda con <c>not header Sec-Fetch-Site cross-site</c>. Una
    /// directiva con bloque acaba en <c>{…}</c>.
    /// </summary>
    private static string Firma(SegmentoCaddyfile segmento) =>
        string.Join(' ', segmento.Tokens.Select(t => Literal(t.Texto))) + (segmento.Bloques.Count > 0 ? " {…}" : "");

    /// <summary>
    /// El texto de un token, entre comillas y escapado si está vacío o lleva espacio, comillas,
    /// barra invertida o el separador «›» de las rutas: así unas claves <c>X › d</c> no pueden
    /// imitar una ruta de <see cref="ListaCerrada"/>.
    /// </summary>
    private static string Literal(string texto) =>
        texto.Length > 0 && !texto.Any(c => char.IsWhiteSpace(c) || c is '"' or '\\' or '›')
            ? texto
            : "\"" + texto.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    /// <summary>El cuerpo del único bloque de nivel superior con esa etiqueta.</summary>
    private static BloqueCaddyfile Bloque(List<BloqueSuperiorCaddyfile> bloques, string etiqueta)
    {
        var encontrados = bloques.Where(b => Etiqueta(b) == etiqueta).ToList();
        encontrados.Should().ContainSingle(
            $"sin encontrar '{etiqueta}' este trinquete daría verde sin haber mirado nada, y dos bloques iguales no son un Caddyfile válido");
        return encontrados[0].Cuerpo;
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
