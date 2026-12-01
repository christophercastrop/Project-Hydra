using System.Reflection;
using System.Text.RegularExpressions;
using CaeManager.Architecture.Tests.Soporte;
using CaeManager.Web.Components.DesignSystem;
using FluentAssertions;
using Microsoft.AspNetCore.Components;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// S12 (fase 2 de salvaguardas, lote 1, 2026-10-03). Un formulario en <c>Drawer</c> (campos de creación o edición dentro de
/// un Drawer) se escribe con el kit <c>DrawerFormulario</c>, no con un <c>&lt;Drawer&gt;</c> artesanal. El patrón compartido
/// existía pero era opcional (C1 del análisis de causas raíz: 14 de los 33 defectos D-01..D-33 son un patrón de UI que cada
/// pantalla reescribía): guardián de cambios (D-05, D-20), «Cancelar» que no pasa por el guardián (D-05), aviso del formulario
/// fuera de la vista (D-20), primario y estado de guardado a mano (D-30). Tres propiedades, por separado:
///
/// <list type="number">
/// <item><b>Ningún <c>&lt;Drawer&gt;</c> con campos fuera del kit, salvo los congelados.</b> Lista congelada por ubicación
/// (<c>Congelados/Drawer-formulario-fuera-del-kit.txt</c>, <see cref="ListaCongelada"/>): una pantalla nueva con un Drawer
/// de campos propio es una línea que falta (<c>NUEVA</c>) y falla siempre; migrar una al kit baja la lista (<c>OBSOLETA</c>/
/// <c>BAJA</c>, que dicen qué línea tocar). No se puede «subir el número» sin que el diff enseñe qué fichero.</item>
/// <item><b>El kit obliga a lo que el artesanal dejaba opcional.</b> <c>HayCambios</c>, <c>Titulo</c>, <c>TextoGuardar</c> y
/// <c>TextoCancelar</c> son <c>[EditorRequired]</c> (RZ2012: con <c>-warnaserror</c>, el que CI usa, su falta no compila).</item>
/// <item><b>Usar el kit no desactiva el guardián en un Drawer con campos:</b> <c>&lt;DrawerFormulario HayCambios="() =&gt; false"&gt;</c>
/// es el mismo agujero que el Drawer sin <c>HayCambios</c> y se prohíbe igual. Un <c>HayCambios</c> ausente se prohíbe siempre.
/// El literal inerte solo se tolera si el cuerpo es, sin duda posible, de una <b>lista cerrada mínima</b> (<see cref="CuerpoDeListaCerrada"/>):
/// etiquetas de presentación (<see cref="TagsDePresentacion"/>) con atributos de nombre cerrado y valor literal o <c>@Textos["literal"]</c>; texto plano;
/// y como únicas expresiones <c>@Textos["literal"]</c> (con <c>Textos</c> inyectado como <c>IStringLocalizer</c>), <c>@((MarkupString)X.CuerpoHtml)</c>
/// y <c>@if (Identificador) { … }</c>, cuyo cuerpo vuelve a cumplir la lista. El cajón sin campos (reglas y texto fijo, con una acción de guardar) no
/// tiene nada escrito que cerrar pueda tirar. <b>Falla hacia lo cerrado:</b> todo lo demás es duda y el literal sigue prohibido: un comentario
/// <c>&lt;!--</c>, <c>//</c> o <c>/*</c> en el elemento (mirado en el fuente sin limpiar), un componente (cualquier etiqueta con mayúscula), una
/// etiqueta fuera de la lista (<c>input</c> incluido, también <c>hidden</c>), un atributo fuera de la lista o con una expresión, cualquier otra
/// expresión <c>@</c> (alias de fragmento, <c>@context</c>, <c>@foreach</c>, <c>@{</c>, <c>@:</c>, <c>@code</c>, <c>@(…)</c>), etiquetas o llaves
/// desparejadas, un parámetro <c>RenderFragment</c> del kit (por reflexión, sin distinguir mayúsculas) o un <c>@attributes</c> en la apertura, un
/// <c>&lt;DrawerFormulario /&gt;</c> autocerrado o una apertura sin cierre localizable. Hueco declarado: el HTML crudo de
/// <c>@((MarkupString)X.CuerpoHtml)</c> no se inspecciona.</item>
/// </list>
///
/// <para>
/// <b>Contrato efectivo, más estrecho que el nombre.</b> «Campo» y «contenedor» son los de
/// <c>DrawerYModalConCamposPreguntanAlDescartarTests</c> (<c>CampoTexto</c>, <c>CampoSelect</c>… y <c>&lt;input&gt;</c>/
/// <c>&lt;select&gt;</c>/<c>&lt;textarea&gt;</c> crudos, salvo <c>hidden</c>; el campo se atribuye al contenedor más interior).
/// Solo se vigila el <c>Drawer</c>: un formulario en <c>Modal</c> lo vigila <c>FormulariosEnModalUsanElKitTests</c> (<c>ModalFormulario</c>,
/// S12 lote 3a) y el de un componente hijo que el Drawer monta no entra; tampoco los Drawer de solo lectura (vista previa, detalle), que no tienen campos.
/// NO ve que el kit se use <i>bien</i> (campos dentro, un <c>HayCambios</c> que cubra todos): eso lo prueba el bUnit de cada
/// pantalla. Un <c>&lt;input&gt;</c> escrito en un fichero que ya está congelado no sube el recuento (cuenta Drawers, no campos).
/// </para>
/// </summary>
public class FormulariosEnDrawerUsanElKitTests
{
    private const string Kit = "src/CaeManager.Web/Components/DesignSystem/DrawerFormulario.razor";
    private const string Lista = "Drawer-formulario-fuera-del-kit";
    // Los kits cuentan como contenedor para atribuir el campo al más interior: un campo de <ModalFormulario> dentro de un <Drawer> es del kit.
    private const string Contenedores = "Drawer|Modal|DialogoConfirmacion|DrawerFormulario|ModalFormulario";

