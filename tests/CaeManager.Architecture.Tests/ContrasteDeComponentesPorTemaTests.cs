using System.Text.RegularExpressions;
using FluentAssertions;
using static CaeManager.Architecture.Tests.ContrasteCss;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Salvaguarda de contraste de los componentes del sistema de diseño y de las
/// copias de su botón primario, en los dos temas. Es la ampliación que pidió el
/// seguimiento de #1037 y #1040: cada arreglo de contraste de esas dos PRs
/// encontró OTRO par con el mismo patrón al buscar en el árbol (el botón
/// flotante de avisos, y después el botón primario y sus ~20 copias), porque
/// los trinquetes anteriores miraban los pares que cada incremento ya conocía.
///
/// <para>
/// <b>Defecto de partida (medido 2026-10-02 en el árbol y en el navegador).</b>
/// <c>.boton-primario</c> pintaba letra blanca fija (<c>--color-neutral-0</c>)
/// sobre <c>--color-primary-500</c>, que el tema oscuro remapea a #5ca2f4:
/// 2,65:1; y su hover usaba <c>--color-primary-600</c> (remapeado a #bdd9ff):
/// 1,44:1. Lo copiaban Account, Reconnect, Asistente IA, el enlace de conectar
/// Microsoft, los chips activos, el día de hoy del calendario y el enlace de
/// saltar al contenido. La caja del editor de plantillas, sobre la página
/// blanca del PDF, quedaba en 1,18:1.
/// </para>
///
/// <para>
/// <b>Qué mide.</b> Tres cosas, cada una con su fallo propio:
/// </para>
/// <list type="number">
/// <item><see cref="Los_pares_de_la_lista_cumplen_su_minimo_en_el_tema"/>: la lista
/// EXPLÍCITA de pares (botones de todas las variantes en reposo y hover, badges,
/// chips, enlaces sobre superficie, copias del primario, caja de papel). Lee del
/// <c>.css</c> real el <c>background</c> y el <c>color</c>, resuelve los
/// <c>var()</c> con el bloque del tema por delante de <c>:root</c> y exige &gt;= 4,5:1.</item>
/// <item><see cref="Toda_variante_visual_de_los_componentes_del_sistema_esta_cubierta"/>:
/// toda clase <c>.boton-*</c>, <c>.badge-*</c> o <c>.chip-*</c> que declare color o fondo
/// tiene que estar en la lista. Una variante nueva sin cubrir hace fallar el test.</item>
/// <item><see cref="El_barrido_del_arbol_solo_encuentra_la_deuda_declarada"/>: barre TODAS
/// las hojas y exige que ninguna regla que declare fondo y letra resolubles baje de
/// 4,5:1 en un tema, salvo la deuda declarada abajo; esa lista, además, falla si una
/// entrada ya no incumple (se retira) o ya no existe. Es lo que habría cazado las
/// copias del primario sin que nadie las conociera.</item>
/// </list>
///
/// <para>
/// <b>Deuda declarada, no cerrada: rellenos de color semántico con letra blanca.</b>
/// <c>--color-danger-500</c> (#ef4444, banda de error del framework y límite de error de
/// Blazor) da 3,76:1 con blanco en los DOS temas (también en claro). Arreglarlo exige otro
/// color de fondo (o letra oscura), y eso cambia el tema claro: es decisión de producto
/// (sistema de diseño). Mientras tanto cada entrada de <c>DeudaConocida</c> lleva un mínimo
/// rebajado a su valor de hoy para que no empeore, y el test de deuda falla en cuanto cumpla AA.
/// (Los toasts salieron de esta deuda el 2026-10-17: fondo inverso <c>--color-toast-fondo</c>.
/// El botón destructivo y el de descartar trabajo del modal de reconexión salieron después:
/// fondo <c>--color-destructivo-fondo</c> #dc2626, 4,83:1 con blanco, y #b91c1c en hover.)
/// </para>
///
/// <para>
/// <b>Límites declarados.</b> Solo entiende <c>#rrggbb</c>, <c>var()</c> y
/// <c>color-mix(in srgb, C N%, transparent)</c>; un <c>rgba()</c>, <c>inherit</c> o
/// <c>oklch()</c> hace que el barrido omita esa regla (no puede medirla) y que la lista
/// explícita falle con mensaje. No mide opacidades (<c>opacity</c> sobre el texto),
/// imágenes ni degradados, salvo uno: el <c>background</c> con una capa de degradado de dos
/// paradas iguales (<c>linear-gradient(var(--t), var(--t)), var(--s)</c>), que es el tinte
/// opaco sobre un color de fondo y lo resuelve <c>ResolverFondoMedible</c>; ni el texto que hereda su color de un contexto. El barrido
/// une una regla con estado (<c>:hover</c>, <c>:active</c>, <c>:focus</c>) a la base del
/// MISMO fichero y mismo selector, no a una regla de otro fichero ni a una con
/// combinadores distintos. Y «sistema» no es un tercer caso: con
/// <c>prefers-color-scheme</c> desactivado resuelve a los valores de <c>:root</c>.
/// </para>
/// </summary>
public class ContrasteDeComponentesPorTemaTests
{
    private const double UmbralAa = 4.5;
    private const string Papel = "#ffffff";

    /// <param name="Minimo">4,5 salvo deuda declarada; ver el resumen de la clase.</param>
    /// <param name="FondoSiFalta">Fondo contra el que se mide cuando la regla no declara uno propio (texto sobre superficie).</param>
    /// <param name="Detras">Color sobre el que se compone un fondo translúcido (la página blanca del PDF).</param>
    private sealed record Par(
        string Nombre,
        string Fichero,
        string[] Selectores,
        double Minimo = UmbralAa,
        string? FondoSiFalta = null,
        string? Detras = null);

    private const string Boton = "Components/DesignSystem/Boton.razor.css";
    private const string Badge = "Components/DesignSystem/Badge.razor.css";
    private const string ListPage = "wwwroot/css/list-page.css";
    private const string Toast = "Components/DesignSystem/AnfitrionToasts.razor.css";
    private const string Select = "Components/DesignSystem/CampoSelectAvanzado.razor.css";
    private const string Espera = "Components/DesignSystem/BotonConEspera.razor.css";

