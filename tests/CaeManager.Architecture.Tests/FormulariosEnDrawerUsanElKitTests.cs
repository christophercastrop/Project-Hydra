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
/// El literal inerte solo se tolera si el cuerpo es, sin duda posible, marcado HTML de texto y presentación
/// (<c>p</c>, <c>div</c>, <c>ul</c>, <c>li</c>, <c>b</c>, <c>span</c>…), expresiones <c>@</c> y, como mucho, <c>&lt;input type="hidden"&gt;</c>:
/// el cajón sin campos (reglas y texto fijo, con una acción de guardar) no tiene nada escrito que cerrar pueda tirar. <b>Falla hacia lo cerrado:</b>
/// un componente (cualquier etiqueta con mayúscula), una etiqueta HTML fuera de esa lista, una referencia a un <c>RenderFragment</c> o a
/// <c>ChildContent</c>, un código que no es marcado ni expresión sencilla (<c>@{ }</c>, <c>@foreach</c>, <c>__builder</c>, llamadas <c>@F(x)</c>), un
/// <c>@bind</c>/<c>@onXxx</c>/<c>contenteditable</c>/<c>role</c> de widget sobre una etiqueta de presentación, un parámetro <c>RenderFragment</c>
/// del kit o un <c>@attributes</c> en la apertura, un <c>&lt;DrawerFormulario /&gt;</c> autocerrado o una apertura sin cierre localizable
/// siguen siendo problema, porque no se puede decidir que no hay campos. Hueco declarado: un <c>RenderFragment</c> heredado o declarado en otro
/// fichero (code-behind) y nombrado en el cuerpo sin que el fichero lo declare no se ve.</item>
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

    // Cuerpo «sin campos sin duda» (ver CuerpoSinCamposSinDuda): lo que no está en esta lista no se puede declarar sin campos.
    private static readonly HashSet<string> TagsDePresentacion = new(StringComparer.Ordinal)
    {
        "p", "div", "span", "ul", "ol", "li", "b", "i", "em", "strong", "small", "br", "hr", "h1", "h2", "h3", "h4", "h5", "h6", "dl", "dt", "dd",
    };
    private static readonly Regex EtiquetaAbierta = new(@"<([A-Za-z][\w:.-]*)", RegexOptions.Compiled);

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
        @"(?<![\w-])(?:" + string.Join("|", ParametrosDeFragmentoDelKit) + @")\s*=|@attributes\b", RegexOptions.Compiled);

    // Marcado que, sobre una etiqueta «de presentación», la convierte en un control con estado (elección hecha y no enviada) o pinta
    // contenido que no se ve: @bind, @onXxx, contenteditable, un role de widget editable, @attributes.
    private static readonly Regex EstadoSobreMarcado = new(
        @"@bind\b|@bind-|@on\w+|@attributes\b|contenteditable|\brole\s*=\s*['""]?(?:textbox|checkbox|radio|switch|combobox|listbox|option|slider|spinbutton|searchbox|menuitemcheckbox|menuitemradio)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // Código que no es marcado ni expresión sencilla: __builder, bloques, @foreach/@for/@while/@switch…, llamadas y expresiones con paréntesis
    // (salvo @if y el @((MarkupString)Nombre.Cualificado) del texto constante): pueden pintar un fragmento o un componente que no se ve aquí.
    private static readonly Regex CodigoEnElCuerpo = new(
        @"__builder|@\{|@(?:code|functions|foreach|for|while|do|switch|lock|using|inject|implements|inherits)\b|@(?!if\b|else\b)[A-Za-z_][\w.?]*\s*\(|@\((?!\(MarkupString\)[\w.]+\))",
        RegexOptions.Compiled);

    // RenderFragment declarados en el propio fichero (campo, propiedad o parámetro): una referencia a ellos en el cuerpo es un fragmento.
    private static readonly Regex FragmentoDeclarado = new(@"RenderFragment(?:<[^>]*>)?\??\s+(\w+)", RegexOptions.Compiled);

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
        foreach (var kit in MarcadoRazor.Elementos(texto, "DrawerFormulario"))
        {
            if (GuardianReal(kit.Apertura)) continue;
            if (GuardianInerte(kit.Apertura) && CuerpoSinCamposSinDuda(texto, kit)) continue;
            yield return $"{ruta}: <DrawerFormulario> sin HayCambios real (falta, o es un literal que nunca pregunta en un Drawer con campos o cuyo cuerpo no se puede declarar sin campos)";
        }
    }

    /// <summary>
    /// Falla hacia lo cerrado: solo es «sin campos» un cuerpo que se puede leer entero y es marcado HTML de presentación y
    /// expresiones <c>@</c>. Cualquier cosa que no se pueda decidir (componente, etiqueta fuera de lista, fragmento, bloque de código,
    /// autocerrado, falta de cierre) devuelve <c>false</c>.
    /// </summary>
    private static bool CuerpoSinCamposSinDuda(string texto, MarcadoRazor.Elemento kit)
    {
        if (kit.Autocerrado) return false;
        if (!texto[kit.Inicio..kit.Fin].EndsWith("</DrawerFormulario>", StringComparison.Ordinal)) return false;
        if (AperturaOpaca.IsMatch(kit.Apertura)) return false;

        var cuerpo = kit.Cuerpo;
        if (CodigoEnElCuerpo.IsMatch(cuerpo) || EstadoSobreMarcado.IsMatch(cuerpo)) return false;

        // Un fragmento declarado en el propio fichero, o un nombre típico de fragmento, nombrado en cualquier parte del cuerpo.
        var fragmentos = FragmentoDeclarado.Matches(texto).Select(m => m.Groups[1].Value).Append("ChildContent").Distinct();
        if (fragmentos.Any(f => Regex.IsMatch(cuerpo, $@"(?<![\w.]){Regex.Escape(f)}\b"))) return false;

        foreach (Match m in EtiquetaAbierta.Matches(cuerpo))
        {
            var nombre = m.Groups[1].Value;
            if (TagsDePresentacion.Contains(nombre)) continue;
            if (nombre == "input")
            {
                var apertura = cuerpo[m.Index..(MarcadoRazor.FinDeEtiqueta(cuerpo, m.Index + m.Length) + 1)];
                // Sin comillas simples: `type="hidden"` dentro de otro atributo no lo hace oculto.
                if (!apertura.Contains('\'') && EsInputOculto(new MarcadoRazor.Apertura(nombre, m.Index, apertura))) continue;
            }

            return false;
        }

        return true;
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

    /// <summary>El literal inerte solo se tolera en un cuerpo que sin duda no tiene campos; ante la duda, es problema.</summary>
    [Fact]
    public void El_guardian_inerte_solo_se_tolera_en_un_cuerpo_sin_campos_sin_duda()
    {
        static int Problemas(string razor) => ProblemasDeGuardian("a.razor", razor).Count();
        const string Inerte = "<DrawerFormulario HayCambios=\"() => false\" Visible=\"v\">";
        const string Cierre = "</DrawerFormulario>";

        // Con campo: problema.
        Problemas(Inerte + "<CampoTexto Valor=\"x\" />" + Cierre).Should().Be(1);
        Problemas(Inerte + "<div><input type=\"text\" /></div>" + Cierre).Should().Be(1);
        // Sin campos, texto y presentación: no es problema.
        Problemas(Inerte + "<p>@Textos[\"x\"]</p><div class=\"r\"><b>t</b><ul><li>@a</li></ul></div>@if (b) { <p>y</p> }" + Cierre).Should().Be(0);
        Problemas(Inerte + Cierre).Should().Be(0);
        Problemas(Inerte + "<p>@((MarkupString)Constante.Html)</p>" + Cierre).Should().Be(0);
        // Un hidden no es campo (mismo criterio que MedirFueraDelKit).
        Problemas(Inerte + "<input type=\"hidden\" value=\"x\" /><p>t</p>" + Cierre).Should().Be(0);

        // Ambiguos: siguen siendo problema.
        Problemas(Inerte + "<MiEditor Valor=\"x\" />" + Cierre).Should().Be(1, "un componente desconocido puede pintar campos");
        Problemas(Inerte + "<p>t</p>@ChildContent" + Cierre).Should().Be(1, "un ChildContent puede traer campos");
        Problemas(Inerte + "@Formulario" + Cierre + "@code { [Parameter] public RenderFragment? Formulario { get; set; } }").Should().Be(1, "un RenderFragment declarado en el fichero puede traer campos, se llame como se llame");
        Problemas(Inerte + "@(mostrar ? ChildContent : null)" + Cierre).Should().Be(1, "el espacio dentro de la expresión no esconde el fragmento");
        Problemas(Inerte + "@RenderCuerpo()" + Cierre).Should().Be(1, "una llamada puede devolver un fragmento");
        Problemas(Inerte + "@foreach (var f in _fragmentos) { @f }" + Cierre).Should().Be(1);
        Problemas(Inerte + "@if (b) { __builder.OpenElement(0, \"input\"); __builder.CloseElement(); }" + Cierre).Should().Be(1, "código de construcción directo");
        Problemas(Inerte + "@{ var x = 1; }<p>t</p>" + Cierre).Should().Be(1, "un bloque de código no se lee");
        Problemas(Inerte + "<p>t</p>@code { }" + Cierre).Should().Be(1);
        Problemas(Inerte + "<p>t</p>").Should().Be(1, "sin cierre localizable no se sabe dónde acaba el cuerpo");
        Problemas("<DrawerFormulario HayCambios=\"() => false\" Visible=\"v\" />").Should().Be(1, "autocerrado: el cuerpo no está a la vista");
        Problemas("<DrawerFormulario HayCambios=\"() => false\" ChildContent=\"@f\" Visible=\"v\" />").Should().Be(1);
        // Un RenderFragment del kit pasado por atributo trae contenido que el cuerpo no deja ver (el kit tiene PieExtra, PieIzquierda…).
        ParametrosDeFragmentoDelKit.Should().Contain("ChildContent").And.Contain("PieExtra", "la reflexión sobre el kit tiene que ver sus fragmentos");
        Problemas("<DrawerFormulario HayCambios=\"() => false\" PieExtra=\"@f\" Visible=\"v\"><p>t</p></DrawerFormulario>").Should().Be(1);
        Problemas("<DrawerFormulario HayCambios=\"() => false\" @attributes=\"_extra\" Visible=\"v\"><p>t</p></DrawerFormulario>").Should().Be(1);
        // Estado editable sobre etiquetas de presentación: una elección hecha y no enviada.
        Problemas(Inerte + "<ul><li @onclick=\"() => _x = 1\">a</li></ul>" + Cierre).Should().Be(1);
        Problemas(Inerte + "<div contenteditable=\"true\">a</div>" + Cierre).Should().Be(1);
        Problemas(Inerte + "<span role=\"checkbox\">a</span>" + Cierre).Should().Be(1);
        Problemas(Inerte + "<div @bind-algo=\"_x\">a</div>" + Cierre).Should().Be(1);
        Problemas(Inerte + "<p role=\"status\">@a</p>" + Cierre).Should().Be(0, "un role que no es de widget editable no cuenta");
        // El hidden no se deja engañar.
        Problemas(Inerte + "<input data-x='type=\"hidden\"' type=\"text\" />" + Cierre).Should().Be(1);
        Problemas(Inerte + "<input type=\"hidden\" @attributes=\"_extra\" />" + Cierre).Should().Be(1);
        Problemas(Inerte + "<button>x</button>" + Cierre).Should().Be(1, "una etiqueta fuera de la lista de presentación no se puede declarar sin campos");
        Problemas(Inerte + "<Div><p>t</p></Div>" + Cierre).Should().Be(1, "con mayúscula es un componente");

        // El guardián real y el HayCambios ausente no cambian.
        Problemas("<DrawerFormulario HayCambios=\"() => Sucio\" Visible=\"v\"><CampoTexto /></DrawerFormulario>").Should().Be(0);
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
