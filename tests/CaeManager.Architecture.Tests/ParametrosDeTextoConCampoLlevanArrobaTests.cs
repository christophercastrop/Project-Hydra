using System.Reflection;
using System.Text.RegularExpressions;
using CaeManager.Architecture.Tests.Soporte;
using CaeManager.Web.Components.DesignSystem;
using FluentAssertions;
using Microsoft.AspNetCore.Components;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// En Razor, el valor de un parámetro de tipo <c>string</c> es texto literal si no lleva <c>@</c>: <c>MensajeError="_mensajeError"</c>
/// compila y pinta «_mensajeError». En los demás tipos (<c>bool</c>, <c>DateOnly</c>, <c>EventCallback</c>…) el valor es una expresión C#
/// y la <c>@</c> sobra; por eso el tipo del parámetro se lee por reflexión del componente.
///
/// <para>
/// <b>Qué ve y qué no.</b> Solo un valor que empieza por el nombre de un campo (<c>_campo</c>, <c>_dto?.Nombre</c>, <c>_a ?? "…"</c>),
/// porque ningún texto de pantalla se escribe así. No ve una propiedad o una variable local sin <c>@</c> (<c>Titulo="Nombre"</c> puede ser el
/// rótulo «Nombre»), ni los atributos de elementos HTML (<c>target="_blank"</c>) o los que un
/// componente recoge sin declararlos (<c>CaptureUnmatchedValues</c>), ni componentes de fuera de <c>CaeManager.Web</c>.
/// <c>@bind-Valor="_x"</c> es una expresión y no cuenta.
/// </para>
/// </summary>
public class ParametrosDeTextoConCampoLlevanArrobaTests
{
    private static readonly Regex NombreDeCampo = new(@"^\s*_\w", RegexOptions.Compiled);
    private static readonly Regex InicioDeAtributo = new(@"(?<=\s)(@?[\w:.-]+)\s*=\s*""", RegexOptions.Compiled);

    private static readonly ILookup<string, string> ParametrosDeTexto = typeof(DrawerFormulario).Assembly.GetTypes()
        .Where(t => typeof(IComponent).IsAssignableFrom(t))
        .SelectMany(t => t.GetProperties(BindingFlags.Instance | BindingFlags.Public)
            .Where(p => p.PropertyType == typeof(string) && p.IsDefined(typeof(ParameterAttribute), inherit: true))
            .Select(p => (Componente: t.Name.Split('`')[0], Parametro: p.Name)))
        .ToLookup(x => x.Componente, x => x.Parametro, StringComparer.Ordinal);

    [Fact]
    public void Ningun_parametro_de_texto_recibe_el_nombre_de_un_campo_sin_arroba()
    {
        var examinados = 0;
        var problemas = new List<string>();

        foreach (var (ruta, contenido) in MarcadoRazor.LeerRazorDeLaWeb())
        {
            var (vistos, hallados) = Analizar(contenido);
            examinados += vistos;
            problemas.AddRange(hallados.Select(h => $"{ruta}: {h}"));
        }

        // Control positivo: si no reconociera los parámetros de texto, «ninguno» valdría por vacío.
        examinados.Should().BeGreaterThan(5000, "la web pasa unos 7000 parámetros de texto; si baja de golpe, dejó de mirar");
        string.Join(Environment.NewLine, problemas).Should().BeEmpty(
            "sin @ la pantalla enseña el nombre del campo en vez de su valor: escribe Parametro=\"@_campo\"");
    }

    [Theory]
    [InlineData("<ModalFormulario MensajeError=\"_mensajeError\" />", 1)]
    [InlineData("<ModalFormulario HayCambios=\"() => _a > 0\" Titulo=\"_dto?.Nombre\">", 1)]
    [InlineData("<ModalFormulario Titulo=\"_lista[0].Nombre\" />", 1)]
    [InlineData("<ModalFormulario Titulo=\"_a ?? string.Empty\" />", 1)]
    [InlineData("<ModalFormulario MensajeError=\"@_mensajeError\" />", 0)]
    [InlineData("<ModalFormulario Guardando=\"_guardando\" />", 0)]
    [InlineData("<CampoTexto @bind-Valor=\"_texto\" />", 0)]
    [InlineData("<CampoTexto Etiqueta=\"Nombre\" />", 0)]
    [InlineData("<a target=\"_blank\">x</a>", 0)]
    [InlineData("@* <ModalFormulario MensajeError=\"_mensajeError\" /> *@", 0)]
    public void El_detector_distingue_el_texto_literal_de_la_expresion(string marcado, int esperados) =>
        Analizar(marcado).Problemas.Should().HaveCount(esperados);

    private static (int Examinados, List<string> Problemas) Analizar(string razor)
    {
        var examinados = 0;
        var problemas = new List<string>();

        foreach (var apertura in MarcadoRazor.Aperturas(LimpiadorDeComentarios.Quitar(razor, razor: true), @"[A-Z]\w*"))
        {
            var parametros = ParametrosDeTexto[apertura.Nombre];
            for (var m = InicioDeAtributo.Match(apertura.Texto); m.Success;)
            {
                var inicioValor = m.Index + m.Length;
                var valor = MarcadoRazor.ValorDeComillas(apertura.Texto, inicioValor);
                if (parametros.Contains(m.Groups[1].Value, StringComparer.Ordinal))
                {
                    examinados++;
                    if (NombreDeCampo.IsMatch(valor))
                        problemas.Add($"<{apertura.Nombre} {m.Groups[1].Value}=\"{valor}\">");
                }

                m = InicioDeAtributo.Match(apertura.Texto, inicioValor + valor.Length);
            }
        }

        return (examinados, problemas);
    }
}
