using System.Text.RegularExpressions;
using FluentAssertions;

namespace CaeManager.Web.Tests;

/// <summary>
/// Requerimientos y carnés (Empresa contratista) y los listados de Empresas contratistas y de Centros en huecos estrechos: cada fila se recoloca como
/// una ficha con la acción en la primera línea, para que «Gestionar» y el botón de la ficha no queden fuera. bUnit no aplica
/// CSS: estos tests leen el fichero y fijan las reglas; cómo las pinta un navegador no lo comprueban.
/// </summary>
public class ListasInboundEnMovilCssTests
{
    private const string Movil = "max-width: 767px";

    private static string Css(params string[] ruta) => LeerWeb(["Features", "Inbound", .. ruta]);

    private static string LeerWeb(params string[] ruta)
    {
        var directorio = new DirectoryInfo(AppContext.BaseDirectory);
        while (directorio is not null && !File.Exists(Path.Combine(directorio.FullName, "CaeManager.slnx")))
            directorio = directorio.Parent;

        directorio.Should().NotBeNull("hay que encontrar la raíz del repositorio para leer el CSS");
        return File.ReadAllText(Path.Combine([directorio!.FullName, "src", "CaeManager.Web", .. ruta]));
    }

    private static string Requerimientos() => Css("TenantTec", "Pages", "Requerimientos.razor.css");

    private static string Credenciales() => Css("TenantTec", "Pages", "Credenciales.razor.css");

    private static string Empresas() => Css("EmpresaContratista", "Pages", "EmpresasContratistas.razor.css");

    private const string HuecoEstrecho = "max-width: 739px";

    private static string Centros() => Css("CentroInbound", "Pages", "CentrosInbound.razor.css");

    private static string Bloque(string css, string condicion, string regla = "@media")
    {
        var inicio = css.IndexOf($"{regla} ({condicion}) {{", StringComparison.Ordinal);
        inicio.Should().BeGreaterThanOrEqualTo(0, $"debe existir el bloque {regla} ({condicion})");
        var abre = css.IndexOf('{', inicio);
        var nivel = 0;
        for (var i = abre; i < css.Length; i++)
        {
            if (css[i] == '{') nivel++;
            else if (css[i] == '}' && --nivel == 0) return css[(abre + 1)..i];
        }

        throw new InvalidOperationException($"El bloque {regla} ({condicion}) no cierra.");
    }

    private static string Regla(string bloque, string selector)
    {
        var m = Regex.Match(bloque, Regex.Escape(selector) + @"\s*\{([^}]*)\}");
        m.Success.Should().BeTrue($"debe existir la regla «{selector}»");
        return m.Groups[1].Value;
    }

    [Fact]
    public void La_tabla_apilable_conserva_el_estado_a_la_vista_con_el_menu_y_el_panel_abiertos()
    {
        // A 1024 px de ventana el hueco de Trabajadores puede ser menor de 640 px.
        var css = Regex.Replace(LeerWeb("wwwroot", "css", "lista-design.css"), @"\s+", " ");
        const string tabla = "table.tabla-apilada-movil.tabla-apilada-movil";
        const string marco = ".lista-design.lista-design .tarjeta-listado-contenido";
        Regla(css, ".tarjeta-listado:has(table.tabla-apilada-movil), div:not(.tarjeta-listado *):has(> table.tabla-apilada-movil)")
            .Should().Contain("container: tabla-apilada / inline-size;");
        Regla(css, "table.tabla-apilada-movil").Should().Contain("overflow-wrap: anywhere;");

        var ficha = Bloque(css, "max-width: 640px", "@container tabla-apilada");
        Regla(ficha, $"{marco} > table.tabla-apilada-movil, {marco} > *:has(table.tabla-apilada-movil)")
            .Should().Contain("min-width: 0;");
        Regla(ficha, $"{marco}:has(table.tabla-apilada-movil)").Should().Contain("overflow: visible;");
        Regla(ficha, $"{tabla} > thead").Should().Contain("position: absolute;").And.NotContain("display: none");
        Regla(ficha, $"{tabla} > tbody > tr").Should().Contain("display: flex;").And.Contain("flex-direction: column;");
        Regla(ficha, $"{tabla} > tbody > tr > td.col-estado, {tabla} > tbody > tr > :is(td, th)").Should()
            .Contain("min-width: 0;").And.Contain("max-width: none;").And.Contain("overflow-wrap: anywhere;");
        Regla(ficha, $"{tabla} > tbody > tr > td.col-estado").Should().Contain("order: 1;");
        Regla(ficha, $"{tabla} > tbody > tr > td[data-rotulo]::before").Should().Contain("content: attr(data-rotulo);");
    }

