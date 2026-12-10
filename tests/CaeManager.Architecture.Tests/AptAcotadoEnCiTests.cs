using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Todo comando con apt de los workflows pasa por la acción compuesta
/// <c>.github/actions/apt-acotado</c>.
///
/// <para>
/// <b>Por qué.</b> Desde las 22:50 UTC del 2026-10-31, algunos runners no
/// alcanzaban el espejo de Azure y <c>apt-get update</c> se quedaba parado sin
/// escribir nada hasta que el techo del job lo cortaba, a los 60 o 75 minutos.
/// Un solo job colgado deja el
/// <c>merge_group</c> sin responder y la cola expulsa la PR con
/// <c>checks_timed_out</c>. <c>playwright install --with-deps</c> lanza el mismo
/// <c>apt-get</c> por dentro, así que también entra en la regla.
/// </para>
/// </summary>
public class AptAcotadoEnCiTests
{
    private const string UsoDeLaAccion = "uses: ./.github/actions/apt-acotado";

    private static readonly Regex UsaApt = new(
        @"\b(apt|apt-get|aptitude)\s+(-\S+\s+)*(update|upgrade|dist-upgrade|install)\b" +
        @"|--with-deps|\binstall-deps\b|\badd-apt-repository\b|\bdpkg\s+-i\b",
        RegexOptions.Compiled);

    private static readonly Regex InicioDePaso = new(@"^\s*- [a-z-]+:", RegexOptions.Compiled);

    [Fact]
    public void Ningun_comando_con_apt_de_los_workflows_queda_fuera_de_la_accion_acotada()
    {
        var workflows = Directory.EnumerateFiles(
            Path.Combine(RaizDelRepositorio(), ".github", "workflows"), "*.y*ml").ToList();
        workflows.Should().NotBeEmpty("el test tiene que estar mirando los workflows de verdad");

        var sinAcotar = new List<string>();
        var acotados = 0;

        foreach (var ruta in workflows)
        {
            var lineas = File.ReadAllLines(ruta);

            for (var i = 0; i < lineas.Length; i++)
            {
                if (lineas[i].TrimStart().StartsWith('#') || !UsaApt.IsMatch(lineas[i]))
                    continue;

                if (PasoDe(lineas, i).Any(linea => linea.Trim() == UsoDeLaAccion))
                    acotados++;
                else
                    sinAcotar.Add($"{Path.GetFileName(ruta)}:{i + 1}: {lineas[i].Trim()}");
            }
        }

        acotados.Should().BePositive("si no encuentra ningún comando con apt, el test no prueba nada");
        sinAcotar.Should().BeEmpty(
            "un apt sin límite puede colgar el job una hora y dejar la cola de fusión sin respuesta");
    }

    [Theory]
    [InlineData("timeout -k 15 \"$LIMITE\" bash", "cada intento tiene que tener límite")]
    [InlineData("timeout -k 5 120 dpkg --configure -a", "la limpieza tampoco puede colgar el paso")]
    [InlineData("curl -sS --max-time 10 --max-redirs 0", "el sondeo del espejo evita el cuelgue conocido")]
    [InlineData("Acquire::http::Timeout", "apt no debe esperar 120 s por conexión")]
    [InlineData("DPkg::Lock::Timeout", "el reintento debe esperar el cerrojo, no fallar")]
    [InlineData("elegir-espejo.sh", "sin Azure ni archive.ubuntu.com, apt tiene que pasar a un espejo de reserva")]
    public void La_accion_acota_de_verdad(string fragmento, string motivo)
    {
        var accion = File.ReadAllText(Path.Combine(
            RaizDelRepositorio(), ".github", "actions", "apt-acotado", "action.yml"));

        accion.Should().Contain(fragmento, motivo);
    }

    /// <summary>
    /// Desde el 2026-11-11 hay runners que no resuelven ningún nombre de ubuntu.com:
    /// la lista de reserva solo sirve si tiene espejos de otro dominio, si sondea con
    /// límite y si comprueba también el pocket de security que va a servir.
    /// </summary>
    [Fact]
    public void La_lista_de_espejos_tiene_reservas_fuera_de_ubuntu_com_y_sondea_security()
    {
        var guion = File.ReadAllText(Path.Combine(
            RaizDelRepositorio(), ".github", "actions", "apt-acotado", "elegir-espejo.sh"));

        var hosts = Regex.Matches(guion, @"^\s*https://([a-z0-9.-]+)/ubuntu/\s*$", RegexOptions.Multiline)
            .Select(m => m.Groups[1].Value)
            .ToList();

        hosts.Should().NotBeEmpty("el test tiene que estar leyendo la lista de candidatos de verdad");
        hosts[0].Should().Be("archive.ubuntu.com", "el archivo oficial va antes que cualquier reserva");
        hosts.Where(h => !h.EndsWith("ubuntu.com", StringComparison.Ordinal)).Should().NotBeEmpty(
            "si todos los candidatos son de ubuntu.com, un fallo de DNS de ese dominio los tumba a la vez");
        guion.Should().Contain("curl -sS --max-time 10", "una sonda sin límite reintroduce el cuelgue");
        guion.Should().Contain("-security/InRelease", "el espejo elegido sirve también el pocket de security");
    }