    private static readonly Par[] Pares =
    [
        // ---- Botones del sistema, todas las variantes, en reposo y bajo el puntero ----
        new("Botón primario", Boton, [".boton-primario"]),
        new("Botón primario, hover", Boton, [".boton-primario", ".boton-primario:not(:disabled):hover"]),
        new("Botón secundario", Boton, [".boton-secundario"]),
        new("Botón secundario, hover", Boton, [".boton-secundario", ".boton-secundario:not(:disabled):hover"]),
        new("Botón fantasma", Boton, [".boton-fantasma"]),
        new("Botón fantasma, hover", Boton, [".boton-fantasma", ".boton-fantasma:not(:disabled):hover"]),
        new("Botón destructivo", Boton, [".boton-destructivo"]),
        new("Botón destructivo, hover", Boton, [".boton-destructivo", ".boton-destructivo:not(:disabled):hover"]),
        new("Botón 360", "Components/DesignSystem/Boton360.razor.css", [".boton-360"]),
        new("Botón 360, hover", "Components/DesignSystem/Boton360.razor.css", [".boton-360", ".boton-360:hover"]),

        // ---- Botón con espera (ficha 11): los estados con color propio. El relleno usa los colores de hover de cada variante, ya medidos arriba ----
        new("Botón con espera, aviso (colgada)", Espera, [".boton-espera ::deep .boton-espera-colgada"]),
        new("Botón con espera, aviso, hover", Espera,
            [".boton-espera ::deep .boton-espera-colgada", ".boton-espera ::deep .boton-espera-colgada:not(:disabled):hover"]),
        new("Botón con espera, hecha", Espera, [".boton-espera ::deep .boton-espera-hecha"]),
        new("Mensaje de la espera", Espera, [".boton-espera-mensaje"], FondoSiFalta: "var(--color-surface)"),
        new("Mensaje de la espera colgada", Espera, [".boton-espera[data-estado=\"colgada\"] .boton-espera-mensaje"],
            FondoSiFalta: "var(--color-surface)"),
        new("Cancelar de la espera", Espera, [".boton-espera-cancelar"], FondoSiFalta: "var(--color-surface)"),

        // ---- Toasts: fondo inverso y único (--color-toast-fondo / -texto, un par por tema) para todos los tonos.
        // Desde la revisión de Design de 2026-10-17 (§N) ya no hay deuda: antes éxito 2,28:1, aviso 2,15:1 y error 3,76:1. ----
        new("Toast (texto sobre el fondo inverso, todos los tonos)", Toast, [".toast"]),
        new("Acción del toast («Deshacer»)", Toast, [".toast .toast-accion"], FondoSiFalta: "var(--color-toast-fondo)"),

        // Toast con enlace («Panel Formulario TALVEG»): superficie elevada, no el fondo inverso.
        new("Toast con enlace (texto)", Toast, [".toast-enlace"], FondoSiFalta: "var(--color-elevated)"),
        new("Toast con enlace (detalle atenuado)", Toast, [".toast-enlace-detalle"], FondoSiFalta: "var(--color-elevated)"),
        new("Toast con enlace (llamada «Ver ficha»)", Toast, [".toast-enlace-llamada"], FondoSiFalta: "var(--color-elevated)"),

        // ---- Badges ----
        new("Badge neutro", Badge, [".badge-neutro"]),
        new("Badge éxito", Badge, [".badge-exito"]),
        new("Badge advertencia", Badge, [".badge-advertencia"]),
        new("Badge peligro", Badge, [".badge-peligro"]),
        new("Badge tolerancia (En tolerancia)", Badge, [".badge-tolerancia"]),
        new("Badge info", Badge, [".badge-info"]),

        // ---- Estado como texto suelto en una fila: el peor fondo es la fila bajo el puntero ----
        new("Vigencia sin confirmar sobre la fila bajo el puntero", ListPage, [".celda-documento-vigencia-sin-confirmar"],
            FondoSiFalta: "var(--color-fila-hover)"),
        new("Indicador de plataforma en tolerancia", ListPage, [".indicador-talveg[data-estado=\"Tolerancia\"]"]),

        // ---- Chips ----
        new("Chip de filtro activo", ListPage, [".chip-filtro"]),
        new("Quitar del chip de filtro", ListPage, [".chip-filtro-quitar"], FondoSiFalta: "var(--color-surface-hover)"),
        new("Quitar del chip de filtro, hover", ListPage, [".chip-filtro-quitar", ".chip-filtro-quitar:hover"],
            FondoSiFalta: "var(--color-surface-hover)"),

        // ---- Listados (rediseño fase 1): filas tintadas por estado, pastilla activa, cabecera ----
        // La fila con problema es UNA regla (tabla, acordeón, cabecera de grupo y fichas 360) que termina en
        // .fila-degradado-*: el tono plano es el peor caso; el degradado solo lo aclara hacia --color-surface.
        new("Fila con problema, peligro (vencido, bloqueo o crítico)", ListPage, [".fila-degradado-peligro"]),
        new("Fila con problema, aviso (urgente)", ListPage, [".fila-degradado-aviso"]),
        new("Pastilla de filtro aplicada", "Components/DesignSystem/MenuAcciones.razor.css", [".menu-acciones-disparador-activa"]),
        new("Conmutador de selección múltiple activo", ListPage, [".cabecera-listado-icono-activo"]),
        new("Contador junto al título del listado", ListPage, [".cabecera-listado-contador"]),
        new("Cabecera de grupo del listado", ListPage, [".grupo-lista-cabecera"]),
        new("Contador de la cabecera de grupo", ListPage, [".grupo-lista-contador"], FondoSiFalta: "var(--color-surface)"),
        new("Resumen por estado de la cabecera de grupo", ListPage, [".grupo-lista-resumen"], FondoSiFalta: "var(--color-surface)"),
        // Contador de un grupo destacado (pastilla con fondo propio): sin tinte y con cada tinte de
        // grupo. El tinte solo cambia la letra (.grupo-lista.fila-tintada-* .grupo-lista-contador, que
        // gana por última declaración); el fondo es el de la pastilla, que es opaco.
        new("Contador de grupo destacado", ListPage, [".grupo-lista-contador", ".grupo-lista-destacado .grupo-lista-contador"]),
        new("Contador de grupo destacado con tinte de peligro", ListPage,
            [".grupo-lista-contador", ".grupo-lista-destacado .grupo-lista-contador", ".grupo-lista.fila-tintada-peligro .grupo-lista-contador"]),
        new("Contador de grupo destacado con tinte de aviso", ListPage,
            [".grupo-lista-contador", ".grupo-lista-destacado .grupo-lista-contador", ".grupo-lista.fila-tintada-aviso .grupo-lista-contador"]),

        // ---- Enlaces ----
        new("Enlace sobre superficie", "wwwroot/css/base.css", ["a"], FondoSiFalta: "var(--color-surface)"),
        new("Enlace sobre el fondo de página", "wwwroot/css/base.css", ["a"], FondoSiFalta: "var(--color-bg)"),

        // ---- Otros botones con hoja propia (las copias del primario se retiraron: ya usan <Boton>) ----
        new("Cerrar sesión de Pendiente de rol", "Components/Account/Pages/PendienteDeRol.razor.css",
            [".pendiente-rol-cerrar-sesion"]),
        new("Cerrar sesión de Pendiente de rol, hover", "Components/Account/Pages/PendienteDeRol.razor.css",
            [".pendiente-rol-cerrar-sesion", ".pendiente-rol-cerrar-sesion:hover"]),
        new("Círculo de paso completado", "Components/DesignSystem/IndicadorPasos.razor.css",
            [".indicador-pasos-completado .indicador-pasos-circulo"]),
        new("Saltar al contenido", "Components/Layout/MainLayout.razor.css", [".saltar-al-contenido"]),
        // Insignia «Próximamente»: texto atenuado sobre fondo transparente; va sobre la superficie (tarjeta) o la página (pestañas).
        new("Insignia «Próximamente» sobre superficie", "Components/DesignSystem/InsigniaProximamente.razor.css",
            [".insignia-proximamente"], FondoSiFalta: "var(--color-surface)"),
        new("Insignia «Próximamente» sobre el fondo de página", "Components/DesignSystem/InsigniaProximamente.razor.css",
            [".insignia-proximamente"], FondoSiFalta: "var(--color-bg)"),
        new("Contador de la campana de avisos", "Features/Notificaciones/CampanaAvisos.razor.css", [".campana-contador"]),
        new("Chip de vistas de demostración y vocabulario", "Components/Layout/PanelDesplegableCabecera.razor.css", [".vistas-chip"]),
        new("Aviso de la banda: sesión de soporte y fin de acceso", "Components/Layout/MainLayout.razor.css",
            [".cabecera-bandas ::deep [data-aviso-sistema][data-tono='soporte']"]),
        new("Aviso de la banda: solo consulta", "Components/Layout/MainLayout.razor.css",
            [".cabecera-bandas ::deep [data-aviso-sistema][data-tono='info']"]),
        new("Reconectar", "Components/Layout/ReconnectModal.razor.css", ["#components-reconnect-modal button"]),
        new("Reconectar, hover", "Components/Layout/ReconnectModal.razor.css",
            ["#components-reconnect-modal button", "#components-reconnect-modal button:hover"]),
        new("Reconectar, activo", "Components/Layout/ReconnectModal.razor.css",
            ["#components-reconnect-modal button", "#components-reconnect-modal button:active"]),
        new("Reconectar, descartar trabajo", "Components/Layout/ReconnectModal.razor.css",
            ["#components-reconnect-modal button", "#components-reconnect-modal #components-reconnect-rejected-button"]),
        new("Reconectar, descartar trabajo, hover", "Components/Layout/ReconnectModal.razor.css",
            ["#components-reconnect-modal button", "#components-reconnect-modal #components-reconnect-rejected-button",
                "#components-reconnect-modal #components-reconnect-rejected-button:hover"]),
        new("Mensaje del usuario (Asistente IA)", "Features/AsistenteIa/AsistenteIa.razor.css",
            [".asistente-mensaje-usuario"]),
        new("Enviar (Asistente IA)", "Features/AsistenteIa/AsistenteIa.razor.css", [".asistente-boton-enviar"]),
        new("Botón flotante del Asistente IA", "Features/AsistenteIa/BotonAsistenteIa.razor.css",
            [".boton-asistente-ia"]),
        new("Confirmar plan del Asistente IA", "Features/AsistenteIa/PlanAsistente.razor.css", [".plan-confirmar"]),
        new("Chip activo de la Bandeja", "Features/Bandeja/Pages/Bandeja.razor.css", [".bandeja-chip-activo"]),
        new("Chip activo de Mi trabajo", "Features/Bandeja/Pages/MiTrabajo.razor.css", [".mi-trabajo-chip-activo"]),
        new("Día de hoy del calendario", "Features/Calendario/Pages/Calendario.razor.css", [".calendario-dia-hoy"]),
        new("Paso actual de la revisión de sugerencia", "Features/Comunicaciones/Components/RevisionSugerenciaModal.razor.css",
            [".revision-stepper-actual .revision-stepper-circulo"]),
        new("Toggle activo de la Bandeja de Comunicaciones", "Features/Comunicaciones/Pages/Bandeja.razor.css",
            [".bandeja-toggle-activo:hover"]),
        new("Asa pulsada del orden del menú", "Features/Configuracion/Pages/OrdenMenuLateral.razor.css",
            [".orden-menu-asa[aria-pressed=\"true\"]"]),
        new("Conectar Microsoft", "Features/Integraciones/Pages/Conexiones.razor.css", [".enlace-conectar-microsoft"]),
        new("Conectar Microsoft, hover", "Features/Integraciones/Pages/Conexiones.razor.css",
            [".enlace-conectar-microsoft", ".enlace-conectar-microsoft:hover"]),
        new("Paso completado de la revisión de sugerencia", "Features/Comunicaciones/Components/RevisionSugerenciaModal.razor.css",
            [".revision-stepper-completado .revision-stepper-circulo"]),
        // Letra --color-surface (se invierte con el tema), por eso no usa el token del primario.
        new("Paso actual de Importación (letra de superficie)", "Features/Importacion/Pages/Importacion.razor.css",
            [".paso-importacion-actual"]),

        // ---- Lista desplegable del kit (CampoSelectAvanzado): panel, opción activa, opción elegida y descripciones ----
        new("Opción del selector avanzado", Select, [".csa-panel"]),
        new("Opción activa del selector avanzado", Select, [".csa-panel", ".csa-activa"]),
        new("Opción elegida del selector avanzado", Select, [".csa-elegida"]),
        new("Descripción de una opción", Select, [".csa-descripcion"], FondoSiFalta: "var(--color-overlay)"),
        new("Descripción de la opción activa", Select, [".csa-activa", ".csa-descripcion"]),
        new("Marcador del disparador del selector avanzado", Select, [".csa-marcador"], FondoSiFalta: "var(--color-surface)"),
        new("Disparador del selector avanzado", Select, [".csa-disparador"]),

        // ---- Caja del editor de plantillas sobre la página blanca del PDF ----
        new("Caja del editor de plantillas", "Features/Plantillas/Pages/ConfigurarPlantilla.razor.css",
            [".editor-plantilla-caja"], Detras: Papel),
        new("Caja del editor, seleccionada", "Features/Plantillas/Pages/ConfigurarPlantilla.razor.css",
            [".editor-plantilla-caja", ".editor-plantilla-caja-seleccionada"], Detras: Papel),
        new("Caja del editor, firma", "Features/Plantillas/Pages/ConfigurarPlantilla.razor.css",
            [".editor-plantilla-caja", ".editor-plantilla-caja-firma"], Detras: Papel),
        new("Asterisco de obligatorio de la caja", "Features/Plantillas/Pages/ConfigurarPlantilla.razor.css",
            [".editor-plantilla-caja-obligatorio"], FondoSiFalta: "var(--color-papel-caja-fondo)", Detras: Papel),
    ];