    [Fact]
    public void La_gestion_apila_el_estado_antes_del_criterio_y_el_archivo_antes_de_las_fechas()
    {
        var css = Css("TenantTec", "Components", "SubirDocumento.razor.css");
        Regla(css, ".sub-gestion").Should().Contain("display: grid;").And.Contain("\"archivo criterio estado\"");
        Regla(Bloque(css, "max-width: 999px"), ".sub-gestion").Should()
            .Contain("grid-template-areas: \"estado\" \"criterio\" \"archivo\" \"fechas\" \"accion\";");
    }

    [Fact]
    public void La_ficha_con_documento_apila_el_visor_y_los_datos_sin_ancho_minimo()
    {
        var movil = Bloque(Css("TenantTec", "Components", "DetalleRequerimiento.razor.css"), Movil);
        Regla(movil, ".det-con-documento").Should().Contain("flex-direction: column;");
        Regla(movil.ReplaceLineEndings("\n"), ".det-visor,\n    .det-lateral")
            .Should().Contain("min-width: 0;").And.Contain("max-width: 100%;");
    }

    [Theory]
    [InlineData("MisContratosAcceso", "mc-tabla")]
    [InlineData("DetalleContratoAccesoTec", "ct-tabla")]
    public void Contratos_y_asignaciones_apilan_todas_las_celdas_incluida_la_accion(string pagina, string tabla)
    {
        var movil = Bloque(Css("TenantTec", "Pages", $"{pagina}.razor.css"), Movil);
        Regla(movil, $".{tabla} thead").Should().Contain("position: absolute;").And.NotContain("display: none");
        Regla(movil, $".{tabla} tbody").Should().Contain("display: block;");
        Regla(movil, $".{tabla} tbody tr").Should().Contain("display: grid;").And.Contain("grid-template-columns: minmax(0, 1fr);");
        Regla(movil, $".{tabla} tbody td").Should().Contain("white-space: normal;").And.Contain("min-width: 0;");
        Regla(movil, $".{tabla} tbody td[data-etiqueta]::before").Should().Contain("content: attr(data-etiqueta);");
        var paginaRazor = Css("TenantTec", "Pages", $"{pagina}.razor");
        paginaRazor.Should().Contain(tabla);
        // La primera celda identifica la ficha y la última contiene la acción. Cada dato
        // intermedio debe llevar en móvil la misma etiqueta que su columna en escritorio.
        var cabeceras = Regex.Matches(paginaRazor, """<th\b[^>]*>@Textos\["(\w+)"\]</th>""")
            .Select(m => m.Groups[1].Value).Skip(1).SkipLast(1).ToArray();
        var etiquetas = Regex.Matches(paginaRazor, """<td\b[^>]*\bdata-etiqueta="@Textos\["(\w+)"\]"[^>]*>""")
            .Select(m => m.Groups[1].Value);
        if (pagina == "DetalleContratoAccesoTec")
            cabeceras.Should().Equal("AcColDocumento", "AcColEmpresa", "AcColAsignacion");
        else
            cabeceras.Should().Equal("McColVigencia", "McColEstado");
        etiquetas.Should().Equal(cabeceras);
    }

