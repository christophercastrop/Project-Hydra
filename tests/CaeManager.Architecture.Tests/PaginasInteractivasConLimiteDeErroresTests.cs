using System.Reflection;
using System.Text.RegularExpressions;
using CaeManager.Architecture.Tests.Soporte;
using CaeManager.Web.Components;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// P1-E1b: toda página con <c>@rendermode InteractiveServer</c> lleva el envoltorio común
/// de errores, en sus dos mitades:
/// <list type="number">
/// <item>hereda de <see cref="PaginaInteractiva"/> (contiene lo que lanza la propia
/// página: ciclo de vida y manejadores) — comprobado por reflexión sobre el ensamblado
/// compilado;</item>
/// <item>envuelve TODO su marcado en <c>&lt;LimiteDeErrores Pagina="this"&gt;</c>
/// (contiene lo que falle al pintar ese marcado y en sus hijos, y muestra el aviso) —
/// comprobado sobre el .razor, porque el marcado no deja rastro en la reflexión.</item>
/// </list>
/// También la pantalla sin ruta que monta una página estática para darle una clave fija
/// (<c>ValidacionDocumento</c>): es la misma raíz de circuito.
/// Sin las dos, una excepción en una página InteractiveServer tumba el circuito: la
/// página es la raíz de su circuito y el límite de MainLayout, estático, no la cubre.
/// </summary>
public class PaginasInteractivasConLimiteDeErroresTests
{
    private const string AperturaLimite = "<LimiteDeErrores Pagina=\"this\">";
    private const string LimiteVacio = "<LimiteDeErrores Pagina=\"this\" />";
    private const string CierreLimite = "</LimiteDeErrores>";

    private static readonly Regex Directiva = new(
        @"^[﻿\s]*@(page|rendermode|attribute|using|inject|inherits|implements|layout|namespace|typeparam|preservewhitespace)\b.*$",
        RegexOptions.Multiline);

    private static readonly Regex InicioDeCodigo = new(@"^@(code|functions)\b", RegexOptions.Multiline);

    private static readonly Regex ComentarioRazor = new(@"@\*.*?\*@", RegexOptions.Singleline);

    [Fact]
    public void El_recorrido_encuentra_paginas_interactivas_de_verdad()
    {
        var paginas = PaginasInteractivas();

        paginas.Should().HaveCountGreaterThan(0, "un recorrido vacío daría verde sin mirar nada");
        paginas.Select(p => p.FullName).Should().Contain(
            "CaeManager.Web.Features.Alertas.Pages.Alertas",
            "control positivo: una página InteractiveServer conocida tiene que aparecer en el recorrido");
        paginas.Select(p => p.FullName).Should().Contain(
            "CaeManager.Web.Features.Inbound.Validacion.Pages.ValidacionDocumento",
            "control positivo: la pantalla que monta una página estática también es raíz de su circuito");
        paginas.Should().OnlyContain(p => File.Exists(RutaRazor(p)),
            "cada página tiene que resolverse a su .razor; si no, la mitad de marcado no estaría mirando nada");
    }

    [Fact]
    public void Toda_pagina_InteractiveServer_hereda_de_PaginaInteractiva()
    {
        var infractoras = PaginasInteractivas()
            .Where(p => !typeof(PaginaInteractiva).IsAssignableFrom(p))
            .Select(p => p.FullName)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();

        infractoras.Should().BeEmpty(
            "una página InteractiveServer es la raíz de su circuito: sin PaginaInteractiva, una excepción en su " +
            "OnInitializedAsync o en un manejador suyo no la contiene ningún límite y tumba el circuito (P1-E1b)");
    }

    [Fact]
    public void Toda_pagina_InteractiveServer_envuelve_todo_su_marcado_en_LimiteDeErrores_con_la_pagina()
    {
        var infractoras = PaginasInteractivas()
            .Where(p => !MarcadoEnvuelto(File.ReadAllText(RutaRazor(p))))
            .Select(p => p.FullName)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();

        infractoras.Should().BeEmpty(
            "todo el marcado de la página va dentro de <LimiteDeErrores Pagina=\"this\">…</LimiteDeErrores> (o, si " +
            "la página no pinta nada, <LimiteDeErrores Pagina=\"this\" />): es lo que muestra el aviso cuando la " +
            "página falla y lo que contiene los fallos al pintar (P1-E1b)");
    }

    /// <summary>
    /// Una pantalla sin ruta que hereda de <see cref="PaginaInteractiva"/> sale del trinquete de los islotes: solo vale si es lo único
    /// que monta una página con ruta, sin prerender y con <c>@key</c>, que es para lo que existe.
    /// </summary>
    [Fact]
    public void Toda_pantalla_sin_ruta_la_monta_una_sola_pagina_con_clave_y_sin_prerender()
    {
        var razor = Marcados();
        var infractoras = PantallasSinRuta()
            .Where(p =>
            {
                var usos = razor.Where(t => Regex.IsMatch(t, $@"<(?:[\w.]+\.)?{p.Name}\b")).ToList();
                return usos.Count != 1
                    || !Regex.IsMatch(usos[0], @"^\s*@page\s", RegexOptions.Multiline)
                    || !Regex.IsMatch(usos[0], $@"<{p.Name}\s[^<]*@key\s*=\s*""[^<]*@rendermode\s*=\s*""@\(new InteractiveServerRenderMode\(prerender: false\)\)""");
            })
            .Select(p => p.FullName)
            .ToList();

        infractoras.Should().BeEmpty("sin ruta y sin esa página, la pantalla es un islote y le toca IsloteInteractivo");
    }