    /// <summary>
    /// Familias de componentes del sistema cuyas variantes visuales tienen que estar todas en
    /// <see cref="Pares"/>: fichero y patrón del selector base.
    /// </summary>
    private static readonly (string Fichero, string Patron)[] Familias =
    [
        (Boton, @"^\.boton-[\w-]+$"),
        ("Components/DesignSystem/Boton360.razor.css", @"^\.boton-360$"),
        (Badge, @"^\.badge-[\w-]+$"),
        (ListPage, @"^\.chip-[\w-]+$"),
        (Toast, @"^\.toast-[\w-]+$"),
    ];

    /// <summary>Variantes de las familias que pintan color pero no llevan letra, con el motivo.</summary>
    private static readonly Dictionary<(string Fichero, string Selector), string> ExentasDeCobertura = new()
    {
        [(Toast, ".toast-progreso")] = "barra de cuenta atrás del toast: relleno sin letra",
    };

    /// <summary>
    /// Reglas del barrido que hoy incumplen AA y no se arreglan aquí, con el mínimo que no
    /// pueden bajar. Clave: <c>fichero|selector</c> sin estados.
    /// </summary>
    private static readonly Dictionary<string, (double Minimo, string Motivo)> DeudaConocida = new(StringComparer.Ordinal)
    {
        ["Components/Layout/MainLayout.razor.css|#blazor-error-ui"] =
            (3.7, "banda de error del framework, mismo rojo --color-danger-500 con letra blanca (3,76:1)"),
        ["wwwroot/app.css|.blazor-error-boundary"] =
            (3.7, "pantalla de error del framework, mismo rojo --color-danger-500 con letra blanca (3,76:1)"),
        ["Features/Retencion/Pages/Retencion.razor.css|.flujo-retencion-flecha"] =
            (1.3, "flecha decorativa del flujo (--color-border-strong sobre --color-surface-subtle): no lleva texto, es un trazo"),
    };

    [Theory]
    [InlineData("oscuro")]
    [InlineData("claro")]
    public void Los_pares_de_la_lista_cumplen_su_minimo_en_el_tema(string tema)
    {
        var tokens = Tokens.Desde(File.ReadAllText(RutaTokensCss()));
        tokens.Completo.Should().BeTrue("tokens.css debe declarar :root y los bloques de tema oscuro y claro");

        var fallos = new List<string>();
        foreach (var par in Pares)
        {
            var (fondo, texto) = ColoresDeLaRegla(Leer(par.Fichero), par.Selectores);
            if (fondo is "none" or "transparent") fondo = null;
            fondo ??= par.FondoSiFalta;
            fondo.Should().NotBeNull($"{par.Nombre}: sin background propio ni FondoSiFalta no se puede medir el contraste");
            texto.Should().NotBeNull($"{par.Nombre}: sin color propio hereda un color que este test no ve");

            if (EsTranslucido(tokens, fondo!, tema))
                par.Detras.Should().NotBeNull($"{par.Nombre}: un fondo translúcido necesita el color que hay detrás (Detras)");

            var hexFondo = tokens.ResolverSobre(fondo, tema, par.Detras ?? Papel);
            var hexTexto = tokens.IntentarResolver(texto!, tema);
            hexFondo.Should().NotBeNull($"{par.Nombre}: formato de fondo no soportado por este test: '{fondo}'");
            hexTexto.Should().NotBeNull($"{par.Nombre}: formato de color no soportado por este test: '{texto}'");

            var ratio = Contraste(hexFondo!, hexTexto!);
            if (ratio < par.Minimo)
                fallos.Add($"{par.Nombre} ({par.Fichero}): {ratio:0.00}:1 en {tema}, mínimo {par.Minimo:0.0} " +
                           $"[fondo {fondo} = {hexFondo} / letra {texto} = {hexTexto}]");
        }

        string.Join("\n", fallos).Should().BeEmpty(
            "fondo y letra de cada par tienen que leerse (>= 4,5:1) en los dos temas; si salen de tokens que " +
            "no cambian de tema a la vez, usa un par con variante en tokens.css " +
            "(--color-primario-fondo / --color-primario-fondo-hover / --color-primario-texto para el primario)");
    }

    /// <summary>
    /// «El tema claro queda idéntico» y la decisión de la coordinadora para oscuro, fijadas: un cambio que
    /// mantenga el contraste pero mueva estos valores tiene que ser deliberado, no un efecto lateral.
    /// </summary>
    [Fact]
    public void Los_tokens_del_primario_conservan_los_valores_decididos()
    {
        var tokens = Tokens.Desde(File.ReadAllText(RutaTokensCss()));

        string R(string token, string tema) => tokens.IntentarResolver($"var({token})", tema)!;

        R("--color-primario-fondo", "claro").Should().Be("#235bc2", "claro no cambia: es el --color-primary-500 de siempre");
        R("--color-primario-fondo-hover", "claro").Should().Be("#1e4a9e", "claro no cambia: es el --color-primary-600 de siempre");
        R("--color-primario-texto", "claro").Should().Be("#ffffff");
        R("--color-exito-solido-texto", "claro").Should().Be("#ffffff");
        R("--color-primario-fondo", "oscuro").Should().Be("#2f6fdd", "decisión: primary-400, 4,73:1 con blanco");
        R("--color-primario-fondo-hover", "oscuro").Should().Be("#1e4a9e");
        R("--color-primario-texto", "oscuro").Should().Be("#ffffff");

        // «Sistema» (sin data-theme) resuelve a :root, no al bloque claro: se mide quitando los bloques de tema.
        var soloRaiz = Tokens.Desde(Regex.Replace(File.ReadAllText(RutaTokensCss()),
            @":root\[data-theme='\w+'\]\s*\{[^}]*\}", string.Empty));
        string Raiz(string token) => soloRaiz.IntentarResolver($"var({token})", "claro")!;

        Raiz("--color-primario-fondo").Should().Be("#235bc2", ":root («sistema») tiene que decir lo mismo que el bloque claro");
        Raiz("--color-primario-fondo-hover").Should().Be("#1e4a9e");
        Raiz("--color-primario-texto").Should().Be("#ffffff");
        Raiz("--color-exito-solido-texto").Should().Be("#ffffff");
    }