    [Fact]
    public void El_buscador_de_asignacion_deja_el_alta_en_otra_linea()
    {
        var css = Css("TenantTec", "Components", "AsignarTrabajadoresDrawer.razor.css");
        Regla(css, ".atd-aviso-info").Should().Contain("border-color: var(--color-border);");
        Regla(css, ".atd-fila").Should().Contain("flex-wrap: wrap;");
        Regla(Bloque(css, Movil), ".atd-fila ::deep .buscador-lista").Should().Contain("flex: 1 1 100%;").And.Contain("min-width: 0;");
    }

    [Theory]
    [InlineData("req-tabla", "req-accion")]
    [InlineData("ec-tabla", "ec-ficha")]
    [InlineData("cr-tabla", "req-accion")]
    [InlineData("cen-tabla", "cen-ficha")]
    public void En_movil_la_fila_es_una_ficha_con_la_accion_en_la_primera_linea(string tabla, string accion)
    {
        var movil = tabla switch
        {
            "req-tabla" => Bloque(Requerimientos(), Movil),
            "cr-tabla" => Bloque(Credenciales(), "max-width: 749px", "@container"),
            "cen-tabla" => Bloque(Centros(), HuecoEstrecho, "@container"),
            _ => Bloque(Empresas(), HuecoEstrecho, "@container"),
        };

        Regla(movil, $".{tabla} thead").Should().Contain("position: absolute;").And.NotContain("display: none",
            "la cabecera se oculta a la vista, no a los lectores de pantalla");
        Regla(movil, $".{tabla} tbody").Should().Contain("display: block;");
        Regla(movil, $".{tabla} tbody tr").Should().Contain("display: grid;").And.Contain("grid-template-columns: minmax(0, 1fr) auto;");
        Regla(movil, $".{tabla} tbody td").Should().Contain("grid-column: 1 / -1;").And.Contain("white-space: normal;",
            "list-page.css pone nowrap a todas las celdas en móvil");
        Regla(movil, $".{tabla} tbody td.{accion}").Should().Contain("grid-column: 2;").And.Contain("grid-row: 1;");
        Regla(movil, $".{tabla} tbody td.col-estado").Should().Contain("width: auto;").And.Contain("max-width: none;",
            "list-page.css fija 200 px a la columna de estado");
    }

    [Theory]
    [InlineData("ec")]
    [InlineData("cen")]
    public void Los_listados_del_panel_se_recolocan_por_el_hueco_que_les_queda_y_no_por_la_ventana(string listado)
    {
        // El menú y el panel de Configuración estrechan el contenido: a 1024 px de ventana un corte por ancho de ventana no
        // saltaba y el botón de la ficha quedaba fuera de la vista.
        var css = listado == "ec" ? Empresas() : Centros();

        Regla(css, $".{listado}-contenedor").Should().Contain("container-type: inline-size;");
        Regla(css, $".lista-design.lista-design .tarjeta-listado-contenido > .{listado}-contenedor").Should().Contain("min-width: 0;");
        Regla(Bloque(css, HuecoEstrecho, "@container"), $".{listado}-tabla tbody td[data-rotulo]::before")
            .Should().Contain("content: attr(data-rotulo)");
        css.Should().NotContain($"@media (max-width");
    }

    [Fact]
    public void Entre_el_movil_y_el_escritorio_Requerimientos_y_los_carnes_estrechan_las_celdas()
    {
        var medio = Bloque(Requerimientos(), "min-width: 768px) and (max-width: 1199px");

        Regex.IsMatch(medio, @"\.req-tabla th,\s*\.req-tabla td\s*\{\s*padding-inline: var\(--space-2\);\s*\}").Should().BeTrue();
        Regex.IsMatch(Bloque(Credenciales(), "min-width: 768px) and (max-width: 1199px"),
            @"\.cr-tabla th,\s*\.cr-tabla td\s*\{\s*padding-inline: var\(--space-2\);\s*\}").Should().BeTrue();
    }
}