    private const string Campos =
        "CampoTexto|CampoFecha|CampoSelectAvanzado|CampoSelect|CampoTextarea|CampoBuscarSelect|SelectorEntidad|SelectorMultiple|ZonaSoltarArchivo|" +
        "InputText|InputTextArea|InputNumber|InputSelect|InputDate|InputCheckbox|InputFile|textarea|select|input";

    private static readonly Regex AtributoHayCambios = new(@"(?:^|\s)HayCambios\s*=\s*""", RegexOptions.Compiled);
    private static readonly string[] GuardianesInertes = ["false", "()=>false", "(()=>false)", "()=>{returnfalse;}"];

    // Lista cerrada mínima del cuerpo «sin campos sin duda» (ver CuerpoDeListaCerrada): lo que no está aquí no se puede declarar sin campos.
    private static readonly string[] TagsDePresentacion = ["p", "div", "span", "b", "strong", "em", "small", "ul", "ol", "li", "br", "h3", "h4", "section"];
    private static readonly string NombresDePresentacion = string.Join("|", TagsDePresentacion);
    private static readonly string[] MarcasDeComentario = ["<!--", "//", "/*"];

    // @Textos["literal"] y nada detrás que prolongue la expresión (.Value, (…), […], ?.).
    private const string TextoLocalizado = @"@Textos\[""[^""\\@]*""\](?![\w.(\[?!-])";
    private static readonly Regex LocalizadorTextos = new(
        @"^[ \t]*@inject[ \t]+(?:Microsoft\.Extensions\.Localization\.)?IStringLocalizer<[\w.]+>[ \t]+Textos[ \t]*\r?$", RegexOptions.Compiled | RegexOptions.Multiline);

    // Apertura de presentación entera: atributos de nombre cerrado con valor literal (sin @, paréntesis, llaves ni ángulos) o @Textos["literal"],
    // y un role de estructura. Grupo 1: nombre; grupo 2: «/» si es autocerrada.
    private static readonly Regex AperturaDePresentacion = new(
        @"\G<(" + NombresDePresentacion + @")(?:\s+(?:(?:class|id|title|aria-[a-z]+|data-[a-z-]+)\s*=\s*""(?:" + TextoLocalizado + @"|[^""@(){}<>]*)""" +
        @"|role\s*=\s*""(?:group|status|note|region)""))*\s*(/?)>", RegexOptions.Compiled);
    private static readonly Regex CierreDePresentacion = new(@"\G</(" + NombresDePresentacion + @")\s*>", RegexOptions.Compiled);
    private static readonly Regex ExpresionPermitida = new(
        @"\G(?:" + TextoLocalizado + @"|@\(\(MarkupString\)(?:[A-Za-z_]\w*\.)+CuerpoHtml\))", RegexOptions.Compiled);
    private static readonly Regex AperturaDeIf = new(@"\G@if\s*\(\s*[A-Za-z_]\w*\s*\)\s*\{", RegexOptions.Compiled);
    private static readonly Regex TextoPlano = new(@"\G[\p{L}\p{N}\s.,:¡!¿?%&–—-]+", RegexOptions.Compiled);
    private static readonly Regex Blanco = new(@"\G\s+", RegexOptions.Compiled);

    // Todo parámetro RenderFragment del kit (ChildContent, PieExtra, PieIzquierda, BajoTitulo, AvisoFijo, SinContenido, Dialogos…), por reflexión:
    // pasado por atributo trae un contenido que el cuerpo no deja ver, y un parámetro nuevo del kit queda cubierto sin tocar la regla.
    private static readonly string[] ParametrosDeFragmentoDelKit = typeof(DrawerFormulario).GetProperties()
        .Where(p => p.GetCustomAttribute<ParameterAttribute>() is not null
            && (p.PropertyType == typeof(RenderFragment)
                || (p.PropertyType.IsGenericType && p.PropertyType.GetGenericTypeDefinition() == typeof(RenderFragment<>))))
        .Select(p => p.Name)
        .ToArray();