    /// <summary>
    /// El borde que identifica un control (DDL-062) tiene que distinguirse a 3:1 de toda superficie sobre la que puede pintarse.
    /// Hasta la paleta G (2026-10-09) el token valía lo mismo en los dos temas y el mínimo solo constaba en un comentario de
    /// <c>tokens.css</c>; desde que el oscuro lo redeclara, un retoque de ese bloque podía hundirlo sin que nada se pusiera en rojo.
    /// </summary>
    [Theory]
    [InlineData("oscuro")]
    [InlineData("claro")]
    public void El_borde_de_control_se_distingue_a_3_a_1_de_cada_superficie(string tema)
    {
        var tokens = Tokens.Desde(File.ReadAllText(RutaTokensCss()));
        string R(string token) => tokens.IntentarResolver($"var({token})", tema)!;

        string[] superficies =
            ["--color-bg", "--color-surface", "--color-surface-subtle", "--color-surface-hover", "--color-elevated", "--color-overlay"];
        var insuficientes = superficies
            .Select(s => (Superficie: s, Ratio: Contraste(R("--color-border-control"), R(s))))
            .Where(m => m.Ratio < 3.0)
            .Select(m => $"{m.Superficie} {m.Ratio:0.00}:1")
            .ToList();

        insuficientes.Should().BeEmpty($"--color-border-control identifica un control y debe dar 3:1 en el tema {tema}");
    }

    /// <summary>
    /// «En tolerancia» (decisión de Chris, 2026-10-04) es un tono propio ENTRE el ámbar de advertencia y el rojo de peligro, en
    /// los dos temas y tanto en la letra como en el fondo del chip: el contraste ya lo mide <see cref="Pares"/>, esto fija que
    /// el tono no se funda con ninguno de sus vecinos (un retoque que lo acercase al ámbar o al rojo deshace la decisión).
    /// </summary>
    [Theory]
    [InlineData("oscuro", "--color-tolerancia-700", "--color-warning-700", "--color-danger-700")]
    [InlineData("claro", "--color-tolerancia-700", "--color-warning-700", "--color-danger-700")]
    [InlineData("oscuro", "--color-tolerancia-50", "--color-warning-50", "--color-danger-50")]
    [InlineData("claro", "--color-tolerancia-50", "--color-warning-50", "--color-danger-50")]
    public void El_tono_de_tolerancia_queda_entre_el_ambar_y_el_rojo_en_los_dos_temas(string tema, string tolerancia, string ambar, string rojo)
    {
        var tokens = Tokens.Desde(File.ReadAllText(RutaTokensCss()));

        double Matiz(string token)
        {
            var hex = tokens.IntentarResolver($"var({token})", tema);
            hex.Should().NotBeNull($"{token} debe declararse y resolverse en el tema {tema}");
            var n = Convert.ToInt32(hex![1..], 16);
            double r = (n >> 16) / 255.0, g = ((n >> 8) & 255) / 255.0, b = (n & 255) / 255.0;
            var max = Math.Max(r, Math.Max(g, b));
            var d = max - Math.Min(r, Math.Min(g, b));
            var h = max == r ? ((g - b) / d) % 6 : max == g ? ((b - r) / d) + 2 : ((r - g) / d) + 4;
            // Matiz con signo alrededor del rojo (0°): un rojo que tira a carmesí (el --color-danger-50 de la paleta G, #341418) vale
            // -7,5° y no 352,5°. Sin el signo, el orden ámbar > tolerancia > rojo se rompe por la vuelta del círculo, no por el tono.
            var grados = (h * 60 + 360) % 360;
            return grados > 180 ? grados - 360 : grados;
        }

        var (mAmbar, mTolerancia, mRojo) = (Matiz(ambar), Matiz(tolerancia), Matiz(rojo));
        // 8° de margen: con 5° la letra de claro (#b45309, 26°) y un tolerancia-700 a 22° apenas se distinguen en un chip de 11 px.
        mTolerancia.Should().BeLessThan(mAmbar - 8, $"{tolerancia} no puede confundirse con el ámbar ({ambar})");
        mTolerancia.Should().BeGreaterThan(mRojo + 8, $"{tolerancia} no puede confundirse con el rojo ({rojo})");
    }

    /// <summary>
    /// Hallazgo de la revisión puente de «En tolerancia»: <c>Badge</c> y el punto de <c>CampoSelectAvanzado</c> derivan la clase CSS
    /// del NOMBRE del <c>TonoBadge</c>. Un valor nuevo sin regla caería al gris en silencio: este cruce lo hace fallar.
    /// </summary>
    [Fact]
    public void Todo_valor_de_TonoBadge_tiene_su_clase_en_el_Badge_y_en_el_punto_del_selector()
    {
        var badge = Leer(Badge);
        var selector = Leer(Select);
        var sinClase = new List<string>();

        foreach (var tono in Enum.GetValues<CaeManager.Web.Components.DesignSystem.TonoBadge>())
        {
            var nombre = tono.ToString().ToLowerInvariant();
            if (!Regex.IsMatch(badge, $@"(^|\s|,)\.badge-{nombre}\s*\{{")) sinClase.Add($".badge-{nombre} en {Badge}");
            // Neutro es el punto por defecto (.csa-punto, gris): no lleva variante.
            if (tono != CaeManager.Web.Components.DesignSystem.TonoBadge.Neutro
                && !Regex.IsMatch(selector, $@"(^|\s|,)\.csa-punto-{nombre}\s*\{{")) sinClase.Add($".csa-punto-{nombre} en {Select}");
        }

        sinClase.Should().BeEmpty("cada TonoBadge necesita su regla en las dos hojas que derivan la clase de su nombre");
    }

    /// <param name="Relleno">Regla cuyo <c>background</c> es el relleno que tiene que distinguirse (sin letra).</param>
    /// <param name="Contra">Regla del mismo fichero cuyo <c>background</c> es lo que hay detrás, o un <c>var()</c>.</param>
    private sealed record ParGrafico(string Nombre, string Fichero, string Relleno, string Contra);

    /// <summary>
    /// Rellenos sin letra, que WCAG 1.4.11 exige a 3:1 contra lo que tienen detrás: no entran en <see cref="Pares"/>
    /// (miden letra) ni en el barrido (exige fondo y letra en la misma regla). Dos defectos que vio la revisión del
    /// seguimiento de #1037/#1040: el bolo blanco del interruptor de Visitas sobre su pista (#5ca2f4 en oscuro) y los
    /// conectores de paso, que se quedaban en el azul claro mientras el círculo pasaba al primario con variante.
    /// </summary>
    private static readonly ParGrafico[] ParesGraficos =
    [
        new("Bolo del interruptor de Visitas sobre su pista", "Features/Visitas/Pages/Visitas.razor.css",
            ".visitas-interruptor:checked::before", ".visitas-interruptor:checked"),
        new("Conector de paso completado", "Components/DesignSystem/IndicadorPasos.razor.css",
            ".indicador-pasos-item.indicador-pasos-completado:not(:last-child)::after", "var(--color-surface)"),
        new("Punto de «En tolerancia» del selector avanzado sobre la superficie",
            "Components/DesignSystem/CampoSelectAvanzado.razor.css", ".csa-punto-tolerancia", "var(--color-surface)"),
        new("Línea completada de la revisión de sugerencia",
            "Features/Comunicaciones/Components/RevisionSugerenciaModal.razor.css",
            ".revision-stepper-linea-completa", "var(--color-surface)"),
    ];