    /// <summary>
    /// Un espejo de reserva solo sirve los ficheros: la confianza la da la firma de cada
    /// InRelease con las claves de Ubuntu de la imagen. Nada del CI ni de la imagen puede
    /// desactivar esa verificación para que un espejo «funcione».
    /// </summary>
    [Fact]
    public void Ninguna_fuente_de_apt_desactiva_la_verificacion_de_firma()
    {
        var raiz = RaizDelRepositorio();
        var ficheros = Directory.EnumerateFiles(Path.Combine(raiz, ".github"), "*", SearchOption.AllDirectories)
            .Append(Path.Combine(raiz, "Dockerfile"))
            .ToList();
        var prohibido = new Regex(
            @"trusted\s*=\s*yes|Trusted:\s*yes|AllowInsecureRepositories|AllowDowngradeToInsecureRepositories|" +
            @"allow-unauthenticated|AllowUnauthenticated|allow-insecure|allow-weak|AllowWeak|--force-yes|" +
            @"Verify-Peer\W+false|Verify-Host\W+false|Check-Valid-Until\W+(false|no)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        var hallazgos = ficheros
            .SelectMany(ruta => File.ReadAllLines(ruta)
                .Select((linea, i) => (ruta, linea, i))
                .Where(x => !x.linea.TrimStart().StartsWith('#') && prohibido.IsMatch(x.linea)))
            .Select(x => $"{Path.GetRelativePath(raiz, x.ruta)}:{x.i + 1}: {x.linea.Trim()}")
            .ToList();

        ficheros.Should().Contain(f => f.EndsWith("elegir-espejo.sh", StringComparison.Ordinal),
            "el test tiene que estar mirando la acción de apt de verdad");
        hallazgos.Should().BeEmpty("apt verifica cada InRelease con las claves de Ubuntu, también en un espejo de reserva");
    }

    /// <summary>
    /// La imagen que se despliega usa las fuentes de su base: ESPEJO_UBUNTU va vacío por
    /// defecto y solo el job de imagen del CI lo rellena, a partir de su sonda o, si el primer
    /// build falla, en su segundo intento (#2432).
    /// </summary>
    [Fact]
    public void El_espejo_de_la_imagen_va_vacio_por_defecto_y_solo_lo_pasa_la_sonda_del_ci()
    {
        var raiz = RaizDelRepositorio();
        var dockerfile = LineasSinComentario(Path.Combine(raiz, "Dockerfile"));
        var ci = LineasSinComentario(Path.Combine(raiz, ".github", "workflows", "ci.yml"));
        var accion = LineasSinComentario(Path.Combine(raiz, ".github", "actions", "apt-acotado", "action.yml"));
        var despliegue = File.ReadAllText(Path.Combine(raiz, ".github", "workflows", "deploy.yml"));
        var nocturno = File.ReadAllText(Path.Combine(raiz, ".github", "workflows", "trivy-nocturno.yml"));

        dockerfile.Should().Contain("ARG ESPEJO_UBUNTU=",
            "sin valor por defecto vacío, la imagen de producción dejaría de usar archive.ubuntu.com");
        ci.Should().Contain("build-args: ${{ steps.espejo-ubuntu.outputs.build-args }}",
            "el job de imagen tiene que pasar el espejo que eligió su sonda");
        ci.Should().Contain(l => l.Contains("bash .github/actions/apt-acotado/elegir-espejo.sh", StringComparison.Ordinal),
            "la sonda de la imagen usa la misma lista de espejos que apt-acotado");
        accion.Should().Contain(l => l.Contains("bash \"$GITHUB_ACTION_PATH/elegir-espejo.sh\"", StringComparison.Ordinal),
            "apt-acotado tiene que invocar la sonda de espejos, no solo nombrarla en un comentario");
        // Decisión de la coordinadora (2026-11-11): la imagen de producción y la del
        // escaneo nocturno solo se construyen con las fuentes oficiales de la base; si el
        // DNS de ubuntu.com no vuelve, el despliegue espera.
        despliegue.Should().NotContain("ESPEJO_UBUNTU",
            "la imagen de producción solo se construye con las fuentes oficiales de su base");
        nocturno.Should().NotContain("ESPEJO_UBUNTU",
            "el escaneo nocturno construye la misma imagen que producción, con sus fuentes oficiales");
    }

    /// <summary>
    /// El job de imagen ya ha sondeado las fuentes http de la base cuando llama a la lista:
    /// sin <c>solo-reserva</c> le volvería archive.ubuntu.com, que el Dockerfile rechaza. El
    /// guion tiene que quitar de verdad ese candidato y no ignorar un argumento mal escrito.
    /// </summary>
    [Fact]
    public void El_job_de_imagen_pide_solo_reservas_y_el_guion_las_filtra()
    {
        var raiz = RaizDelRepositorio();
        var ci = LineasSinComentario(Path.Combine(raiz, ".github", "workflows", "ci.yml"));
        var guion = LineasSinComentario(Path.Combine(raiz, ".github", "actions", "apt-acotado", "elegir-espejo.sh"));

        ci.Should().Contain(
            l => l.Contains("elegir-espejo.sh", StringComparison.Ordinal) && l.Contains("solo-reserva", StringComparison.Ordinal),
            "el job de imagen solo puede recibir un espejo fuera de ubuntu.com");
        guion.Should().Contain("candidatos=(\"${candidatos[@]:1}\") ;;",
            "solo-reserva tiene que quitar archive.ubuntu.com de la lista");
        guion.Should().Contain(l => l.StartsWith("exit 2", StringComparison.Ordinal),
            "un segundo argumento desconocido tiene que fallar, no tratarse como la lista completa");
    }

    /// <summary>
    /// ESPEJO_UBUNTU se interpola en un programa de sed: solo puede llegar a él un valor
    /// que sea, entero, uno de los espejos de reserva de elegir-espejo.sh. Un <c>case</c>
    /// con patrones literales compara el valor completo, así que tampoco pasa uno
    /// multilínea; una expresión por líneas (grep -x) no bastaba. Tras el sed, cada
    /// URIs: tiene que ser exactamente el espejo y no puede perderse ningún Signed-By.
    /// </summary>
    [Fact]
    public void La_lista_blanca_del_Dockerfile_es_exactamente_la_de_reservas_y_va_antes_del_sed()
    {
        var raiz = RaizDelRepositorio();
        var guion = File.ReadAllText(Path.Combine(raiz, ".github", "actions", "apt-acotado", "elegir-espejo.sh"));
        var reservas = Regex.Matches(guion, @"^\s*(https://[a-z0-9.-]+/ubuntu/)\s*$", RegexOptions.Multiline)
            .Select(m => m.Groups[1].Value)
            .Skip(1)
            .ToList();
        var dockerfile = LineasSinComentario(Path.Combine(raiz, "Dockerfile"));

        var lineaDeAdmitidos = dockerfile.Single(l => l.StartsWith("https://", StringComparison.Ordinal) && l.Contains(") ;;", StringComparison.Ordinal));
        var admitidos = lineaDeAdmitidos[..lineaDeAdmitidos.IndexOf(')', StringComparison.Ordinal)].Split('|');

        reservas.Should().NotBeEmpty("el test tiene que estar leyendo la lista de candidatos de verdad");
        admitidos.Should().Equal(reservas, "la lista blanca del Dockerfile y la de elegir-espejo.sh no pueden divergir");
        admitidos.Should().OnlyContain(a => Regex.IsMatch(a, @"^https://[a-z0-9.-]+/ubuntu/$"),
            "sin comodines: cada patrón del case es un espejo literal");

        var indiceCase = dockerfile.FindIndex(l => l.StartsWith("case \"$ESPEJO_UBUNTU\" in", StringComparison.Ordinal));
        var indiceSed = dockerfile.FindIndex(l => l.Contains("${ESPEJO_UBUNTU}", StringComparison.Ordinal));
        indiceCase.Should().BeGreaterThan(-1, "el valor se filtra con un case de patrones literales");
        indiceCase.Should().BeLessThan(indiceSed, "el filtro va antes de interpolar el valor en sed");
        dockerfile.Should().Contain(l => l.StartsWith("*)", StringComparison.Ordinal) && l.Contains("exit 1", StringComparison.Ordinal),
            "un valor fuera de la lista blanca tiene que abortar el RUN, no seguir hasta el sed");
        dockerfile.Should().Contain(l => l.Contains("&& ! grep '^URIs:' /etc/apt/sources.list.d/ubuntu.sources | grep -vqxF \"URIs: $ESPEJO_UBUNTU\"", StringComparison.Ordinal),
            "cada URIs: tiene que quedar exactamente en el espejo");
        dockerfile.Should().Contain(l => l.Contains("= \"$firmas\" ]", StringComparison.Ordinal),
            "la reescritura no puede perder ningún Signed-By");
    }

    /// <summary>
    /// La acción corre sin errexit para conservar los reintentos: cada preparación de apt
    /// (configuración y fuentes) se comprueba a mano y, si falla, apt no llega a correr
    /// sin su configuración ni con fuentes a medias.
    /// </summary>
    [Fact]
    public void La_preparacion_de_apt_falla_cerrada()
    {
        var accion = LineasSinComentario(Path.Combine(
            RaizDelRepositorio(), ".github", "actions", "apt-acotado", "action.yml"));

        var indiceConfiguracion = accion.FindIndex(l => l.StartsWith("escribir_conf_apt || {", StringComparison.Ordinal));
        var indiceSondaAzure = accion.FindIndex(l => l.StartsWith("if ! responde_200 \"$sonda\"", StringComparison.Ordinal));
        indiceConfiguracion.Should().BeGreaterThan(-1,
            "sin la configuración inicial, apt esperaría 120 s por conexión y reintentaría descargas");
        indiceConfiguracion.Should().BeLessThan(indiceSondaAzure,
            "la configuración se escribe antes de cualquier camino que llegue a ejecutar apt");
        accion[indiceConfiguracion].Should().Contain("exit 1", "un fallo al escribir la configuración corta el paso");
        accion.Should().Contain("apuntar_fuentes_a \"$base\" || return 1",
            "un fallo al reescribir las fuentes no puede quedar oculto");
        accion.Should().Contain("! grep '^URIs:' \"$fuentes\" | grep -vqxF \"URIs: $1\" || return 1",
            "cada URIs: tiene que quedar exactamente en la base elegida; sin el ! la reserva fallaría siempre");
        accion.Should().Contain(l => l.Contains("= \"$firmas\" ] || return 1", StringComparison.Ordinal),
            "la reescritura no puede perder ningún Signed-By");
        accion.Where(l => l.Contains("usar_archivo_directo", StringComparison.Ordinal)).Should().BeEquivalentTo(
            ["usar_archivo_directo() {", "usar_archivo_directo && return 0"],
            "la preparación solo se llama desde preparar_o_fallar, que corta antes de ejecutar apt");
        accion.Count(l => l.Contains("preparar_o_fallar", StringComparison.Ordinal)).Should().BeGreaterThanOrEqualTo(3,
            "la definición, la salida de Azure y cada reintento pasan por la preparación comprobada");
    }

    /// <summary>
    /// actions/runner-images#15501 (2026-12-10): la imagen ubuntu26/20261207.23 arranca
    /// en algunos runners con <c>ubuntu.sources</c> vacío, y apt solo veía
    /// packages.microsoft.com. Antes de la sonda de Azure y de cualquier camino que
    /// ejecute apt, la acción llama a <c>fuentes-ubuntu.sh</c>, que pregunta a apt qué
    /// fuentes activas de origen Ubuntu ve y, si no ve ninguna, rehace las dos estrofas
    /// con el Signed-By del llavero de Ubuntu; falla cerrada si apt sigue sin ver el
    /// codename y su <c>-security</c>.
    ///
    /// <para>
    /// Este test lee el texto; el comportamiento (vacío, <c>Enabled: no</c>, terceros,
    /// duplicados y las mutaciones de <c>-security</c> y de origen) lo prueba
    /// <c>fuentes-ubuntu.tests.sh</c> con apt de verdad en el job de guiones del CI, y
    /// este test exige que ese job lo ejecute.
    /// </para>
    /// </summary>
    [Fact]
    public void Unas_fuentes_de_Ubuntu_vacias_se_rehacen_firmadas_antes_de_ejecutar_apt()
    {
        var raiz = RaizDelRepositorio();
        var carpeta = Path.Combine(raiz, ".github", "actions", "apt-acotado");
        var accion = LineasSinComentario(Path.Combine(carpeta, "action.yml"));
        var guion = LineasSinComentario(Path.Combine(carpeta, "fuentes-ubuntu.sh"));
        var pruebas = File.ReadAllText(Path.Combine(carpeta, "fuentes-ubuntu.tests.sh"));
        var ci = File.ReadAllLines(Path.Combine(raiz, ".github", "workflows", "ci.yml"));

        var indiceConfiguracion = accion.FindIndex(l => l.StartsWith("escribir_conf_apt || {", StringComparison.Ordinal));
        var indiceFuentes = accion.FindIndex(l => l == "bash \"$GITHUB_ACTION_PATH/fuentes-ubuntu.sh\" \"$VERSION_CODENAME\" \\");
        var indiceSondaAzure = accion.FindIndex(l => l.StartsWith("if ! responde_200 \"$sonda\"", StringComparison.Ordinal));

        indiceFuentes.Should().BeGreaterThan(indiceConfiguracion,
            "las fuentes se rehacen ya con la configuración acotada escrita");
        indiceFuentes.Should().BeLessThan(indiceSondaAzure,
            "las fuentes se rehacen antes de cualquier camino que llegue a ejecutar apt");
        accion[indiceFuentes + 1].Should().StartWith("|| {").And.Contain("exit 1", "sin fuentes de Ubuntu no se ejecuta apt");

        // Codex r1 y r2 (#449): «hay Ubuntu» lo decide apt (fuentes activas de cualquier
        // fichero), solo con origen Ubuntu (incluidos los espejos de reserva de la propia
        // acción) y con las dos suites; no cualquier línea deb ni cualquier URIs:.
        guion.Should().Contain("--format '$(TARGET_OF) $(IDENTIFIER) $(RELEASE) $(SITE)'",
            "la detección pregunta a apt qué índices descargaría, no lee un solo fichero");
        guion.Should().Contain("[[ \"$1\" =~ ^https?://(([a-z0-9-]+\\.)*archive|security)\\.ubuntu\\.com/ubuntu/?$ ]] && return 0",
            "solo un origen de archive o security.ubuntu.com cuenta como Ubuntu");
        guion.Should().Contain("[ \"$1\" = \"mirror+file:${espejos}\" ] && return 0",
            "el mirror+file de la imagen cuenta como Ubuntu");
        guion.Should().Contain(l => l.Contains("\"$dir/elegir-espejo.sh\"", StringComparison.Ordinal),
            "los espejos de reserva que pone la propia acción cuentan como Ubuntu");
        guion.Should().Contain("sirve \"$todos\" \"$codename\" && sirve \"$todos\" \"${codename}-security\" && exit 0",
            "solo si apt ya ve las dos suites desde Ubuntu no se escribe nada");
        guion.Should().Contain("otros=\"$(indices -o \"Dir::Etc::sourceparts=${aparte}/\")\" || fallar \"apt-get indextargets no pudo leer las demás fuentes.\"",
            "lo que ya sirven otros ficheros no se vuelve a escribir");

        guion.Should().Contain("llavero=\"${LLAVERO_UBUNTU:-/usr/share/keyrings/ubuntu-archive-keyring.gpg}\"",
            "las fuentes rehechas usan el llavero de Ubuntu de la imagen");
        guion.Count(l => l.Contains("\"Signed-By: ${llavero}\"", StringComparison.Ordinal)).Should().Be(2,
            "cada una de las dos estrofas, la principal y la de security, lleva su firma");
        guion.Should().Contain(l => l.Contains("\"Suites: ${codename}-security\"", StringComparison.Ordinal),
            "la estrofa de security sirve el pocket de security");
        guion.Should().Contain(l => l.StartsWith("[ -s \"$llavero\" ] || fallar", StringComparison.Ordinal),
            "sin el llavero no se escriben unas fuentes que apt no podría verificar");
        guion.Should().Contain("sirve \"$todos\" \"$codename\" && sirve \"$todos\" \"${codename}-security\" \\",
            "tras rehacerlas, apt tiene que ver el codename y su security desde un origen Ubuntu");

        // Con Ubuntu entero en otro fichero no hay nada que reescribir en ubuntu.sources:
        // la acción sigue con esas fuentes en vez de abortar (Codex r2).
        accion.Should().Contain("if ! grep -q '^URIs:' \"$fuentes\" 2>/dev/null; then",
            "apuntar_fuentes_a no aborta cuando Ubuntu se sirve desde otro fichero");

        pruebas.Should().Contain("mutación -security→-updates", "el test de comportamiento cubre el cambio de pocket");
        pruebas.Should().Contain("mutación terceros-como-Ubuntu", "el test de comportamiento cubre la confusión de origen");
        pruebas.Should().Contain("apuntar_fuentes_a", "el test de comportamiento ejecuta también la reescritura de la acción");
        ci.Should().Contain(l => l.Trim() == "run: bash .github/actions/apt-acotado/fuentes-ubuntu.tests.sh",
            "el CI ejecuta el test de comportamiento con apt de verdad");
    }

    /// <summary>
    /// Codex r2 (#2168): <c>curl -f</c> sin <c>-L</c> da por buena una respuesta 3xx, así
    /// que se podía elegir un espejo cuyos InRelease no se habían alcanzado. Cada sonda
    /// (la de Azure en la acción, la lista de espejos y la del job de imagen) exige un
    /// 200 final y no sigue redirecciones.
    ///
    /// <para>
    /// Este test lee el texto de los guiones; no ejecuta bash ni simula respuestas HTTP.
    /// </para>
    /// </summary>
    [Fact]
    public void Las_sondas_de_apt_exigen_un_200_final_sin_seguir_redirecciones()
    {
        var raiz = RaizDelRepositorio();
        var lineasCi = File.ReadAllLines(Path.Combine(raiz, ".github", "workflows", "ci.yml"));
        var indicePasoImagen = Array.FindIndex(lineasCi, l => l.Trim() == "id: espejo-ubuntu");
        indicePasoImagen.Should().BeGreaterThan(-1, "el test tiene que encontrar el paso de la sonda de la imagen");

        var fuentes = new Dictionary<string, List<string>>
        {
            ["action.yml"] = LineasSinComentario(Path.Combine(raiz, ".github", "actions", "apt-acotado", "action.yml")),
            ["elegir-espejo.sh"] = LineasSinComentario(Path.Combine(raiz, ".github", "actions", "apt-acotado", "elegir-espejo.sh")),
            ["ci.yml (espejo-ubuntu)"] = PasoDe(lineasCi, indicePasoImagen)
                .Select(l => l.Trim())
                .Where(l => !l.StartsWith('#'))
                .ToList(),
        };
        var siguePorRedireccion = new Regex(@"(^|\s)(--location(-trusted)?|-[A-Za-z]*L[A-Za-z]*)(\s|$)", RegexOptions.Compiled);

        // El cuerpo entero de la sonda, línea a línea: el 200 exacto (no «!= 200»), el
        // código de salida de curl (un 200 cortado o colgado a mitad no vale) y sin -L.
        string[] sonda =
        [
            "responde_200() {",
            "local codigo",
            "codigo=\"$(curl -sS --max-time 10 --max-redirs 0 -o /dev/null -w '%{http_code}' \"$1\")\" || return 1",
            "[ \"$codigo\" = \"200\" ]",
            "}",
        ];
        var llamadasMinimas = new Dictionary<string, int>
        {
            ["action.yml"] = 1,
            ["elegir-espejo.sh"] = 2,
            ["ci.yml (espejo-ubuntu)"] = 2,
        };

        foreach (var (nombre, lineas) in fuentes)
        {
            var curls = lineas.Where(l => Regex.IsMatch(l, @"\bcurl\s")).ToList();

            curls.Should().NotBeEmpty($"{nombre}: el test tiene que estar mirando la sonda de verdad");
            IndiceDeSecuencia(lineas, sonda).Should().BeGreaterThan(-1,
                $"{nombre}: la sonda exige un 200 final, sin redirección y con la descarga completa");
            curls.Should().OnlyContain(l => l == sonda[2],
                $"{nombre}: ninguna otra llamada a curl puede decidir la sonda por su cuenta");
            curls.Should().NotContain(l => siguePorRedireccion.IsMatch(l),
                $"{nombre}: la sonda no sigue redirecciones: el 200 tiene que darlo el propio espejo");
            lineas.Count(l => Regex.IsMatch(l, @"\bresponde_200\s+""")).Should().BeGreaterThanOrEqualTo(llamadasMinimas[nombre],
                $"{nombre}: cada InRelease sondeado pasa por responde_200");
        }
    }

    /// <summary>
    /// Codex r3 (#2168): el CVE-2026-109518 (ver el Dockerfile) deja colar un paquete no
    /// verificado en un reintento de descarga, sea desde un espejo de terceros o desde un
    /// atacante en la ruta de una fuente HTTP. Decidir los reintentos leyendo las fuentes
    /// admitía HTTP y no veía todas las fuentes de apt, así que ningún apt del CI ni de la
    /// imagen reintenta: toda asignación de <c>Acquire::Retries</c> (o
    /// <c>APT::Acquire::Retries</c>) que no sea comentario vale 0, no hay ningún
    /// <c>Retries</c> suelto (la sintaxis de bloque de apt, que este test no sabría leer) y
    /// apt-acotado comprueba con apt-config el valor de <c>Acquire::Retries</c> que apt lee
    /// de verdad, evaluando su salida en vez de compararla como texto.
    ///
    /// <para>
    /// Lee el texto de todo <c>.github</c> y de los Dockerfile de la raíz; no ejecuta apt ni
    /// mira la configuración que traiga la imagen del runner (eso lo comprueba la acción
    /// con apt-config en cada job).
    /// </para>
    /// </summary>
    [Fact]
    public void Ningun_apt_del_ci_ni_de_la_imagen_reintenta_descargas()
    {
        var raiz = RaizDelRepositorio();
        var rutas = Directory.EnumerateFiles(Path.Combine(raiz, ".github"), "*", SearchOption.AllDirectories)
            .Concat(Directory.EnumerateFiles(raiz, "Dockerfile*", SearchOption.TopDirectoryOnly))
            .ToList();
        var lineas = rutas
            .SelectMany(r => LineasSinComentario(r).Select(l => (fichero: Path.GetRelativePath(raiz, r), linea: l)))
            .ToList();
        // Toda aparición de Acquire::Retries tiene que ser una asignación que este test sepa
        // leer (con = o con espacio, con o sin comillas y con o sin :: final); la única
        // excepción es la línea exacta de la consulta con apt-config, fijada más abajo.
        const string consultaAptConfig =
            "eval \"$(apt-config shell R Acquire::Retries)\" && [ \"$R\" = 0 ] && return 0";
        var aparicion = new Regex(@"Acquire::Retries", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        var asignacion = new Regex(@"\GAcquire::Retries(::)?(\s*=\s*|\s+)\\?[""']?(?<valor>[^""'\\\s;]*)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        var suelto = new Regex(@"(?<![-\w:])Retries\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        var asignaciones = lineas
            .Where(x => x.linea != consultaAptConfig)
            .SelectMany(x => aparicion.Matches(x.linea).Select(m => asignacion.Match(x.linea, m.Index)).Select(a =>
                (x.fichero, x.linea, valor: a.Success ? a.Groups["valor"].Value : "<no es una asignación legible>")))
            .ToList();

        asignaciones.Count(x => x.fichero.EndsWith("action.yml", StringComparison.Ordinal)).Should().BeGreaterThanOrEqualTo(2,
            "el test tiene que estar mirando Acquire::Retries y APT::Acquire::Retries de apt-acotado");
        asignaciones.Count(x => x.fichero == "Dockerfile").Should().BeGreaterThanOrEqualTo(2,
            "el test tiene que estar mirando el update y el install de la imagen");
        asignaciones.Should().OnlyContain(x => x.valor == "0",
            "ningún apt del CI ni de la imagen puede reintentar descargas (CVE-2026-109518)");
        lineas.Should().NotContain(x => suelto.IsMatch(x.linea),
            "un Retries fuera de Acquire::Retries (sintaxis de bloque de apt) escaparía a este test");

        var accion = LineasSinComentario(Path.Combine(raiz, ".github", "actions", "apt-acotado", "action.yml"));
        IndiceDeSecuencia(accion,
        [
            "printf '%s\\n' \\",
            "'Acquire::Retries \"0\";' \\",
            "'APT::Acquire::Retries \"0\";' \\",
        ]).Should().BeGreaterThan(-1, "apt-acotado escribe 0 literal en las dos claves, sin variable que otro camino pueda subir");
        // Run 43080277576: comparar el texto de `apt-config shell` con «R='0'» y otra clave
        // hizo fallar apt-acotado en todos los jobs. Se fija la forma que no depende del
        // entrecomillado: eval en una variable local y comparación del valor.
        IndiceDeSecuencia(accion,
        [
            "comprobar_reintentos_efectivos() {",
            "local R=",
            consultaAptConfig,
            "echo \"::error::apt-config da R=«${R}» en lugar de 0. Claves de reintentos que ve apt y ficheros que las fijan:\"",
            "apt-config dump | grep -iF '::retries'",
            "sudo grep -rinF '::retries' /etc/apt/apt.conf /etc/apt/apt.conf.d",
            "echo \"APT_CONFIG=${APT_CONFIG-}\"",
            "return 1",
            "}",
        ]).Should().BeGreaterThan(-1,
            "la comprobación evalúa la salida de apt-config en una variable local, compara el valor y, si no es 0, falla");
        // Run 43083162162: con el fichero en 99-ci-apt-acotado, apt leía Acquire::Retries "1"
        // fijado por la imagen en un fichero que se carga después. El fichero propio ordena el
        // último de apt.conf.d y el 0 se repite al final de /etc/apt/apt.conf, que apt lee
        // después de apt.conf.d.
        IndiceDeSecuencia(accion,
        [
            "| sudo tee /etc/apt/apt.conf.d/zz-99-ci-apt-acotado > /dev/null \\",
            "&& printf '%s\\n' 'Acquire::Retries \"0\";' | sudo tee -a /etc/apt/apt.conf > /dev/null \\",
            "&& comprobar_reintentos_efectivos",
        ]).Should().BeGreaterThan(-1,
            "la configuración propia se carga la última y la comprobación corre después de escribirla");
        accion.Should().NotContain(l => l.Contains("/etc/apt/apt.conf.d/99-", StringComparison.Ordinal),
            "un fichero 99-… pierde frente a otros 99… de la imagen");
        accion.Should().Contain("&& comprobar_reintentos_efectivos",
            "la acción comprueba, después de escribir el fichero, que el valor que apt lee de verdad es 0");
        accion.Should().NotContain(l => l.Contains("apt-config shell", StringComparison.Ordinal) && l.Contains("='0'", StringComparison.Ordinal),
            "comparar el texto de apt-config shell con un entrecomillado concreto ya rompió el CI");
        accion.Should().NotContain(l => l.Contains("reintentos_segun_fuentes", StringComparison.Ordinal)
                || l.Contains("fijar_reintentos", StringComparison.Ordinal),
            "ya no hay decisión de reintentos por fuentes que mantener");
    }

    /// <summary>
    /// Codex r3 (#2168): contar las llamadas a <c>responde_200</c> no basta; con <c>||</c>
    /// en vez de <c>&amp;&amp;</c> se elegiría un espejo (o se daría por buena la base) sin
    /// que su <c>-security</c> responda. En elegir-espejo.sh y en la sonda del job de la
    /// imagen, la del pocket principal y la de security van unidas con <c>&amp;&amp;</c>
    /// en la misma condición y ninguna llamada usa <c>||</c>.
    ///
    /// <para>
    /// Lee el texto de los guiones; no ejecuta bash.
    /// </para>
    /// </summary>
    [Fact]
    public void Las_dos_sondas_de_cada_archivo_se_exigen_a_la_vez()
    {
        var raiz = RaizDelRepositorio();
        var lineasCi = File.ReadAllLines(Path.Combine(raiz, ".github", "workflows", "ci.yml"));
        var indicePasoImagen = Array.FindIndex(lineasCi, l => l.Trim() == "id: espejo-ubuntu");
        indicePasoImagen.Should().BeGreaterThan(-1, "el test tiene que encontrar el paso de la sonda de la imagen");

        var fuentes = new Dictionary<string, (List<string> lineas, string principal, string seguridad)>
        {
            ["elegir-espejo.sh"] = (
                LineasSinComentario(Path.Combine(raiz, ".github", "actions", "apt-acotado", "elegir-espejo.sh")),
                "if responde_200 \"${base}dists/${codename}/InRelease\" \\",
                "&& responde_200 \"${base}dists/${codename}-security/InRelease\"; then"),
            ["ci.yml (espejo-ubuntu)"] = (
                PasoDe(lineasCi, indicePasoImagen).Select(l => l.Trim()).Where(l => !l.StartsWith('#')).ToList(),
                "if responde_200 \"http://archive.ubuntu.com/ubuntu/dists/${codename}/InRelease\" \\",
                "&& responde_200 \"http://security.ubuntu.com/ubuntu/dists/${codename}-security/InRelease\"; then"),
        };

        foreach (var (nombre, (lineas, principal, seguridad)) in fuentes)
        {
            var llamadas = lineas.Where(l => Regex.IsMatch(l, @"\bresponde_200\s+""")).ToList();

            IndiceDeSecuencia(lineas, [principal, seguridad]).Should().BeGreaterThan(-1,
                $"{nombre}: la sonda del pocket principal y la de security van unidas con && en la misma condición");
            llamadas.Should().BeEquivalentTo([principal, seguridad],
                $"{nombre}: no hay otra sonda que decida por su cuenta");
            llamadas.Should().NotContain(l => l.Contains("||", StringComparison.Ordinal),
                $"{nombre}: con || bastaría una de las dos sondas");
        }
    }

    private const string SiFallaElPrimerIntento = "if: steps.construir-imagen.outcome == 'failure'";

    private const string GuardaDeLosDosIntentos =
        "if: steps.construir-imagen.outcome == 'failure' && steps.construir-imagen-reintento.outcome != 'success'";

    /// <summary>
    /// #2432 (run 45144846147): la sonda del job de imagen vio responder archive y security,
    /// y minutos después apt perdió la conexión con los dos dentro del build. Con
    /// Acquire::Retries=0 en el Dockerfile, el corte tumbaba el job. El build del CI tiene un
    /// segundo intento, uno solo, con un espejo de reserva fuera de ubuntu.com pedido con
    /// <c>solo-reserva</c> (la lista blanca del Dockerfile rechaza archive.ubuntu.com), y una
    /// guarda que falla el job si fallan los dos, antes de cualquier paso que use la imagen.
    ///
    /// <para>
    /// Lee el texto de ci.yml; no ejecuta el workflow.
    /// </para>
    /// </summary>
    [Fact]
    public void El_build_de_la_imagen_del_ci_reintenta_una_vez_con_el_espejo_de_reserva()
    {
        var lineas = File.ReadAllLines(Path.Combine(RaizDelRepositorio(), ".github", "workflows", "ci.yml"));

        var primero = PasoPorLinea(lineas, "id: construir-imagen");
        var reserva = PasoPorLinea(lineas, "id: espejo-reserva");
        var segundo = PasoPorLinea(lineas, "id: construir-imagen-reintento");
        var guarda = PasoPorLinea(lineas, GuardaDeLosDosIntentos);
        var assets = PasoPorLinea(lineas, "- name: Comprobar los assets de Blazor en la imagen");

        new[] { primero.indice, reserva.indice, segundo.indice, guarda.indice, assets.indice }
            .Should().BeInAscendingOrder("primer intento, espejo de reserva, segundo intento y guarda van antes de usar la imagen");

        primero.paso.Should().Contain("continue-on-error: true", "el primer intento no puede cortar el job");
        primero.paso.Should().Contain("build-args: ${{ steps.espejo-ubuntu.outputs.build-args }}",
            "el primer intento usa lo que eligió la sonda");
        primero.paso.Should().NotContain(l => l.StartsWith("if:", StringComparison.Ordinal),
            "el primer intento corre siempre");

        reserva.paso.Should().Contain(SiFallaElPrimerIntento, "solo se busca otro espejo si el primer intento falló");
        reserva.paso.Should().Contain(
            l => l.Contains("bash .github/actions/apt-acotado/elegir-espejo.sh \"$CODENAME\" solo-reserva", StringComparison.Ordinal),
            "el segundo intento solo puede recibir un espejo de fuera de ubuntu.com");
        reserva.paso.Should().Contain("CODENAME: ${{ steps.espejo-ubuntu.outputs.codename }}",
            "el codename llega por env desde la sonda, no interpolado en el guion");

        segundo.paso.Should().Contain(SiFallaElPrimerIntento, "el segundo intento solo corre si el primero falló");
        segundo.paso.Should().Contain("build-args: ${{ steps.espejo-reserva.outputs.build-args }}",
            "el segundo intento usa el espejo de reserva");
        foreach (var igual in new[] { "context: .", "file: Dockerfile", "push: false", "load: true", "tags: caemanager:ci" })
            segundo.paso.Should().Contain(igual, "el segundo intento construye la misma imagen que el primero");
        segundo.paso.Should().Contain(primero.paso.Single(l => l.StartsWith("uses: docker/build-push-action@", StringComparison.Ordinal)),
            "los dos intentos usan la misma acción fijada por hash");

        guarda.paso.Should().Contain("exit 1", "si fallan los dos intentos, el job falla");
        guarda.paso.Should().NotContain(l => l.StartsWith("continue-on-error", StringComparison.Ordinal),
            "la guarda tiene que poder fallar el job");

        lineas.Count(l => l.Trim().StartsWith("uses: docker/build-push-action@", StringComparison.Ordinal))
            .Should().Be(2, "hay un solo reintento: dos intentos en total");
    }

    /// <summary>
    /// #2432: la imagen de producción también reintenta el build una vez, tras 30 s, pero con
    /// el mismo comando y las mismas fuentes oficiales de la base: deploy.yml no pasa
    /// ESPEJO_UBUNTU (decisión del 2026-11-11). El reintento es un bucle de dos vueltas dentro
    /// del mismo paso, así el comando y sus etiquetas existen una sola vez (los cuenta
    /// deploy/volver-atras.tests.sh). Si fallan los dos intentos el paso falla; exportar,
    /// firmar y publicar van después, sin condición propia, y una sola vez.
    ///
    /// <para>
    /// Lee el texto de deploy.yml; no ejecuta el workflow.
    /// </para>
    /// </summary>
    [Fact]
    public void La_imagen_de_produccion_reintenta_el_build_una_vez_con_las_mismas_fuentes_oficiales()
    {
        var ruta = Path.Combine(RaizDelRepositorio(), ".github", "workflows", "deploy.yml");
        var lineas = File.ReadAllLines(ruta);

        var build = PasoPorLinea(lineas, "- name: Construir la imagen");
        var exportar = PasoPorLinea(lineas, "- name: Exportar la imagen y escribir el manifiesto");
        var firmar = PasoPorLinea(lineas, "- name: Firmar el manifiesto");

        new[] { build.indice, exportar.indice, firmar.indice }
            .Should().BeInAscendingOrder("el build, con su reintento, va antes de exportar y firmar la imagen");

        File.ReadAllText(ruta).Should().NotContain("ESPEJO_UBUNTU",
            "la imagen de producción solo se construye con las fuentes oficiales de su base, también al reintentar");

        var guion = GuionDe(build.paso);
        IndiceDeSecuencia(guion,
        [
            "set -euo pipefail",
            "MIGRACIONES_EF=\"$(bash deploy/listar-migraciones-ef.sh .)\"",
            "for intento in 1 2; do",
            "if docker build \\",
            "--build-arg \"REVISION=$SHA_DESPLEGADO\" \\",
            "--label \"org.opencontainers.image.revision=$SHA_DESPLEGADO\" \\",
            "--label \"es.talveg.despliegue=caemanager\" \\",
            "--label \"es.talveg.migraciones-ef=$MIGRACIONES_EF\" \\",
            "-t \"caemanager:$SHA_DESPLEGADO\" .; then",
            "exit 0",
            "fi",
            "if [ \"$intento\" = 2 ]; then",
        ]).Should().Be(0, "dos vueltas como mucho, y la que construye bien termina el paso");
        IndiceDeSecuencia(guion,
        [
            "exit 1",
            "fi",
        ]).Should().BeGreaterThan(-1, "si falla el segundo intento, el paso falla y no se exporta nada");
        guion.TakeLast(2).Should().Equal(["sleep 30", "done"], "entre los dos intentos se espera a que pase el corte transitorio");
        guion.Count(l => l.Contains("docker build", StringComparison.Ordinal))
            .Should().Be(1, "un solo comando de build: el reintento no puede divergir del primer intento");
        guion.Count(l => l.Contains("--build-arg", StringComparison.Ordinal))
            .Should().Be(1, "el único build-arg es la revisión");

        build.paso.Should().NotContain(l => l.StartsWith("continue-on-error", StringComparison.Ordinal),
            "si fallan los dos intentos, el job tiene que fallar");
        exportar.paso.Should().NotContain(l => l.StartsWith("if:", StringComparison.Ordinal),
            "se exporta una sola vez, tras el build, la imagen del intento que terminó bien");
        lineas.Count(l => l.TrimStart().StartsWith("- name: Construir la imagen", StringComparison.Ordinal))
            .Should().Be(1, "no hay un segundo paso de build: el reintento va dentro del mismo paso");
    }

    /// <summary>
    /// #2432: el job que construye y firma la imagen de producción tiene un tope de al menos
    /// 60 min, y el paso «Construir la imagen» no declara uno propio más corto. Con 30, un
    /// build lento desde las fuentes oficiales de Ubuntu (146 paquetes, unos 100 en 22 min)
    /// se cancelaba a mitad, sin terminar y sin llegar al segundo intento de su bucle.
    ///
    /// <para>
    /// Lee el texto de deploy.yml; no ejecuta el workflow.
    /// </para>
    /// </summary>
    [Fact]
    public void El_job_de_la_imagen_de_produccion_deja_terminar_un_build_lento()
    {
        var lineas = File.ReadAllLines(Path.Combine(RaizDelRepositorio(), ".github", "workflows", "deploy.yml"));

        PasoPorLinea(lineas, "- name: Construir la imagen").paso
            .Should().NotContain(l => l.StartsWith("timeout-minutes", StringComparison.Ordinal),
                "un tope propio del paso volvería a cortar el build antes que el del job");
        var inicioDeJob = new Regex(@"^  [A-Za-z0-9_-]+:\s*$");

        var inicio = Array.FindIndex(lineas, l => l == "  imagen:");
        inicio.Should().BeGreaterThan(-1, "el test tiene que encontrar el job «imagen»");
        var fin = Array.FindIndex(lineas, inicio + 1, inicioDeJob.IsMatch);
        var job = lineas[(inicio + 1)..(fin < 0 ? lineas.Length : fin)];

        job.Should().ContainSingle(l => l == "    name: Construir y firmar la imagen",
            "el job «imagen» es el que construye y firma la imagen");

        var topes = job
            .Select(l => Regex.Match(l, @"^    timeout-minutes:\s*(\d+)\s*$"))
            .Where(m => m.Success)
            .Select(m => int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture))
            .ToList();
        topes.Should().ContainSingle("el job declara un solo tope propio");
        topes[0].Should().BeGreaterThanOrEqualTo(60,
            "con 30 min un build lento desde las fuentes oficiales se cancela a mitad");
    }

    private static (int indice, List<string> paso) PasoPorLinea(string[] lineas, string linea)
    {
        var indices = Enumerable.Range(0, lineas.Length).Where(i => lineas[i].Trim() == linea).ToList();
        indices.Should().ContainSingle($"el test tiene que encontrar una sola vez «{linea}»");

        return (indices[0], PasoDe(lineas, indices[0]).Select(l => l.Trim()).Where(l => !l.StartsWith('#')).ToList());
    }

    private static List<string> GuionDe(List<string> paso) =>
        paso.SkipWhile(l => l != "run: |").Skip(1).Where(l => l.Length > 0).ToList();


    private static int IndiceDeSecuencia(List<string> lineas, string[] secuencia)
    {
        for (var i = 0; i + secuencia.Length <= lineas.Count; i++)
        {
            if (lineas.Skip(i).Take(secuencia.Length).SequenceEqual(secuencia, StringComparer.Ordinal))
                return i;
        }

        return -1;
    }

    private static List<string> LineasSinComentario(string ruta) =>
        File.ReadAllLines(ruta)
            .Select(l => l.Trim())
            .Where(l => !l.StartsWith('#'))
            .ToList();

    private static IEnumerable<string> PasoDe(string[] lineas, int indice)
    {
        var inicio = indice;
        while (inicio > 0 && !InicioDePaso.IsMatch(lineas[inicio]))
            inicio--;

        var fin = indice + 1;
        while (fin < lineas.Length && !InicioDePaso.IsMatch(lineas[fin]))
            fin++;

        return lineas[inicio..fin];
    }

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