    // Aperturas que no se pueden leer: un parámetro de fragmento por atributo o un @attributes (que puede llevar cualquier parámetro).
    private static readonly Regex AperturaOpaca = new(
        @"(?<![\w-])(?:" + string.Join("|", ParametrosDeFragmentoDelKit) + @")\s*=|@attributes\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private const string Guia =
        "Un formulario en Drawer se escribe con <DrawerFormulario> (guardián, «Cancelar», aviso y pie ya vienen resueltos). " +
        "Si migras una pantalla al kit, baja o borra su línea en tests/CaeManager.Architecture.Tests/Congelados/" + Lista + ".txt " +
        "(HYDRA_TRINQUETES_VOLCAR=<directorio> vuelca la medida). No añadas una línea para un Drawer nuevo.";

    [Fact]
    public void Ningun_Drawer_con_campos_queda_fuera_del_kit_salvo_los_congelados()
    {
        var medido = MedirFueraDelKit(MarcadoRazor.LeerRazorDeLaWeb());

        // Control positivo: si el recorrido no viera Drawers con campos, «ninguno nuevo» valdría por vacío.
        medido.Values.Sum().Should().BeGreaterThan(0, "queda 1 Drawer con campos en 1 fichero (medido) tras migrar Asignar trabajador y Corregir a mano, además de tres Drawers de CentroWorkspacePanel (3 en 3 antes de las dos primeras; 6 en 3 tras Bandeja y Subcontrata; 9 en 5 tras Reclamación en lote y Blindaje 42.1; 11 tras Macros y Proyectos; 13 tras el lote 2b; 22 sin DrawerGestionDocumento ni Centros; 25 tras Trabajadores; 26 antes); si baja de golpe sin migrar nada, dejó de mirar");

        ListaCongelada.Verificar(Lista, medido, Guia).Should().BeNull();
    }

    [Fact]
    public void El_kit_existe_y_lo_usa_al_menos_una_pantalla_migrada()
    {
        var razor = MarcadoRazor.LeerRazorDeLaWeb().ToList();

        razor.Should().Contain(f => f.Ruta == Kit);
        razor.Where(f => f.Ruta != Kit && Regex.IsMatch(LimpiadorDeComentarios.Quitar(f.Contenido, razor: true), @"<DrawerFormulario(?=[\s>/])"))
            .Should().NotBeEmpty("la pantalla dorada migrada es la prueba de que el kit se puede usar de verdad");
    }

    [Theory]
    [InlineData(nameof(DrawerFormulario.HayCambios))]
    [InlineData(nameof(DrawerFormulario.Titulo))]
    [InlineData(nameof(DrawerFormulario.TextoGuardar))]
    [InlineData(nameof(DrawerFormulario.TextoCancelar))]
    public void El_kit_exige_lo_que_el_formulario_artesanal_dejaba_opcional(string parametro)
    {
        var propiedad = typeof(DrawerFormulario).GetProperty(parametro)!;

        propiedad.GetCustomAttribute<ParameterAttribute>().Should().NotBeNull();
        propiedad.GetCustomAttribute<EditorRequiredAttribute>().Should().NotBeNull(
            $"{parametro} obligatorio: RZ2012 con -warnaserror hace que olvidarlo no compile (D-05, D-20, D-30)");
    }

    [Fact]
    public void Ninguna_pantalla_desactiva_el_guardian_del_kit()
    {
        var problemas = new List<string>();

        foreach (var (ruta, contenido) in MarcadoRazor.LeerRazorDeLaWeb().Where(f => f.Ruta != Kit))
            problemas.AddRange(ProblemasDeGuardian(ruta, contenido));

        string.Join(Environment.NewLine, problemas).Should().BeEmpty(
            "HayCambios es el guardián del formulario: una función que devuelve false siempre tira lo escrito sin preguntar " +
            "(solo se tolera en un cuerpo que sin duda no tiene campos)");
    }

    private static IEnumerable<string> ProblemasDeGuardian(string ruta, string contenido)
    {
        var texto = LimpiadorDeComentarios.Quitar(contenido, razor: true);
        foreach (var kit in MarcadoRazor.Elementos(texto, @"(?:[A-Za-z_]\w*\.)*DrawerFormulario"))
        {
            if (GuardianReal(kit.Apertura)) continue;
            if (GuardianInerte(kit.Apertura) && CuerpoSinCamposSinDuda(contenido, texto, kit)) continue;
            yield return $"{ruta}: <DrawerFormulario> sin HayCambios real (falta, o es un literal que nunca pregunta en un Drawer con campos o cuyo cuerpo no se puede declarar sin campos)";
        }
    }

    /// <summary>
    /// Falla hacia lo cerrado: el elemento no puede llevar ninguna marca de comentario en el fuente sin limpiar (el limpiador no respeta comillas al
    /// quitar <c>&lt;!-- … --&gt;</c> y dentro de un <c>@if</c> lee <c>//</c> y <c>/*</c> como C#: así ninguna de las dos lecturas esconde nada), la
    /// apertura no puede pasar fragmentos y el cuerpo limpio (sin los <c>@* *@</c>) tiene que ser entero de la lista cerrada.
    /// </summary>
    private static bool CuerpoSinCamposSinDuda(string contenido, string texto, MarcadoRazor.Elemento kit)
    {
        if (kit.Autocerrado || AperturaOpaca.IsMatch(kit.Apertura)) return false;
        if (!texto[kit.Inicio..kit.Fin].EndsWith($"</{kit.Nombre}>", StringComparison.Ordinal)) return false;

        var brutos = MarcadoRazor.Elementos(contenido, Regex.Escape(kit.Nombre)).Where(e => e.Apertura == kit.Apertura).ToList();
        if (brutos.Count == 0 || brutos.Any(e => MarcasDeComentario.Any(c => contenido[e.Inicio..e.Fin].Contains(c, StringComparison.Ordinal))))
            return false;

        // Sobre el texto limpio: un @inject comentado no cuenta.
        if (kit.Cuerpo.Contains("@Textos", StringComparison.Ordinal) && !LocalizadorTextos.IsMatch(texto)) return false;
        return CuerpoDeListaCerrada(kit.Cuerpo);
    }

    /// <summary>
    /// Recorre el cuerpo token a token y solo admite la lista cerrada: apertura y cierre de presentación (emparejados), texto plano, <c>@Textos["literal"]</c>,
    /// <c>@((MarkupString)X.CuerpoHtml)</c> y <c>@if (Identificador) {</c>. Dentro de las llaves de un <c>@if</c> (código para Razor) solo caben
    /// blancos, etiquetas de presentación y la llave que lo cierra. Cualquier otra cosa devuelve <c>false</c>.
    /// </summary>
    private static bool CuerpoDeListaCerrada(string cuerpo)
    {
        var pila = new Stack<string>(); // etiquetas abiertas, y «{» por cada @if abierto
        var i = 0;
        while (i < cuerpo.Length)
        {
            var enCodigo = pila.TryPeek(out var cima) && cima == "{";
            Match m;
            if ((m = AperturaDePresentacion.Match(cuerpo, i)).Success)
            {
                if (m.Groups[2].Value != "/" && m.Groups[1].Value != "br") pila.Push(m.Groups[1].Value);
            }
            else if ((m = CierreDePresentacion.Match(cuerpo, i)).Success)
            {
                if (!pila.TryPop(out var abierta) || abierta != m.Groups[1].Value) return false;
            }
            else if (enCodigo && cuerpo[i] == '}')
            {
                pila.Pop();
                i++;
                continue;
            }
            else if (!(m = (enCodigo ? Blanco : TextoPlano).Match(cuerpo, i)).Success)
            {
                if (enCodigo) return false;
                if ((m = AperturaDeIf.Match(cuerpo, i)).Success) pila.Push("{");
                else if (!(m = ExpresionPermitida.Match(cuerpo, i)).Success) return false;
            }

            i += m.Length;
        }

        return pila.Count == 0;
    }

    /// <summary>
    /// La lista <see cref="Campos"/> es de nombres: un componente de campo nuevo en el sistema de diseño que no figure en ella
    /// haría invisibles a este detector (y al de <c>DrawerYModalConCamposPreguntanAlDescartarTests</c>) los Drawer que lo usen.
    /// </summary>
    [Fact]
    public void Todo_componente_de_campo_del_sistema_de_diseno_esta_en_la_lista_de_campos()
    {
        var diseno = Path.Combine(MarcadoRazor.RaizDelRepositorio(), "src", "CaeManager.Web", "Components", "DesignSystem");
        var conocidos = Campos.Split('|').ToHashSet(StringComparer.Ordinal);

        var campos = Directory.EnumerateFiles(diseno, "*.razor")
            .Select(Path.GetFileNameWithoutExtension)
            .Where(n => n!.StartsWith("Campo", StringComparison.Ordinal) || n.StartsWith("Selector", StringComparison.Ordinal))
            .ToList();

        campos.Should().HaveCountGreaterThan(5, "había 6 al escribirlo (CampoTexto, CampoSelect, CampoTextarea, CampoBuscarSelect, SelectorEntidad, SelectorMultiple); si baja, dejó de mirar");
        campos.Where(n => !conocidos.Contains(n!)).Should().BeEmpty(
            "un componente de campo nuevo se añade a Campos de este test y del de DrawerYModalConCamposPreguntanAlDescartarTests");
    }

    [Fact]
    public void Ninguna_pantalla_escribe_a_mano_el_aviso_del_formulario_dentro_del_kit()
    {
        var problemas = new List<string>();

        foreach (var (ruta, contenido) in MarcadoRazor.LeerRazorDeLaWeb().Where(f => f.Ruta != Kit))
            problemas.AddRange(AvisosAMano(ruta, contenido));

        string.Join(Environment.NewLine, problemas).Should().BeEmpty(
            "el aviso del formulario es MensajeError del kit: escrito a mano dentro del cuerpo se va con el desplazamiento y no se ve (D-20)");
    }

    private static IEnumerable<string> AvisosAMano(string ruta, string contenido)
    {
        var texto = LimpiadorDeComentarios.Quitar(contenido, razor: true);
        foreach (var kit in MarcadoRazor.Elementos(texto, "DrawerFormulario").Where(e => !e.Autocerrado))
        {
            if (Regex.IsMatch(kit.Cuerpo, @"alerta-formulario|role\s*=\s*""alert""|<AvisoFormulario(?=[\s/>])"))
                yield return $"{ruta}#DrawerFormulario{kit.Ordinal}: aviso escrito a mano (alerta-formulario, role=\"alert\" o <AvisoFormulario>) dentro del kit; usa MensajeError";
        }
    }

    /// <summary>Control positivo de las dos medidas, con fuentes sintéticas y nunca con una entrada de la lista.</summary>
    [Fact]
    public void Las_medidas_ven_lo_que_vigilan_y_no_lo_parecido()
    {
        const string artesanal = "<Drawer Visible=\"v\"><ChildContent><CampoTexto Valor=\"x\" /></ChildContent></Drawer>";
        MedirFueraDelKit([("a.razor", artesanal)]).Should().ContainSingle().Which.Key.Should().Be(new Ubicacion("a.razor", "Drawer"));
        MedirFueraDelKit([("a.razor", artesanal + artesanal)]).Should().ContainSingle().Which.Value.Should().Be(2);

        MedirFueraDelKit([("a.razor", "<Drawer Visible=\"v\"><p>solo lectura</p></Drawer>")]).Should().BeEmpty("sin campos no es un formulario");
        MedirFueraDelKit([("a.razor", "<DrawerFormulario Visible=\"v\"><CampoTexto Valor=\"x\" /></DrawerFormulario>")]).Should().BeEmpty(
            "<DrawerFormulario> es el kit, no un Drawer artesanal");
        MedirFueraDelKit([("a.razor", "@* <Drawer><CampoTexto /></Drawer> *@")]).Should().BeEmpty("un comentario de Razor no cuenta");
        MedirFueraDelKit([("a.razor", "<Drawer><input type=\"hidden\" /></Drawer>")]).Should().BeEmpty("un hidden no es un campo");
        MedirFueraDelKit([("a.razor", "<Drawer><Modal><CampoTexto /></Modal></Drawer>")]).Should().BeEmpty(
            "el campo es del Modal más interior, que este test no vigila");
        MedirFueraDelKit([("a.razor", "<Drawer><ModalFormulario><CampoTexto Valor=\"x\" /></ModalFormulario></Drawer>")]).Should().BeEmpty(
            "el campo es del ModalFormulario más interior, que vigila FormulariosEnModalUsanElKitTests");
        MedirFueraDelKit([(Kit, artesanal)]).Should().BeEmpty("el propio kit monta el Drawer");

        AvisosAMano("a.razor", "<DrawerFormulario><div class=\"alerta-formulario\" role=\"alert\">x</div></DrawerFormulario>").Should().ContainSingle();
        AvisosAMano("a.razor", "<DrawerFormulario><p role=\"alert\">x</p></DrawerFormulario>").Should().ContainSingle();
        AvisosAMano("a.razor", "<DrawerFormulario><AvisoFormulario Mensaje=\"@x\" /></DrawerFormulario>").Should().ContainSingle(
            "el AvisoFormulario dentro del cuerpo reintroduce el aviso que se va con el desplazamiento");
        AvisosAMano("a.razor", "<DrawerFormulario><CampoTexto MensajeError=\"x\" /></DrawerFormulario>").Should().BeEmpty("el error de un campo lo pinta el campo");
        AvisosAMano("a.razor", "<div role=\"alert\">fuera</div><DrawerFormulario><CampoTexto /></DrawerFormulario>").Should().BeEmpty("fuera del kit no es de este test");

        GuardianReal("<DrawerFormulario HayCambios=\"() => HayCambiosAlta\" Visible=\"v\">").Should().BeTrue();
        GuardianReal("<DrawerFormulario HayCambios=\"() => false\" Visible=\"v\">").Should().BeFalse();
        GuardianReal("<DrawerFormulario Visible=\"v\">").Should().BeFalse();
    }

    private const string Buzones = "src/CaeManager.Web/Features/Integraciones/Pages/Buzones.razor";
    private const string ConLocalizador = "@inject IStringLocalizer<T> Textos\n";
    private const string InerteAbre = "<DrawerFormulario HayCambios=\"() => false\" Visible=\"v\">";
    private const string InerteCierra = "</DrawerFormulario>";

    /// <summary>El cajón de acuse de Buzones es el caso real que la tolerancia existe para cubrir: se lee del fichero, no se copia.</summary>
    [Fact]
    public void El_cajon_de_acuse_de_Buzones_se_tolera_leido_del_fichero()
    {
        var (ruta, contenido) = MarcadoRazor.LeerRazorDeLaWeb().Single(f => f.Ruta == Buzones);
        var texto = LimpiadorDeComentarios.Quitar(contenido, razor: true);

        MarcadoRazor.Elementos(texto, "DrawerFormulario").Where(k => GuardianInerte(k.Apertura)).Should().ContainSingle(
            "control positivo: el cajón de acuse es el único DrawerFormulario de Buzones con HayCambios=\"() => false\"; si no se ve, el test no mira nada")
            .Which.Cuerpo.Should().Contain("CajonAcuse").And.Contain("MarkupString").And.Contain("@if");
        ProblemasDeGuardian(ruta, contenido).Should().BeEmpty("el cuerpo del cajón de acuse es entero de la lista cerrada");
    }

    /// <summary>Cada forma de la lista cerrada, por separado y combinada, se tolera.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("Texto plano, sin nada más.")]
    [InlineData("<p>@Textos[\"x\"]</p>")]
    [InlineData("<div class=\"r\" role=\"group\" aria-label=\"@Textos[\"t\"]\" data-testid=\"d\"><b>t</b><ul><li>@Textos[\"a\"]</li></ul></div>")]
    [InlineData("<p role=\"status\">@Textos[\"a\"]</p>")]
    [InlineData("<p>@((MarkupString)Plantilla.CuerpoHtml)</p>")]
    [InlineData("<div>@((MarkupString)A.B.Plantilla.CuerpoHtml)</div>")]
    [InlineData("@if (Mostrar) { <p>y</p> }")]
    [InlineData("@if (A)\n{\n    <div>@if (B) { <p>@Textos[\"z\"]</p> }</div>\n}")]
    [InlineData("<p>a</p>@* comentario de Razor *@<br /><br>")]
    public void El_guardian_inerte_se_tolera_en_un_cuerpo_de_la_lista_cerrada(string cuerpo) =>
        ProblemasDeGuardian("a.razor", ConLocalizador + InerteAbre + cuerpo + InerteCierra).Should().BeEmpty();

    [Fact]
    public void Toda_etiqueta_de_la_lista_cerrada_se_tolera()
    {
        foreach (var tag in TagsDePresentacion)
            ProblemasDeGuardian("a.razor", InerteAbre + (tag == "br" ? "<br />" : $"<{tag} class=\"c\">t</{tag}>") + InerteCierra).Should().BeEmpty(tag);
    }

    /// <summary>Ante la duda, el literal inerte sigue prohibido: todo lo que no es de la lista cerrada es problema.</summary>
    [Theory]
    // Campos y etiquetas fuera de la lista.
    [InlineData("<input value=\"hidden\">", "un input no es de la lista, diga lo que diga su valor")]
    [InlineData("<input type=\"hidden\" value=\"x\" />", "tampoco el hidden de verdad")]
    [InlineData("<div><input type=\"text\" /></div>", "un campo crudo")]
    [InlineData("<InputText @bind-Value=\"_x\" />", "un componente de campo")]
    [InlineData("<CampoTexto Valor=\"x\" />", "un componente de campo del sistema de diseño")]
    [InlineData("<MiEditor />", "un componente desconocido puede pintar campos")]
    [InlineData("<Div><p>t</p></Div>", "con mayúscula es un componente")]
    [InlineData("<button>x</button>", "fuera de la lista")]
    [InlineData("<form></form>", "fuera de la lista")]
    [InlineData("<label for=\"a\">x</label>", "fuera de la lista")]
    [InlineData("<textarea></textarea>", "fuera de la lista")]
    [InlineData("<select></select>", "fuera de la lista")]
    [InlineData("<a href=\"x\">x</a>", "fuera de la lista")]
    [InlineData("<text>x</text>", "la etiqueta text de Razor tampoco")]
    // Comentarios, mirados en el fuente sin limpiar.
    [InlineData("<p title=\"<!-- \"></p><input type=\"text\" /><p title=\" -->\">t</p>", "un <!-- dentro de un atributo esconde el input al limpiador")]
    [InlineData("<!-- <input type=\"text\" /> -->", "cualquier <!-- se rechaza")]
    [InlineData("@if (B) { <p>a // <input type=\"text\" /></p> }", "un // dentro de un @if esconde el resto de la línea al limpiador")]
    [InlineData("@if (B) { <p>a /* <input type=\"text\" /> */</p> }", "un /* dentro de un @if esconde lo que sigue al limpiador")]
    // Expresiones fuera de las tres formas.
    [InlineData("<p>@campos</p>", "un alias de RenderFragment")]
    [InlineData("@context", "el contexto de un fragmento con parámetro")]
    [InlineData("@if (B) { <div>@campos</div> }", "un alias dentro de un @if")]
    [InlineData("@ChildContent", "un ChildContent")]
    [InlineData("@this.ChildContent", "`this.` no cambia nada")]
    [InlineData("@foreach (var f in _fragmentos) { @f }", "un @foreach")]
    [InlineData("@(Algo)", "una expresión explícita que no es la forma exacta")]
    [InlineData("@(mostrar ? ChildContent : null)", "una expresión explícita")]
    [InlineData("@((MarkupString)Html)", "MarkupString sin la forma X.CuerpoHtml")]
    [InlineData("@((MarkupString)X.Otro)", "MarkupString de otro miembro")]
    [InlineData("@((MarkupString)X.CuerpoHtml())", "una llamada dentro de la forma")]
    [InlineData("<p>@Textos[\"x\"].Value</p>", "@Textos[\"literal\"] prolongado")]
    [InlineData("<p>@Textos[Clave]</p>", "@Textos con clave no literal")]
    [InlineData("@await ObtenerCuerpoAsync()", "una llamada")]
    [InlineData("@RenderCuerpo()", "una llamada puede devolver un fragmento")]
    [InlineData("@{ var x = 1; }<p>t</p>", "un bloque de código")]
    [InlineData("<p>t</p>@code { }", "@code")]
    [InlineData("@:texto", "una línea de texto de Razor")]
    [InlineData("<p>@@campos</p>", "una @ escapada")]
    // Atributos.
    [InlineData("<p class=\"@Clase()\">t</p>", "una llamada en un atributo")]
    [InlineData("<p class=\"@_clase\">t</p>", "una expresión en un atributo")]
    [InlineData("<p title=\"a (b)\">t</p>", "un paréntesis en un atributo, aunque sea literal")]
    [InlineData("<div contenteditable=\"true\">a</div>", "un atributo fuera de la lista")]
    [InlineData("<div style=\"x\">a</div>", "style no es de la lista (CSS puede hacer editable un bloque)")]
    [InlineData("<div onclick=\"x\">a</div>", "un manejador")]
    [InlineData("<ul><li @onclick=\"() => _x = 1\">a</li></ul>", "un manejador de Blazor")]
    [InlineData("<div @bind-algo=\"_x\">a</div>", "un enlace")]
    [InlineData("<span role=\"checkbox\">a</span>", "un role de widget")]
    [InlineData("<div hidden>a</div>", "un atributo sin valor")]
    // Estructura y @if.
    [InlineData("<div><p>t</div></p>", "etiquetas cruzadas")]
    [InlineData("<div>t", "una etiqueta sin cerrar")]
    [InlineData("@if (B) { <p>t</p>", "un @if sin cerrar")]
    [InlineData("<p>t</p> }", "una llave suelta")]
    [InlineData("@if (!B) { <p>t</p> }", "una condición que no es un identificador")]
    [InlineData("@if (B) { <p>t</p> } else { <input type=\"text\" /> }", "un else")]
    [InlineData("@if (B) { foreach (var f in _f) { } }", "código C# dentro de un @if")]
    [InlineData("@if (B) { @Textos[\"x\"] }", "una expresión suelta dentro de un @if")]
    [InlineData("@if (B) { __builder.OpenElement(0, \"input\"); __builder.CloseElement(); }", "código de construcción directo")]
    public void El_guardian_inerte_se_prohibe_ante_la_duda(string cuerpo, string motivo) =>
        ProblemasDeGuardian("a.razor", ConLocalizador + InerteAbre + cuerpo + InerteCierra).Should().ContainSingle(motivo);

    /// <summary>La apertura y el cierre también tienen que dejar ver el cuerpo entero; el guardián real y el ausente no cambian.</summary>
    [Fact]
    public void El_guardian_inerte_se_prohibe_si_la_apertura_o_el_cierre_no_dejan_ver_el_cuerpo()
    {
        static int Problemas(string razor) => ProblemasDeGuardian("a.razor", ConLocalizador + razor).Count();

        Problemas(InerteAbre + "<p>t</p>" + InerteCierra).Should().Be(0, "control: el mismo cuerpo con una apertura limpia se tolera");
        ProblemasDeGuardian("a.razor", InerteAbre + "<p>@Textos[\"x\"]</p>" + InerteCierra).Should().ContainSingle(
            "sin @inject IStringLocalizer, Textos puede ser cualquier cosa (un diccionario de fragmentos)");
        ProblemasDeGuardian("a.razor", "@*\n@inject IStringLocalizer<T> Textos\n*@\n" + InerteAbre + "<p>@Textos[\"x\"]</p>" + InerteCierra).Should().ContainSingle(
            "un @inject comentado no inyecta nada");
        Problemas("<DrawerFormulario HayCambios=\"() => false\" Titulo=\"https://x\" Visible=\"v\"><p>t</p></DrawerFormulario>").Should().Be(1,
            "un // en el elemento, también en la apertura, se rechaza sin mirar más");
        Problemas("<CaeManager.Web.Components.DesignSystem.DrawerFormulario HayCambios=\"() => false\"><CampoTexto /></CaeManager.Web.Components.DesignSystem.DrawerFormulario>")
            .Should().Be(1, "el nombre completo del componente también se vigila");
        // Un RenderFragment del kit pasado por atributo trae contenido que el cuerpo no deja ver (el kit tiene PieExtra, PieIzquierda…).
        ParametrosDeFragmentoDelKit.Should().Contain("ChildContent").And.Contain("PieExtra", "la reflexión sobre el kit tiene que ver sus fragmentos");
        Problemas("<DrawerFormulario HayCambios=\"() => false\" PieExtra=\"@f\" Visible=\"v\"><p>t</p></DrawerFormulario>").Should().Be(1);
        Problemas("<DrawerFormulario HayCambios=\"() => false\" pieextra=\"@f\" Visible=\"v\"><p>t</p></DrawerFormulario>").Should().Be(1,
            "el emparejamiento de parámetros de Blazor no distingue mayúsculas");
        Problemas("<DrawerFormulario HayCambios=\"() => false\" ChildContent=\"@f\" Visible=\"v\"><p>t</p></DrawerFormulario>").Should().Be(1);
        Problemas("<DrawerFormulario HayCambios=\"() => false\" @attributes=\"_extra\" Visible=\"v\"><p>t</p></DrawerFormulario>").Should().Be(1);
        Problemas(InerteAbre + "<p>t</p>").Should().Be(1, "sin cierre localizable no se sabe dónde acaba el cuerpo");
        Problemas("<DrawerFormulario HayCambios=\"() => false\" Visible=\"v\" />").Should().Be(1, "autocerrado: el cuerpo no está a la vista");
        Problemas("<DrawerFormulario HayCambios=\"() => false\" ChildContent=\"@f\" Visible=\"v\" />").Should().Be(1);

        Problemas("<DrawerFormulario HayCambios=\"() => Sucio\" Visible=\"v\"><CampoTexto /></DrawerFormulario>").Should().Be(0, "el guardián real no cambia");
        Problemas("<DrawerFormulario Visible=\"v\"><p>t</p></DrawerFormulario>").Should().Be(1, "un HayCambios ausente se prohíbe siempre");
    }

    private static Dictionary<Ubicacion, int> MedirFueraDelKit(IEnumerable<(string Ruta, string Contenido)> ficheros)
    {
        var medido = new Dictionary<Ubicacion, int>();

        foreach (var (ruta, contenido) in ficheros.Where(f => f.Ruta != Kit))
        {
            var texto = LimpiadorDeComentarios.Quitar(contenido, razor: true);
            var contenedores = MarcadoRazor.Elementos(texto, Contenedores).Where(e => !e.Autocerrado).ToList();
            var conCampos = new HashSet<MarcadoRazor.Elemento>();

            foreach (var campo in MarcadoRazor.Aperturas(texto, Campos).Where(a => !EsInputOculto(a)))
            {
                var dueno = contenedores
                    .Where(c => c.Inicio < campo.Inicio && campo.Inicio < c.Fin)
                    .OrderByDescending(c => c.Inicio)
                    .FirstOrDefault();
                if (dueno is { Nombre: "Drawer" })
                    conCampos.Add(dueno);
            }

            if (conCampos.Count > 0)
                medido[new Ubicacion(ruta, "Drawer")] = conCampos.Count;
        }

        return medido;
    }

    private static bool EsInputOculto(MarcadoRazor.Apertura a) =>
        a.Nombre == "input" && Regex.IsMatch(a.Texto, @"\btype\s*=\s*""hidden""");

    private static bool ValorDeHayCambios(string apertura, out string valor)
    {
        var m = AtributoHayCambios.Match(apertura);
        valor = m.Success
            ? Regex.Replace(MarcadoRazor.ValorDeComillas(apertura, m.Index + m.Length), @"\s+", string.Empty).TrimStart('@')
            : string.Empty;
        return m.Success;
    }

    private static bool GuardianReal(string apertura) =>
        ValorDeHayCambios(apertura, out var valor) && !GuardianesInertes.Contains(valor);

    /// <summary>Un <c>HayCambios</c> presente cuyo valor es un literal que nunca pregunta (distinto de uno ausente).</summary>
    private static bool GuardianInerte(string apertura) =>
        ValorDeHayCambios(apertura, out var valor) && GuardianesInertes.Contains(valor);
}