    [Theory]
    [InlineData("oscuro")]
    [InlineData("claro")]
    public void Los_rellenos_graficos_se_distinguen_de_lo_que_tienen_detras_a_3_a_1(string tema)
    {
        var tokens = Tokens.Desde(File.ReadAllText(RutaTokensCss()));
        var fallos = new List<string>();

        foreach (var par in ParesGraficos)
        {
            var css = Leer(par.Fichero);
            var (relleno, _) = ColoresDeLaRegla(css, [par.Relleno]);
            relleno.Should().NotBeNull($"{par.Nombre}: la regla no declara background");
            var contra = par.Contra.StartsWith("var(", StringComparison.Ordinal)
                ? par.Contra
                : ColoresDeLaRegla(css, [par.Contra]).Fondo;
            contra.Should().NotBeNull($"{par.Nombre}: lo que hay detrás no declara background");

            var hexRelleno = tokens.IntentarResolver(relleno!, tema);
            var hexContra = tokens.IntentarResolver(contra!, tema);
            hexRelleno.Should().NotBeNull($"{par.Nombre}: formato no soportado '{relleno}'");
            hexContra.Should().NotBeNull($"{par.Nombre}: formato no soportado '{contra}'");

            var ratio = Contraste(hexRelleno!, hexContra!);
            if (ratio < 3.0) fallos.Add($"{par.Nombre} ({par.Fichero}): {ratio:0.00}:1 en {tema} [{relleno} / {contra}]");
        }

        string.Join("\n", fallos).Should().BeEmpty(
            "un relleno gráfico (bolo, conector, pista) tiene que distinguirse >= 3:1 de lo que tiene detrás en los dos temas");
    }

    /// <summary>
    /// Los cuatro colores de tono del toast (icono y barra de tiempo) tienen que distinguirse a 3:1 del fondo inverso de
    /// su tema (WCAG 1.4.11, no son texto), y el texto y la acción a 4,5:1. Los pares de <see cref="Pares"/> miden el texto
    /// y la acción por su regla; los tonos van por variable local (<c>--toast-tono</c>) y este barrido no los ve.
    /// </summary>
    [Theory]
    [InlineData("oscuro")]
    [InlineData("claro")]
    public void Los_colores_de_tono_del_toast_se_leen_sobre_su_fondo_inverso(string tema)
    {
        var tokens = Tokens.Desde(File.ReadAllText(RutaTokensCss()));
        string R(string token) => tokens.IntentarResolver($"var({token})", tema)!;
        var fondo = R("--color-toast-fondo");
        fondo.Should().NotBeNull($"--color-toast-fondo debe resolverse en {tema}");

        var insuficientes = new List<string>();
        foreach (var tono in new[] { "exito", "error", "aviso", "info" })
        {
            var ratio = Contraste(R($"--color-toast-{tono}"), fondo);
            if (ratio < 3.0) insuficientes.Add($"--color-toast-{tono} {ratio:0.00}:1");
        }

        foreach (var texto in new[] { "texto", "accion" })
        {
            var ratio = Contraste(R($"--color-toast-{texto}"), fondo);
            if (ratio < UmbralAa) insuficientes.Add($"--color-toast-{texto} {ratio:0.00}:1");
        }

        insuficientes.Should().BeEmpty($"icono y barra (>= 3:1) y texto y acción (>= 4,5:1) del toast sobre su fondo en {tema}");

        // El fondo del toast es el inverso de la superficie: si coincidiera con ella el toast se fundiría con la página.
        Contraste(fondo, R("--color-surface")).Should().BeGreaterThan(3.0,
            $"un toast tiene que destacar de la superficie sobre la que flota en {tema}");
    }

    private const string HojaFilaConversacion = "Features/Comunicaciones/Components/FilaConversacion.razor.css";

    /// <summary>
    /// La insignia «Acción por aprobar» de la fila de Comunicaciones (<c>.fila-por-aprobar</c>) pinta el tinte de sistema (IA, DDL-009) opaco sobre
    /// <c>--color-surface</c> con una capa de degradado de dos paradas iguales sobre el color de fondo. El barrido la omitía por el degradado y el test de la hoja de la fila solo mira que el
    /// <c>background</c> nombre los dos tokens: nada medía la letra. Mide la regla REAL de la hoja, no una copia: el fondo es el tinte compuesto
    /// sobre la superficie del tema y la letra, el <c>color</c> declarado.
    /// </summary>
    [Theory]
    [InlineData("oscuro")]
    [InlineData("claro")]
    public void La_insignia_Accion_por_aprobar_de_la_fila_se_lee_sobre_su_tinte_opaco(string tema)
    {
        var tokens = Tokens.Desde(File.ReadAllText(RutaTokensCss()));
        var hoja = Leer(HojaFilaConversacion);
        var (fondo, texto) = ColoresDeLaRegla(hoja, [".fila-por-aprobar"]);
        var cuerpo = Reglas(hoja).Single(r => r.Selector == ".fila-por-aprobar").Cuerpo;
        fondo.Should().NotBeNull("la insignia declara su background");
        texto.Should().NotBeNull("la insignia declara su color");

        var superficie = tokens.IntentarResolver("var(--color-surface)", tema);
        superficie.Should().NotBeNull();
        var tinteSobreSuperficie = tokens.ResolverSobre("var(--color-system-tint)", tema, superficie!);
        tinteSobreSuperficie.Should().NotBeNull("el tinte de sistema es un color-mix translúcido que se compone sobre la superficie");

        // El fondo de la regla tiene que ser exactamente ese tinte opaco sobre la superficie, no otra cosa que el instrumento medría distinto.
        ResolverFondoMedible(tokens, cuerpo, fondo!, tema).Should().Be(tinteSobreSuperficie,
            "el background de la insignia es el tinte de sistema pintado sobre --color-surface (una capa con dos paradas iguales sobre el color de fondo)");

        var hexTexto = tokens.IntentarResolver(texto!, tema);
        hexTexto.Should().NotBeNull($"formato de color no soportado: '{texto}'");

        Contraste(tinteSobreSuperficie!, hexTexto!).Should().BeGreaterThanOrEqualTo(UmbralAa,
            $"la letra de la insignia ({texto}) sobre el tinte opaco de sistema se lee a 4,5:1 en {tema} (11 px, no es texto grande)");
    }

    [Fact]
    public void El_instrumento_compone_un_degradado_de_tinte_sobre_su_superficie_y_no_inventa_otros()
    {
        var tokens = Tokens.Desde("""
            :root {
              --tinte: color-mix(in srgb, #000000 50%, transparent);
              --base: #101010;
            }
            :root[data-theme='oscuro'] { --base: #101010; }
            :root[data-theme='claro'] { --base: #404040; }
            """);
        const string Degradado = "linear-gradient(var(--tinte), var(--tinte)), var(--base)";

        // La base de cada tema NO es el papel blanco: componer sobre el papel (en vez de sobre la superficie del tema) daría #808080 en los dos.
        ResolverFondoMedible(tokens, $"background: {Degradado};", Degradado, "oscuro")
            .Should().Be("#080808", "el tinte al 50 % de negro sobre la superficie oscura, no sobre el papel");
        ResolverFondoMedible(tokens, $"background: {Degradado};", Degradado, "claro")
            .Should().Be("#202020", "el tinte al 50 % de negro sobre la superficie de ese tema, no sobre el papel");
        ResolverFondoMedible(tokens, "background: var(--base);", "var(--base)", "claro").Should().Be("#404040", "un color simple sigue resolviéndose como siempre");
        ResolverFondoMedible(tokens, "background: linear-gradient(var(--tinte), var(--base)), var(--base);", "linear-gradient(var(--tinte), var(--base)), var(--base)", "claro")
            .Should().BeNull("un degradado de capas distintas no es un tinte sobre superficie: no se mide en silencio");

        // Solo el shorthand `background` pinta un degradado: con `background-color` es CSS inválido y el navegador lo ignora, no se mide como si valiera.
        ResolverFondoMedible(tokens, $"background-color: {Degradado};", Degradado, "claro")
            .Should().BeNull("background-color no admite un degradado: la declaración no vale y no se puede medir");

        // Un `background-image: none` posterior quita la capa del degradado y deja solo el color de fondo; uno anterior no la quita.
        ResolverFondoMedible(tokens, $"background: {Degradado}; background-image: none;", Degradado, "claro")
            .Should().Be("#404040", "sin la capa de imagen solo se ve el color de fondo, la superficie");
        ResolverFondoMedible(tokens, $"background-image: none; background: {Degradado};", Degradado, "claro")
            .Should().Be("#202020", "el shorthand posterior vuelve a pintar el degradado");

        // Lo que el instrumento no sabe ordenar no se mide: se omite (null) en vez de medir un color que quizá no es el que se ve.
        ResolverFondoMedible(tokens, $"background: {Degradado}; background: {Degradado};", Degradado, "claro")
            .Should().BeNull("dos shorthands con degradado: no se sabe cuál pinta");
        ResolverFondoMedible(tokens, $"background: {Degradado}; background-color: #ff0000;", Degradado, "claro")
            .Should().BeNull("un background-color posterior cambia el color de debajo de la capa");
        ResolverFondoMedible(tokens, $"background-color: #ff0000; background: {Degradado};", Degradado, "claro")
            .Should().Be("#202020", "control negativo: un background-color ANTERIOR lo pisa el shorthand posterior");
        ResolverFondoMedible(tokens, $"background: {Degradado} !important;", Degradado, "claro")
            .Should().BeNull("con !important el orden de las declaraciones no decide");
        ResolverFondoMedible(tokens, $"background: {Degradado}; color: #ffffff !important;", Degradado, "claro")
            .Should().Be("#202020", "control negativo: un !important en otra propiedad no afecta al fondo");
    }