    [Theory]
    [InlineData("@page \"/x\"\n@rendermode InteractiveServer\n\n<LimiteDeErrores Pagina=\"this\">\n<h1>Hola</h1>\n</LimiteDeErrores>\n\n@code {\n}\n", true)]
    [InlineData("@page \"/x\"\n@* comentario *@\n@inject X Y\n<LimiteDeErrores Pagina=\"this\" />\n\n@code { }\n", true)]
    [InlineData("@page \"/x\"\n<h1>Hola</h1>\n<LimiteDeErrores Pagina=\"this\">\n</LimiteDeErrores>\n", false)]
    [InlineData("@page \"/x\"\n<LimiteDeErrores Pagina=\"this\">\n</LimiteDeErrores>\n<p>fuera</p>\n@code { }\n", false)]
    [InlineData("@page \"/x\"\n<LimiteDeErrores>\n<h1>Hola</h1>\n</LimiteDeErrores>\n", false)]
    [InlineData("@page \"/x\"\n<h1>Hola</h1>\n", false)]
    public void El_analisis_del_marcado_distingue_envuelto_de_no_envuelto(string razor, bool esperado)
    {
        MarcadoEnvuelto(razor).Should().Be(esperado);
    }

    private static bool MarcadoEnvuelto(string razor)
    {
        var texto = razor.Replace("\r\n", "\n");
        var codigo = InicioDeCodigo.Match(texto);
        var marcado = codigo.Success ? texto[..codigo.Index] : texto;
        marcado = ComentarioRazor.Replace(marcado, string.Empty);
        marcado = Directiva.Replace(marcado, string.Empty);
        var lineas = marcado.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();

        if (lineas.Count == 1)
        {
            return lineas[0] == LimiteVacio;
        }

        return lineas.Count >= 2
            && lineas[0] == AperturaLimite
            && lineas[^1] == CierreLimite;
    }

    private static List<Type> PaginasInteractivas()
    {
        var web = ReflexionArquitecturaHelper.CargarAssembly("CaeManager.Web");
        return ReflexionArquitecturaHelper.TiposDe(web)
            .Where(t => !t.IsAbstract && t.GetCustomAttributes(typeof(RouteAttribute), inherit: false).Length > 0)
            .Where(t => t.GetCustomAttribute<RenderModeAttribute>(inherit: true)?.Mode is InteractiveServerRenderMode)
            .Concat(PantallasSinRuta())
            .OrderBy(t => t.FullName, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>Las que alguien monta con <c>@rendermode</c>. Una que no monta nadie (una página retirada que se conserva) no es raíz de nada.</summary>
    private static List<Type> PantallasSinRuta()
    {
        var razor = Marcados();
        return ReflexionArquitecturaHelper.TiposDe(ReflexionArquitecturaHelper.CargarAssembly("CaeManager.Web"))
            .Where(t => !t.IsAbstract && typeof(PaginaInteractiva).IsAssignableFrom(t))
            .Where(t => t.GetCustomAttributes(typeof(RouteAttribute), inherit: false).Length == 0)
            .Where(t => razor.Any(m => Regex.IsMatch(m, $@"<(?:[\w.]+\.)?{t.Name}\b[^<>]*?@rendermode\s*=")))
            .ToList();
    }

    private static List<string> Marcados() =>
        Directory.EnumerateFiles(RaizWeb(), "*.razor", SearchOption.AllDirectories)
            .Select(f => ComentarioRazor.Replace(File.ReadAllText(f), string.Empty).Replace("\r\n", "\n"))
            .ToList();

    private static string RutaRazor(Type pagina)
    {
        const string prefijo = "CaeManager.Web.";
        var relativa = pagina.FullName!.StartsWith(prefijo, StringComparison.Ordinal)
            ? pagina.FullName[prefijo.Length..]
            : pagina.FullName;
        return Path.Combine(RaizWeb(), relativa.Replace('.', Path.DirectorySeparatorChar) + ".razor");
    }

    private static string RaizWeb()
    {
        var actual = new DirectoryInfo(AppContext.BaseDirectory);
        while (actual is not null && !File.Exists(Path.Combine(actual.FullName, "CaeManager.slnx")))
        {
            actual = actual.Parent;
        }

        if (actual is null)
        {
            throw new InvalidOperationException("No se encontró CaeManager.slnx subiendo desde " + AppContext.BaseDirectory);
        }

        return Path.Combine(actual.FullName, "src", "CaeManager.Web");
    }
}