    [Fact]
    public void Evaluar_completa_una_regla_con_estado_con_el_cuerpo_acumulado_de_sus_bases()
    {
        var tokens = Tokens.Desde("""
            :root {
              --tinte: color-mix(in srgb, #000000 50%, transparent);
              --base: #404040;
            }
            :root[data-theme='oscuro'] { --x: #000000; }
            :root[data-theme='claro'] { --x: #000000; }
            """);

        // Dos reglas base del mismo selector, la segunda con el degradado, una tercera sin fondo, y un :hover que quita la imagen. La regla :hover no
        // declara fondo ni letra: los hereda de las bases, y el cuerpo que se mide tiene que ser el de TODAS las bases más el suyo.
        var resultado = Evaluar("""
            .x { background: #808080; color: #ffffff; }
            .x { background: linear-gradient(var(--tinte), var(--tinte)), var(--base); }
            .x { padding: 0; }
            .x:hover { background-image: none; }
            """, "x.css", tokens, "claro").ToList();

        resultado.Should().HaveCount(2, "la primera base (fondo y letra propios) y el :hover (los hereda); las otras dos no declaran los dos");
        resultado[0].Ratio.Should().BeApproximately(Contraste("#808080", "#ffffff"), 1e-9);
        resultado[1].Ratio.Should().NotBeNull("el :hover ve el shorthand con degradado de las bases y el background-image: none propio");
        resultado[1].Ratio!.Value.Should().BeApproximately(Contraste("#404040", "#ffffff"), 1e-9,
            "sin la capa de imagen solo queda el color de fondo, la superficie (#404040), no el tinte compuesto (#202020)");
    }

    [Fact]
    public void La_deuda_de_la_lista_sigue_siendo_deuda()
    {
        var tokens = Tokens.Desde(File.ReadAllText(RutaTokensCss()));
        var yaCumplen = new List<string>();

        foreach (var par in Pares.Where(p => p.Minimo < UmbralAa))
        {
            var (fondo, texto) = ColoresDeLaRegla(Leer(par.Fichero), par.Selectores);
            var peor = new[] { "oscuro", "claro" }.Min(t =>
                Contraste(tokens.ResolverSobre(fondo ?? par.FondoSiFalta!, t, par.Detras ?? Papel)!,
                    tokens.IntentarResolver(texto!, t)!));
            if (peor >= UmbralAa) yaCumplen.Add($"{par.Nombre}: {peor:0.00}:1");
        }

        yaCumplen.Should().BeEmpty("un par con mínimo rebajado que ya cumple AA vuelve a 4,5 (quita el Minimo)");
    }

    [Fact]
    public void Toda_variante_visual_de_los_componentes_del_sistema_esta_cubierta()
    {
        var cubiertas = Pares
            .SelectMany(p => p.Selectores.Select(s => (p.Fichero, Selector: SinEstados(s))))
            .ToHashSet();

        var sinCubrir = new List<string>();
        var exentasConLetra = new List<string>();
        var vistas = 0;
        foreach (var (fichero, patron) in Familias)
        {
            foreach (var regla in Reglas(Leer(fichero)))
            {
                var baseSel = SinEstados(regla.Selector);
                if (!Regex.IsMatch(baseSel, patron)) continue;
                var (fondo, texto) = ColoresDelCuerpo(regla.Cuerpo);
                if (fondo is null && texto is null) continue;

                vistas++;
                var exenta = ExentasDeCobertura.ContainsKey((fichero, baseSel));
                if (exenta && texto is not null) exentasConLetra.Add($"{fichero}: {baseSel}");
                if (!cubiertas.Contains((fichero, baseSel)) && !exenta)
                    sinCubrir.Add($"{fichero}: {baseSel}");
            }
        }

        vistas.Should().BeGreaterThan(10, "sin variantes localizadas este test estaría en verde por no mirar nada");
        exentasConLetra.Distinct().Should().BeEmpty(
            "una variante exenta porque no lleva letra ha ganado una: quítala de ExentasDeCobertura y añádela a Pares");
        sinCubrir.Distinct().Should().BeEmpty(
            "una variante nueva de botón, badge o chip hay que añadirla a Pares (reposo y hover) para que se mida en " +
            "los dos temas");
    }

    [Theory]
    [InlineData("oscuro")]
    [InlineData("claro")]
    public void El_barrido_del_arbol_solo_encuentra_la_deuda_declarada(string tema)
    {
        var tokens = Tokens.Desde(File.ReadAllText(RutaTokensCss()));
        var inesperados = new List<string>();
        var medidas = 0;

        foreach (var fichero in HojasDelArbol())
        {
            var rel = Path.GetRelativePath(RaizWeb(), fichero).Replace('\\', '/');
            foreach (var (clave, ratio) in Barrer(File.ReadAllText(fichero), rel, tokens, tema))
            {
                medidas++;
                if (ratio >= UmbralAa) continue;

                if (!DeudaConocida.TryGetValue(clave, out var deuda))
                    inesperados.Add($"{clave}: {ratio:0.00}:1 en {tema}");
                else if (ratio < deuda.Minimo)
                    inesperados.Add($"{clave}: {ratio:0.00}:1 en {tema} (la deuda declarada no puede bajar de {deuda.Minimo:0.0})");
            }
        }

        medidas.Should().BeGreaterThan(100, "sin reglas medidas este test estaría en verde por no mirar nada");
        inesperados.Distinct().Should().BeEmpty(
            "una regla con fondo y letra que no se lee (>= 4,5:1) en este tema: usa un par de tokens con variante " +
            "por tema (p. ej. --color-primario-fondo/-texto), o decláralo en DeudaConocida con el motivo");
    }

    [Fact]
    public void Cada_entrada_de_deuda_sigue_incumpliendo_en_algun_tema()
    {
        var tokens = Tokens.Desde(File.ReadAllText(RutaTokensCss()));
        var incumplen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var fichero in HojasDelArbol())
        {
            var rel = Path.GetRelativePath(RaizWeb(), fichero).Replace('\\', '/');
            foreach (var tema in new[] { "oscuro", "claro" })
                foreach (var (clave, ratio) in Barrer(File.ReadAllText(fichero), rel, tokens, tema))
                    if (ratio < UmbralAa) incumplen.Add(clave);
        }

        DeudaConocida.Keys.Where(k => !incumplen.Contains(k)).Should().BeEmpty(
            "una regla de DeudaConocida que ya cumple AA (o desapareció) se retira de la lista para que la " +
            "excepción no quede muda");
    }

    /// <summary>
    /// Reglas con fondo y letra declarados que el barrido no sabe resolver (<c>rgba()</c>, degradados que no sean el tinte de una capa con dos paradas iguales, un
    /// <c>var()</c> sin valor) y por tanto no mide. Medido el 2026-10-02. El tope solo baja: una regla nueva
    /// con un formato que el instrumento no entiende hace fallar el test en vez de entrar sin medir, y una
    /// que se arregla obliga a bajar la constante (la igualdad es estricta, para que el hueco liberado no lo
    /// ocupe otra regla sin medir). Se cuenta la unión de los dos temas.
    /// Las 10 de antes: dos de la caja del editor (color-mix, medidas en <see cref="Pares"/> sobre el papel), cuatro de
    /// AccesoLayout (pantalla de acceso de tema fijo, con rgba), una de Importación (rgba sobre el paso actual,
    /// medida arriba con la letra de superficie) y tres que toman un color que el instrumento no resuelve: el icono de
    /// un estado vacío (propiedad local de Razor, <c>--estado-vacio-acento</c>) y dos con el tinte de sistema, que no es
    /// #rrggbb (<c>--color-system-tint</c>): el icono de procedencia y, desde el 2026-10-17 (§A), el avatar «Sistema». De
    /// este último el par se calculó a mano (ver <c>ContrasteDeAvataresPorTemaTests</c>): ◆ es una marca, no texto.
    /// La insignia «Acción por aprobar» de la fila de Comunicaciones (<c>.fila-por-aprobar</c>, 2026-11-20) llegó a ser la 11.ª:
    /// pastilla de sistema con el tinte pintado opaco sobre <c>--color-surface</c> (una capa con dos paradas iguales sobre el color de fondo), de modo
    /// que el par no depende de la fila (activa, hover). Ya no se omite: <see cref="ResolverFondoMedible"/> entiende ese degradado y el
    /// barrido la mide (4,79:1 en claro y 7,31:1 en oscuro); además la mide su propio test
    /// (<see cref="La_insignia_Accion_por_aprobar_de_la_fila_se_lee_sobre_su_tinte_opaco"/>). Por eso el tope vuelve a 10.
    /// </summary>
    private const int OmitidasHoy = 10;

    [Fact]
    public void El_barrido_no_omite_en_silencio_mas_reglas_de_las_que_omite_hoy()
    {
        var tokens = Tokens.Desde(File.ReadAllText(RutaTokensCss()));
        var omitidas = new SortedSet<string>(StringComparer.Ordinal);

        foreach (var fichero in HojasDelArbol())
        {
            var rel = Path.GetRelativePath(RaizWeb(), fichero).Replace('\\', '/');
            foreach (var tema in new[] { "oscuro", "claro" })
                foreach (var (clave, ratio) in Evaluar(File.ReadAllText(fichero), rel, tokens, tema))
                    if (ratio is null) omitidas.Add(clave);
        }

        omitidas.Count.Should().Be(OmitidasHoy,
            "el barrido no sabe medir estas reglas (formato de color que no entiende): {0}. Si la regla es nueva, usa " +
            "#rrggbb o var(); si no se puede, súbela aquí con el motivo. Si bajó, baja la constante. Hoy omite {1}",
            string.Join("; ", omitidas), omitidas.Count);
    }

    // ---- Sensibilidad: el instrumento tiene que ver el defecto del primario ----

    private const string TokensDelDefecto = """
        :root {
          --color-primary-300: #5ca2f4;
          --color-primary-400: #2f6fdd;
          --color-primary-500: #235bc2;
          --color-primary-600: #1e4a9e;
          --color-neutral-0: #ffffff;
          --color-primario-fondo: var(--color-primary-500);
          --color-primario-fondo-hover: var(--color-primary-600);
        }
        :root[data-theme='oscuro'] {
          --color-primary-500: var(--color-primary-300);
          --color-primary-600: #bdd9ff;
        }
        :root[data-theme='claro'] {
          --color-primary-500: #235bc2;
        }
        """;

    [Fact]
    public void El_barrido_ve_el_primario_del_defecto_en_oscuro_y_su_hover_pero_no_en_claro()
    {
        var tokens = Tokens.Desde(TokensDelDefecto);
        const string css = """
            .copia { background: var(--color-primary-500); color: var(--color-neutral-0); }
            .copia:hover { background: var(--color-primary-600); }
            """;

        var oscuro = Barrer(css, "x.css", tokens, "oscuro").Select(r => r.Ratio).ToList();
        var claro = Barrer(css, "x.css", tokens, "claro").Select(r => r.Ratio).ToList();

        oscuro.Should().HaveCount(2, "la base y el hover");
        oscuro.Min().Should().BeLessThan(1.5, "es el defecto del hover: #fff sobre #bdd9ff (1,44:1)");
        oscuro.Max().Should().BeApproximately(2.65, 0.01, "es el defecto de la base: #fff sobre #5ca2f4");
        claro.Min().Should().BeGreaterThan(UmbralAa, "control negativo: en claro el mismo par se lee en reposo y en hover");
    }

    [Fact]
    public void El_barrido_mide_un_hover_que_solo_cambia_el_fondo_con_la_letra_de_la_base()
    {
        var tokens = Tokens.Desde(TokensDelDefecto);
        const string css = """
            .copia { background: var(--color-primary-400); color: var(--color-neutral-0); }
            .copia:hover { background: var(--color-primary-600); }
            """;

        var medidas = Barrer(css, "x.css", tokens, "oscuro").ToList();

        medidas.Should().HaveCount(2, "la base y el hover");
        medidas.Min(m => m.Ratio).Should().BeLessThan(1.5, "el hover remapeado a #bdd9ff con letra blanca (1,44:1)");
        medidas.Max(m => m.Ratio).Should().BeGreaterThan(UmbralAa, "la base (#2f6fdd) sí se lee: 4,73:1");
    }

    [Fact]
    public void El_instrumento_compone_un_fondo_translucido_sobre_el_papel()
    {
        var tokens = Tokens.Desde("""
            :root { --papel-fondo: color-mix(in srgb, #ffffff 55%, transparent); }
            :root[data-theme='oscuro'] { --color-surface: #17212c; }
            :root[data-theme='claro'] { --color-surface: #ffffff; }
            """);

        tokens.ResolverSobre("var(--papel-fondo)", "oscuro", "#000000").Should().Be("#8c8c8c", "255 x 0,55 = 140 (0x8c)");
        tokens.ResolverSobre("var(--papel-fondo)", "oscuro", Papel).Should().Be("#ffffff", "blanco sobre papel sigue siendo papel");
        tokens.ResolverSobre("rgba(1, 2, 3, .5)", "oscuro", Papel).Should().BeNull("un formato que no entiende no se inventa");
        tokens.IntentarResolver("inherit", "claro").Should().BeNull();
        tokens.IntentarResolver("color-mix(in srgb, #ffffff 55%, #000000)", "claro").Should().Be("#8c8c8c", "mezcla de dos colores opacos");
        tokens.IntentarResolver("color-mix(in srgb, #ffffff 55%, transparent)", "claro").Should().BeNull("sin fondo detrás no hay color final");
    }

    [Fact]
    public void Las_reglas_se_reparten_por_selector_y_los_estados_se_quitan()
    {
        var reglas = Reglas("""
            @media (max-width: 600px) { .a, .b:hover { color: #fff; } }
            .c:not(:disabled):hover { background: #000; }
            """).ToList();

        reglas.Select(r => r.Selector).Should().Equal(".a", ".b:hover", ".c:not(:disabled):hover");
        SinEstados(".c:not(:disabled):hover").Should().Be(".c");
        SinEstados("#components-reconnect-modal button:active").Should().Be("#components-reconnect-modal button");
        SinEstados(".fila:focus-within").Should().Be(".fila", ":focus-within es un estado, no se queda como «-within»");
        SinEstados(".fila:focus").Should().Be(".fila");
    }

    [Fact]
    public void Un_estado_focus_within_se_completa_con_la_letra_de_la_base()
    {
        var tokens = Tokens.Desde(TokensDelDefecto);
        const string css = """
            .fila { background: var(--color-primary-400); color: var(--color-neutral-0); }
            .fila:focus-within { background: var(--color-primary-600); }
            """;

        var medidas = Barrer(css, "x.css", tokens, "oscuro").ToList();

        medidas.Should().HaveCount(2, "la base y el estado con foco dentro");
        medidas.Min(m => m.Ratio).Should().BeLessThan(1.5, "el estado con foco dentro se mide con la letra de la base");
    }

    [Fact]
    public void El_instrumento_entiende_important_y_el_fallback_de_var_y_los_cuenta_si_no_puede()
    {
        var tokens = Tokens.Desde(TokensDelDefecto);

        ColoresDelCuerpo("background: #000 !important; color: var(--color-neutral-0) !important;")
            .Should().Be(("#000", "var(--color-neutral-0)"), "el !important no forma parte del valor");
        tokens.IntentarResolver("var(--no-existe, #123456)", "claro").Should().Be("#123456", "sin el token manda el fallback");
        tokens.IntentarResolver("var(--color-neutral-0, #123456)", "claro").Should().Be("#ffffff", "con el token declarado, el fallback no se usa");
        tokens.IntentarResolver("var(--no-existe)", "claro").Should().BeNull();

        var omitida = Evaluar(".x { background: rgba(0,0,0,.5); color: #fff; }", "x.css", tokens, "claro").Single();
        omitida.Ratio.Should().BeNull("una regla con un formato que no entiende se cuenta como omitida, no desaparece");
    }

    [Fact]
    public void La_guarda_de_fondo_translucido_ve_el_color_mix_que_llega_por_un_token()
    {
        var tokens = Tokens.Desde("""
            :root {
              --papel-fondo: color-mix(in srgb, #ffffff 55%, transparent);
              --solido: #336699;
            }
            :root[data-theme='oscuro'] { --x: #000000; }
            :root[data-theme='claro'] { --x: #000000; }
            """);

        EsTranslucido(tokens, "var(--papel-fondo)", "claro").Should().BeTrue("el color-mix llega por un var()");
        EsTranslucido(tokens, "var(--no-existe, color-mix(in srgb, #ffffff 55%, transparent))", "claro")
            .Should().BeTrue("el fallback también puede ser translúcido");
        EsTranslucido(tokens, "var(--solido)", "claro").Should().BeFalse("control negativo: un fondo opaco no necesita Detras");
    }

    // ---- Instrumento ----

    /// <summary>Translúcido = el color final depende de lo que haya detrás (también si el valor llega por un var()).</summary>
    private static bool EsTranslucido(Tokens tokens, string fondo, string tema) =>
        tokens.ResolverSobre(fondo, tema, "#ffffff") != tokens.ResolverSobre(fondo, tema, "#000000");

    /// <summary>
    /// Para cada regla con fondo y letra resolubles (la propia o, si es de estado, completada con la
    /// base del mismo fichero y selector), la clave <c>fichero|selector sin estados</c> y su contraste.
    /// </summary>
    private static IEnumerable<(string Clave, double Ratio)> Barrer(string css, string fichero, Tokens tokens, string tema) =>
        Evaluar(css, fichero, tokens, tema).Where(m => m.Ratio is not null).Select(m => (m.Clave, m.Ratio!.Value));

    /// <summary>Valores que no son un color concreto: no hay nada que medir, y no cuentan como regla omitida.</summary>
    private static readonly HashSet<string> SinColorConcreto = new(StringComparer.OrdinalIgnoreCase)
    {
        "none", "transparent", "inherit", "initial", "unset", "currentcolor",
    };

    /// <summary>
    /// Lo mismo que <see cref="Barrer"/>, pero también devuelve (con <c>Ratio</c> nulo) las reglas que declaran
    /// fondo y letra y que el instrumento no sabe resolver (<c>rgba()</c>, degradados que no sean el tinte de una capa con dos paradas iguales,
    /// un <c>var()</c> sin valor...). Son las que el barrido omitiría en silencio.
    /// </summary>
    private static IEnumerable<(string Clave, double? Ratio)> Evaluar(string css, string fichero, Tokens tokens, string tema)
    {
        var reglas = Reglas(css).ToList();

        var bases = new Dictionary<string, (string? Fondo, string? Texto, string Cuerpo)>(StringComparer.Ordinal);
        foreach (var r in reglas.Where(r => SinEstados(r.Selector) == r.Selector))
        {
            var (f, t) = ColoresDelCuerpo(r.Cuerpo);
            var previo = bases.GetValueOrDefault(r.Selector);
            bases[r.Selector] = (f ?? previo.Fondo, t ?? previo.Texto, $"{previo.Cuerpo};{r.Cuerpo}");
        }

        foreach (var r in reglas)
        {
            var clave = SinEstados(r.Selector);
            var (fondo, texto) = ColoresDelCuerpo(r.Cuerpo);
            // Las declaraciones que de verdad aplican: las de la base y, después, las de la regla con estado.
            var cuerpoEfectivo = r.Cuerpo;
            if (clave != r.Selector && bases.TryGetValue(clave, out var deBase))
            {
                fondo ??= deBase.Fondo;
                texto ??= deBase.Texto;
                cuerpoEfectivo = $"{deBase.Cuerpo};{r.Cuerpo}";
            }

            if (fondo is null || texto is null) continue;
            if (SinColorConcreto.Contains(fondo) || SinColorConcreto.Contains(texto)) continue;
            var hexFondo = ResolverFondoMedible(tokens, cuerpoEfectivo, fondo, tema);
            var hexTexto = tokens.IntentarResolver(texto, tema);

            yield return ($"{fichero}|{clave}",
                hexFondo is null || hexTexto is null ? null : Contraste(hexFondo, hexTexto));
        }
    }

    /// <summary>
    /// Color final de un <c>background</c> que el barrido sabe medir: lo que entiende <c>Tokens.IntentarResolver</c> y, además, una capa de
    /// degradado con dos paradas iguales sobre el color de fondo, <c>background: linear-gradient(var(--tinte), var(--tinte)), var(--superficie)</c>, que
    /// es como se pinta un tinte translúcido OPACO sobre su superficie (el tinte compuesto sobre la superficie). Exige el shorthand
    /// <c>background</c> (con <c>background-color</c> el degradado es CSS inválido y no pinta nada) y respeta un <c>background-image: none</c> posterior
    /// (quita la capa y queda solo el color de fondo, la superficie). <c>null</c> (no medible, se omite) si no es de esos formatos o si el cuerpo
    /// tiene algo que el instrumento no sabe ordenar: más de un shorthand <c>background</c> con degradado, un <c>background-color</c> posterior al
    /// shorthand o un <c>!important</c> en una declaración de fondo.
    /// Hueco conocido, no implementado: un <c>background-image: none</c> en OTRA regla base del mismo selector no se ve al medir una regla base
    /// (solo la regla con estado acumula el cuerpo de sus bases).
    /// </summary>
    /// <param name="cuerpo">Declaraciones de la regla (con las de su base si es una regla con estado), de donde sale <paramref name="fondo"/>.</param>
    private static string? ResolverFondoMedible(Tokens tokens, string cuerpo, string fondo, string tema)
    {
        var degradado = Regex.Match(fondo.Trim(), @"^linear-gradient\(\s*(var\(\s*--[\w-]+\s*\))\s*,\s*\1\s*\)\s*,\s*(.+)$");
        if (!degradado.Success) return tokens.IntentarResolver(fondo, tema);

        // Con un !important en una declaración de fondo el orden de las declaraciones deja de decidir cuál pinta: no se mide.
        if (Regex.IsMatch(cuerpo, @"(?<![-\w])background[\w-]*\s*:[^;]*!important")) return null;

        // Solo se mide con exactamente un shorthand con degradado y que sea el último: con otro degradado o con uno simple detrás, `fondo` no es lo que pinta.
        var shorthands = Regex.Matches(cuerpo, @"(?<![-\w])background\s*:\s*([^;]+)");
        var conDegradado = shorthands.Where(m => m.Groups[1].Value.TrimStart().StartsWith("linear-gradient(", StringComparison.Ordinal)).ToList();
        if (conDegradado.Count != 1 || shorthands[^1].Index != conDegradado[0].Index) return null;
        var shorthand = conDegradado[0];

        // Un background-color posterior cambia el color sobre el que se pinta la capa: tampoco se mide.
        if (Regex.Matches(cuerpo, @"(?<![-\w])background-color\s*:").Any(m => m.Index > shorthand.Index)) return null;

        var superficie = tokens.IntentarResolver(degradado.Groups[2].Value, tema);
        if (superficie is null) return null;

        var imagenAnulada = Regex.Matches(cuerpo, @"(?<![-\w])background-image\s*:\s*none\b").Any(m => m.Index > shorthand.Index);
        return imagenAnulada ? superficie : tokens.ResolverSobre(degradado.Groups[1].Value, tema, superficie);
    }

    private static IEnumerable<string> HojasDelArbol()
    {
        var sep = Path.DirectorySeparatorChar;
        return Directory.EnumerateFiles(RaizWeb(), "*.css", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{sep}obj{sep}") && !f.Contains($"{sep}bin{sep}") && !f.Contains($"{sep}lib{sep}"))
            .Where(f => !f.EndsWith("tokens.css", StringComparison.Ordinal));
    }

    private static string Leer(string fichero)
    {
        var ruta = Path.Combine(RaizWeb(), fichero.Replace('/', Path.DirectorySeparatorChar));
        File.Exists(ruta).Should().BeTrue($"{fichero} debe existir (lista de pares desfasada)");
        return File.ReadAllText(ruta);
    }
}
